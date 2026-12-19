using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Core.Storage;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Spool;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node.Build;

/// <summary>What a verified <c>build.v1</c> command answers: a JSON body, or an artefact stream with its headers.</summary>
public sealed record BuildAnswer(int Status, byte[]? Json = null, Stream? Stream = null,
    IReadOnlyList<KeyValuePair<string, string>>? Headers = null);

public sealed record BuildArtifact(string Name, long Size, string Sha256);

/// <summary>One run's durable record (<c>run.json</c> in its folder).</summary>
public sealed class BuildRunRecord
{
    public string RunId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string RequestDigest { get; set; } = "";
    public string Recipe { get; set; } = "";
    public string ExpectedCommit { get; set; } = "";
    public string ManifestSha256 { get; set; } = "";
    public Dictionary<string, string> Parameters { get; set; } = [];
    public string State { get; set; } = BuildRunStates.Running;
    public string? Step { get; set; }
    public int? ExitCode { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public ulong AckedThrough { get; set; }
    public List<BuildArtifact> Artifacts { get; set; } = [];
    public string? ResultError { get; set; }
}

public static class BuildRunStates
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsTerminal(string state) => state != Running;
}

/// <summary>
/// The <c>build.v1</c> runtime, inside Leaf Node: runs the owner's provisioned recipes (<see cref="RecipeManifest"/>) as the
/// node's user, one at a time per node, each in its own contained process tree (a Job Object that kills on close on
/// Windows, a session scope or process group on Linux) at below-normal priority. A command arrives already checked by
/// <see cref="BuildRuntimeGrant.Verify"/> against the pinned controller key; this class checks what the grant leaves to the
/// node: the manifest, the recipe, the parameters' schema, the recipe commit rule and the machine lock.
/// <para>
/// A run lives in <c>&lt;build root&gt;/&lt;run id&gt;/</c>: <c>run.json</c> (state), <c>events/</c> (a
/// <see cref="SegmentFileSpool"/>: the durable event log whose sequence numbers are the cursor the server reads and
/// acknowledges, surviving link drops and agent restarts), <c>work/</c>, and <c>output/</c> with <c>result.json</c> and
/// <c>artifacts/</c>. A run an agent restart cut short is recorded <c>failed</c> with <c>node_restarted</c> the next time
/// the host opens that build root; its events remain readable.
/// </para>
/// </summary>
public sealed class BuildRuntimeHost : IDisposable
{
    public const int KeptRuns = 30;
    public const int MaxEventsPerRun = 200_000;
    public const string StepPrefix = "##leaf-step:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class Run(BuildRunRecord record, string folder)
    {
        public BuildRunRecord Record { get; } = record;
        public string Folder { get; } = folder;
        public object Gate { get; } = new();
        public SegmentFileSpool? Spool { get; set; }
        public IHostProcess? Process { get; set; }
        public bool CancelRequested { get; set; }
        public bool TimedOut { get; set; }
        public int Events { get; set; }
        public bool Dropping { get; set; }
        public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Output => Path.Combine(Folder, "output");
        public string ArtifactFolder => Path.Combine(Output, "artifacts");
        public string ResultFile => Path.Combine(Output, "result.json");
        public string EventsFolder => Path.Combine(Folder, "events");
    }

    private readonly NodeEnvironment _env;
    private readonly object _gate = new();
    private readonly Dictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loadedRoots = new(StringComparer.Ordinal);
    private Run? _active;
    private FileStream? _machineLock;

    public BuildRuntimeHost(NodeEnvironment env) => _env = env;

    /// <summary>Tests: the <c>git</c> program the commit rule runs.</summary>
    public string Git { get; init; } = "git";

    /// <summary>Tests: replaces every recipe's <c>timeoutMinutes</c>.</summary>
    public TimeSpan? TimeoutOverride { get; init; }

    /// <summary>How long a cancelled run's exit is waited for.</summary>
    public TimeSpan SettleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // ================================================================= dispatch

    public async Task<BuildAnswer> ExecuteAsync(string runtimeId, BuildRuntimeGrant grant, CancellationToken ct)
    {
        try
        {
            var answer = await DispatchAsync(runtimeId, grant, ct);
            _env.Audit.Record("build", grant.Operation.ToString(), "ok", $"request {grant.RequestId}");
            return answer;
        }
        catch (BuildRuntimeException error)
        {
            _env.Audit.Record("build", grant.Operation.ToString(), "refused", $"{error.Code}; request {grant.RequestId}");
            return Refusal(error);
        }
    }

    public static BuildAnswer Refusal(BuildRuntimeException error)
        => new(error.Status, JsonSerializer.SerializeToUtf8Bytes(new { error = new { code = error.Code, message = error.Message } }, Json));

    private async Task<BuildAnswer> DispatchAsync(string runtimeId, BuildRuntimeGrant grant, CancellationToken ct)
    {
        // Only a start needs the manifest to be exactly what the owner provisioned. Reading a finished run, its events and its
        // artefacts, and cancelling a run in progress, work whatever happened to the manifest file since.
        RecipeManifest? manifest = null;
        BuildProvisioning? provisioning;
        if (grant.Operation == BuildRuntimeOperation.Start)
        {
            if (BuildProvisioningStore.Refusal(_env.Paths, runtimeId, out provisioning, out manifest) is { } refused)
                throw new BuildRuntimeException(refused.Code, refused.Message);
        }
        else
        {
            provisioning = BuildProvisioningStore.Load(_env.Paths, runtimeId)
                           ?? throw new BuildRuntimeException("build_not_provisioned", "This node's owner has not provisioned the build runtime.");
        }
        EnsureLoaded(provisioning!);
        using var payload = ParsePayload(grant.Payload);
        var body = payload.RootElement;
        return grant.Operation switch
        {
            BuildRuntimeOperation.Start => await StartAsync(grant, body, provisioning!, manifest!, ct),
            BuildRuntimeOperation.Inspect => Ok(View(Find(body))),
            BuildRuntimeOperation.ReadEvents => Ok(ReadEvents(body)),
            BuildRuntimeOperation.AcknowledgeEvents => Ok(Acknowledge(body)),
            BuildRuntimeOperation.Cancel => Ok(await CancelAsync(body, ct)),
            BuildRuntimeOperation.FetchArtifact => Fetch(body),
            _ => throw new BuildRuntimeException("unsupported_operation", "Unknown build operation.", 400),
        };
    }

    private static BuildAnswer Ok(JsonNode node, int status = 200) => new(status, Encoding.UTF8.GetBytes(node.ToJsonString()));

    private static JsonDocument ParsePayload(byte[] payload)
    {
        try
        {
            var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
        }
        catch (JsonException)
        {
        }
        throw new BuildRuntimeException("invalid_request", "The command payload is one JSON object.", 400);
    }

    private static void OnlyMembers(JsonElement body, params string[] allowed)
    {
        foreach (var member in body.EnumerateObject())
            if (!allowed.Contains(member.Name, StringComparer.Ordinal))
                throw new BuildRuntimeException("invalid_request", $"Unknown member '{member.Name}'.", 400);
    }

    private static string? StringMember(JsonElement body, string name)
        => body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The run a payload's <c>runId</c> names; the payload's members are checked against the operation's.</summary>
    private Run Find(JsonElement body, params string[] otherMembers)
    {
        OnlyMembers(body, ["runId", .. otherMembers]);
        var id = StringMember(body, "runId");
        if (!BuildRuntimeProtocol.IsRunId(id)) throw new BuildRuntimeException("invalid_request", "runId is 32 lower-case hex characters.", 400);
        lock (_gate)
            return _runs.TryGetValue(id!, out var run) ? run : throw new BuildRuntimeException("run_unknown", "This node has no run with that id.", 404);
    }

    // ================================================================= loading

    /// <summary>Reads the runs of the build root once; a run an agent restart cut short becomes failed.</summary>
    private void EnsureLoaded(BuildProvisioning provisioning)
    {
        lock (_gate)
        {
            if (!_loadedRoots.Add(provisioning.BuildRoot)) return;
            if (!Directory.Exists(provisioning.BuildRoot)) return;
            foreach (var folder in Directory.EnumerateDirectories(provisioning.BuildRoot))
            {
                var file = Path.Combine(folder, "run.json");
                if (!File.Exists(file)) continue;
                BuildRunRecord? record;
                try
                {
                    record = JsonSerializer.Deserialize<BuildRunRecord>(File.ReadAllText(file), Json);
                }
                catch (Exception error) when (error is JsonException or IOException)
                {
                    continue;
                }
                if (record is null || !BuildRuntimeProtocol.IsRunId(record.RunId) || _runs.ContainsKey(record.RunId)) continue;
                var run = new Run(record, folder);
                _runs[record.RunId] = run;
                if (record.State == BuildRunStates.Running)
                {
                    record.State = BuildRunStates.Failed;
                    record.ErrorCode = "node_restarted";
                    record.ErrorMessage = "Leaf Node restarted while this run was in progress; the run was stopped.";
                    record.EndedAt = _env.Time.GetUtcNow();
                    AppendEvent(run, "state", state: record.State, text: record.ErrorMessage);
                    Save(run);
                }
            }
        }
    }

    private void Save(Run run)
    {
        lock (run.Gate)
        {
            Directory.CreateDirectory(run.Folder);
            DurableFile.WriteAllText(Path.Combine(run.Folder, "run.json"), JsonSerializer.Serialize(run.Record, Json),
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // ================================================================= start

    private async Task<BuildAnswer> StartAsync(BuildRuntimeGrant grant, JsonElement body, BuildProvisioning provisioning,
        RecipeManifest manifest, CancellationToken ct)
    {
        OnlyMembers(body, "recipe", "expectedCommit", "parameters");
        var recipeName = StringMember(body, "recipe");
        var expected = StringMember(body, "expectedCommit");
        if (!BuildRuntimeProtocol.IsRecipeName(recipeName) || !BuildRuntimeProtocol.IsCommitSha(expected))
            throw new BuildRuntimeException("invalid_request", "recipe and a lower-case 40-character expectedCommit are required.", 400);
        if (!manifest.Recipes.TryGetValue(recipeName!, out var recipe))
            throw new BuildRuntimeException("recipe_unknown", $"The manifest has no recipe '{recipeName}'.", 404);
        using var empty = JsonDocument.Parse("{}");
        var supplied = body.TryGetProperty("parameters", out var given) ? given : empty.RootElement;
        var pairs = recipe.Check(supplied, out var problem)
                    ?? throw new BuildRuntimeException("invalid_parameter", problem ?? "A parameter is invalid.", 400);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', [recipe.Name, expected!, .. pairs.Select(p => p.Argument + "=" + p.Value)]))));

        Run run;
        lock (_gate)
        {
            // The same request id is the same run (the server retries a start whose answer was lost).
            var earlier = _runs.Values.FirstOrDefault(r => r.Record.RequestId == grant.RequestId);
            if (earlier is not null)
            {
                if (earlier.Record.RequestDigest != digest)
                    throw new BuildRuntimeException("request_conflict", "That request id already started a different run.");
                return Ok(View(earlier, idempotent: true));
            }
            if (_active is not null)
                throw new BuildRuntimeException("build_busy", "A build is already running on this node.");
            if (!provisioning.Repos.ContainsKey(recipe.Repo))
                throw new BuildRuntimeException("recipe_repo_unknown", $"The owner did not provision repository '{recipe.Repo}'.");
            Directory.CreateDirectory(provisioning.BuildRoot);
            try
            {
                _machineLock = new FileStream(Path.Combine(provisioning.BuildRoot, "machine.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                throw new BuildRuntimeException("build_busy", "Another build holds this machine's build lock.");
            }
            var runId = Guid.NewGuid().ToString("N");
            run = new Run(new BuildRunRecord
            {
                RunId = runId, RequestId = grant.RequestId, RequestDigest = digest, Recipe = recipe.Name, ExpectedCommit = expected!,
                ManifestSha256 = provisioning.ManifestSha256, State = BuildRunStates.Running, StartedAt = _env.Time.GetUtcNow(),
                Parameters = pairs.ToDictionary(p => p.Argument, p => p.Value),
            }, Path.Combine(provisioning.BuildRoot, runId));
            _active = run;
        }

        try
        {
            var repo = provisioning.Repos[recipe.Repo];
            await RecipeCommitRule.CheckAsync(repo, expected!, ct, Git);
            var script = ResolveScript(repo, recipe.Script);
            Directory.CreateDirectory(run.ArtifactFolder);
            Directory.CreateDirectory(Path.Combine(run.Folder, "work"));
            lock (_gate) _runs[run.Record.RunId] = run;
            Save(run);
            AppendEvent(run, "state", state: BuildRunStates.Running, text: $"{recipe.Name} at {expected}");
            Launch(run, recipe, provisioning, repo, script, pairs);
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, run)) _active = null;
                _runs.Remove(run.Record.RunId);
                ReleaseMachineLock();
            }
            lock (run.Gate)
            {
                run.Spool?.Dispose();
                run.Spool = null;
            }
            TryDeleteFolder(run.Folder);
            throw;
        }
        _env.Audit.Record("build", "run", "started", $"{recipe.Name} {run.Record.RunId} at {expected}");
        Prune(provisioning);
        return Ok(View(run), 202);
    }

    internal static string ResolveScript(string repo, string relative)
    {
        var root = Path.GetFullPath(repo).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, comparison) || !File.Exists(full))
            throw new BuildRuntimeException("recipe_script_missing", "The recipe's script is not in the recipe repository.");
        // No link on the way out of the checkout: the script the commit rule verified is the one that runs.
        for (var path = full; path.Length > root.Length; path = Path.GetDirectoryName(path)!)
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new BuildRuntimeException("recipe_script_missing", "The recipe's script is reached through a link.");
        }
        return full;
    }

    private void Launch(Run run, Recipe recipe, BuildProvisioning provisioning, string repo, string script,
        IReadOnlyList<(string Argument, string Value)> pairs)
    {
        var arguments = new List<string>(recipe.Arguments) { script };
        foreach (var (argument, value) in pairs)
        {
            arguments.Add(argument);
            arguments.Add(value);
        }
        var environment = new Dictionary<string, string>(provisioning.Environment, StringComparer.Ordinal)
        {
            ["LEAF_BUILD_RUN_ID"] = run.Record.RunId,
            ["LEAF_BUILD_RECIPE"] = recipe.Name,
            ["LEAF_BUILD_EXPECTED_COMMIT"] = run.Record.ExpectedCommit,
            ["LEAF_BUILD_ROOT"] = provisioning.BuildRoot,
            ["LEAF_BUILD_WORK_DIR"] = Path.Combine(run.Folder, "work"),
            ["LEAF_BUILD_OUTPUT_DIR"] = run.Output,
            ["LEAF_BUILD_ARTIFACT_DIR"] = run.ArtifactFolder,
            ["LEAF_BUILD_RESULT_PATH"] = run.ResultFile,
        };
        var spec = new HostSpawnSpec
        {
            FileName = recipe.Executable,
            ArgumentList = arguments,
            WorkingDirectory = _env.Host.Path(repo),
            EnvironmentOverlay = environment,
            StandardInput = StdioMode.Pipe,
            StandardOutput = StdioMode.Pipe,
            StandardError = StdioMode.Pipe,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
            UseShellExecute = false,
            // The tree is a kill-on-close Job Object (Windows) or a session scope / process group (Linux).
            Containment = ContainmentMode.Session,
            OwnerLabel = "build-" + run.Record.RunId[..8],
        };
        IHostProcess process;
        try
        {
            process = _env.Host.Processes.Start(spec)
                      ?? throw new BuildRuntimeException("recipe_start_failed", "The recipe's program did not start.", 500);
        }
        catch (Exception error) when (error is not BuildRuntimeException)
        {
            throw new BuildRuntimeException("recipe_start_failed", "The recipe's program did not start: " + error.Message, 500);
        }
        run.Process = process;
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }
        try
        {
            using var local = Process.GetProcessById(process.Id);
            local.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            _env.Log.Warn($"Build {run.Record.RunId}: could not lower the priority ({error.Message}).");
        }

        var stdout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputLine += line =>
        {
            if (line is null) stdout.TrySetResult();
            else OnLine(run, "stdout", line);
        };
        process.ErrorLine += line =>
        {
            if (line is null) stderr.TrySetResult();
            else OnLine(run, "stderr", line);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => exited.TrySetResult();
        if (process.HasExited) exited.TrySetResult();

        _ = Task.Run(async () =>
        {
            try
            {
                using var limit = new CancellationTokenSource();
                var finished = await Task.WhenAny(exited.Task, Task.Delay(TimeoutOverride ?? TimeSpan.FromMinutes(recipe.TimeoutMinutes), limit.Token));
                limit.Cancel();
                if (finished != exited.Task)
                {
                    run.TimedOut = true;
                    KillTree(run);
                    await exited.Task;
                }
                // The pipes close with the last descendant; a descendant that outlives the root is not waited for long.
                await Task.WhenAny(Task.WhenAll(stdout.Task, stderr.Task), Task.Delay(TimeSpan.FromSeconds(5)));
                Finish(run);
            }
            catch (Exception error)
            {
                _env.Log.Warn($"Build {run.Record.RunId}: finishing failed ({error.Message}).");
                Fail(run, "node_error", error.Message);
            }
            finally
            {
                run.Settled.TrySetResult();
            }
        });
    }

    // ================================================================= output and events

    private void OnLine(Run run, string stream, string line)
    {
        if (stream == "stdout" && line.StartsWith(StepPrefix, StringComparison.Ordinal))
        {
            var step = new string(line[StepPrefix.Length..].Trim().Where(c => !char.IsControl(c)).Take(100).ToArray());
            if (step.Length > 0)
            {
                lock (run.Gate) run.Record.Step = step;
                AppendEvent(run, "step", step: step);
                return;
            }
        }
        AppendEvent(run, "output", stream: stream, text: line);
    }

    private void AppendEvent(Run run, string kind, string? stream = null, string? text = null, string? state = null, string? step = null)
    {
        lock (run.Gate)
        {
            if (kind == "output" && run.Events >= MaxEventsPerRun)
            {
                if (run.Dropping) return;
                run.Dropping = true;
                (kind, stream, text) = ("notice", null, $"Output beyond {MaxEventsPerRun} events is dropped.");
            }
            run.Events++;
            if (text is { Length: > 2000 }) text = text[..2000] + "…";
            var payload = JsonSerializer.SerializeToUtf8Bytes(new BuildEvent(_env.Time.GetUtcNow(), kind, stream, text, state, step), Json);
            try
            {
                run.Spool ??= new SegmentFileSpool(run.EventsFolder);
                run.Spool.Append(FrameKind.Data, FrameFlags.None, payload);
                // A change of state or step is what a reconnecting server reads first: not left to the spool's timer.
                if (kind != "output") run.Spool.Sync();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _env.Log.Warn($"Build {run.Record.RunId}: an event could not be saved ({error.Message}).");
            }
        }
    }

    private sealed record BuildEvent(DateTimeOffset At, string Kind, string? Stream, string? Text, string? State, string? Step);

    private JsonNode ReadEvents(JsonElement body)
    {
        var run = Find(body, "after", "maxBytes");
        ulong after = 0;
        if (body.TryGetProperty("after", out var cursor) && !cursor.TryGetUInt64(out after))
            throw new BuildRuntimeException("invalid_request", "after is a non-negative integer.", 400);
        long maxBytes = BuildRuntimeProtocol.MaxEventBytesPerRead;
        if (body.TryGetProperty("maxBytes", out var limit)
            && (!limit.TryGetInt64(out maxBytes) || maxBytes is < 1024 or > BuildRuntimeProtocol.MaxEventBytesPerRead))
            throw new BuildRuntimeException("invalid_request", $"maxBytes is 1024 to {BuildRuntimeProtocol.MaxEventBytesPerRead}.", 400);
        lock (run.Gate)
        {
            run.Spool ??= new SegmentFileSpool(run.EventsFolder);
            var last = run.Spool.NextSeq - 1;
            var first = run.Spool.FirstSeq;
            var from = Math.Max(after + 1, first);
            var events = new JsonArray();
            var next = after;
            if (from <= last)
            {
                foreach (var record in run.Spool.Read(from, maxBytes))
                {
                    var item = new JsonObject { ["seq"] = record.Seq };
                    var parsed = JsonNode.Parse(record.Payload)!.AsObject();
                    foreach (var (name, value) in parsed.ToArray())
                    {
                        parsed.Remove(name);
                        item[name] = value;
                    }
                    events.Add(item);
                    next = record.Seq;
                }
            }
            return new JsonObject
            {
                ["runId"] = run.Record.RunId,
                ["events"] = events,
                ["nextCursor"] = next,
                ["firstAvailable"] = first,
                ["lastSeq"] = last,
                // Events below the cursor were acknowledged and dropped; the read began at the first one kept.
                ["trimmed"] = after + 1 < first,
                ["state"] = run.Record.State,
                ["complete"] = BuildRunStates.IsTerminal(run.Record.State) && next >= last,
            };
        }
    }

    private JsonNode Acknowledge(JsonElement body)
    {
        var run = Find(body, "through");
        if (!body.TryGetProperty("through", out var through) || !through.TryGetUInt64(out var upTo))
            throw new BuildRuntimeException("invalid_request", "through is a non-negative integer.", 400);
        lock (run.Gate)
        {
            run.Spool ??= new SegmentFileSpool(run.EventsFolder);
            var last = run.Spool.NextSeq - 1;
            if (upTo > last) throw new BuildRuntimeException("cursor_ahead", "through is beyond the last event.", 400);
            if (upTo > run.Record.AckedThrough)
            {
                run.Spool.Trim(upTo);
                run.Record.AckedThrough = upTo;
            }
        }
        Save(run);
        return new JsonObject { ["runId"] = run.Record.RunId, ["ackedThrough"] = run.Record.AckedThrough };
    }

    // ================================================================= finish, cancel

    private void KillTree(Run run)
    {
        var process = run.Process;
        if (process is null) return;
        try
        {
            _env.Host.Containment.FindByRoot(process.Id)?.Reap();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _env.Log.Warn($"Build {run.Record.RunId}: reaping its job failed ({error.Message}).");
        }
        try
        {
            if (!process.HasExited) process.Kill(true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private void Finish(Run run)
    {
        int? code = null;
        try
        {
            code = run.Process?.ExitCode;
        }
        catch (InvalidOperationException)
        {
        }
        // A run that hit its time limit is failed with a timeout code (below), never succeeded whatever the code it was killed with.
        var state = run.CancelRequested ? BuildRunStates.Cancelled
            : run.TimedOut ? BuildRunStates.Failed
            : code == 0 ? BuildRunStates.Succeeded : BuildRunStates.Failed;
        lock (run.Gate)
        {
            run.Record.ExitCode = code;
            run.Record.Step = "collecting-results";
        }
        // Whatever a recipe left running past its root is not left behind.
        KillTree(run);
        try
        {
            CollectOutputs(run);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (state == BuildRunStates.Succeeded)
            {
                state = BuildRunStates.Failed;
                run.Record.ErrorCode = "artifact_error";
                run.Record.ErrorMessage = "The run's artefacts could not be read: " + error.Message;
            }
        }
        lock (run.Gate)
        {
            run.Record.State = state;
            run.Record.Step = null;
            run.Record.EndedAt = _env.Time.GetUtcNow();
            if (run.TimedOut && !run.CancelRequested)
            {
                run.Record.ErrorCode = "run_timed_out";
                run.Record.ErrorMessage = "The recipe exceeded its time limit and its process tree was killed.";
            }
            else if (state == BuildRunStates.Failed && run.Record.ErrorCode is null)
            {
                run.Record.ErrorCode = "recipe_failed";
                run.Record.ErrorMessage = code is null ? "The recipe ended without an exit code." : $"The recipe exited with code {code}.";
            }
        }
        AppendEvent(run, "state", state: state, text: run.Record.ErrorMessage ?? (code is null ? null : $"exit code {code}"));
        Save(run);
        _env.Audit.Record("build", "run", state, $"{run.Record.Recipe} {run.Record.RunId} exit {code?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
        try
        {
            run.Process?.Dispose();
        }
        catch (InvalidOperationException)
        {
        }
        lock (_gate)
        {
            if (ReferenceEquals(_active, run)) _active = null;
            ReleaseMachineLock();
        }
    }

    private void Fail(Run run, string code, string message)
    {
        lock (run.Gate)
        {
            run.Record.State = BuildRunStates.Failed;
            run.Record.ErrorCode = code;
            run.Record.ErrorMessage = message;
            run.Record.EndedAt = _env.Time.GetUtcNow();
        }
        try
        {
            Save(run);
        }
        catch (IOException)
        {
        }
        lock (_gate)
        {
            if (ReferenceEquals(_active, run)) _active = null;
            ReleaseMachineLock();
        }
    }

    private void ReleaseMachineLock()
    {
        _machineLock?.Dispose();
        _machineLock = null;
    }

    /// <summary>Hashes the artefacts a run left (flat files only; a link or a name outside the grammar is ignored).</summary>
    private static void CollectOutputs(Run run)
    {
        run.Record.Artifacts = [];
        if (!Directory.Exists(run.ArtifactFolder)) return;
        foreach (var info in new DirectoryInfo(run.ArtifactFolder).EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            if (info is not FileInfo file || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || !BuildRuntimeProtocol.IsArtifactName(info.Name))
                continue;
            if (run.Record.Artifacts.Count >= BuildRuntimeProtocol.MaxArtifacts)
                throw new IOException($"More than {BuildRuntimeProtocol.MaxArtifacts} artefacts.");
            if (file.Length > BuildRuntimeProtocol.MaxArtifactBytes) throw new IOException($"Artefact '{info.Name}' is over the size limit.");
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            run.Record.Artifacts.Add(new BuildArtifact(info.Name, stream.Length, Convert.ToHexStringLower(SHA256.HashData(stream))));
        }
    }

    private async Task<JsonNode> CancelAsync(JsonElement body, CancellationToken ct)
    {
        var run = Find(body);
        bool active;
        lock (_gate) active = ReferenceEquals(_active, run) && !BuildRunStates.IsTerminal(run.Record.State);
        if (active)
        {
            run.CancelRequested = true;
            _env.Audit.Record("build", "run", "cancel-requested", run.Record.RunId);
            KillTree(run);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SettleTimeout);
            try
            {
                await run.Settled.Task.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new BuildRuntimeException("cancel_timeout", "The run's process tree did not end in time.", 504);
            }
        }
        return View(run);
    }

    // ================================================================= inspect, fetch

    private JsonObject View(Run run, bool idempotent = false)
    {
        lock (run.Gate)
        {
            var record = run.Record;
            JsonNode? result = null;
            var resultError = record.ResultError;
            if (BuildRunStates.IsTerminal(record.State) && File.Exists(run.ResultFile))
            {
                try
                {
                    var info = new FileInfo(run.ResultFile);
                    if (info.LinkTarget is not null) resultError = "result.json is a link.";
                    else if (info.Length > BuildRuntimeProtocol.MaxResultBytes) resultError = "result.json is over 1 MiB.";
                    else result = JsonNode.Parse(File.ReadAllBytes(run.ResultFile), documentOptions: new JsonDocumentOptions { MaxDepth = 32 });
                }
                catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
                {
                    resultError = "result.json is not readable JSON.";
                }
            }
            ulong lastSeq = 0;
            try
            {
                run.Spool ??= new SegmentFileSpool(run.EventsFolder);
                lastSeq = run.Spool.NextSeq - 1;
            }
            catch (IOException)
            {
            }
            return new JsonObject
            {
                ["runId"] = record.RunId,
                ["recipe"] = record.Recipe,
                ["state"] = record.State,
                ["step"] = record.Step,
                ["exitCode"] = record.ExitCode,
                ["startedAt"] = record.StartedAt.ToString("O"),
                ["endedAt"] = record.EndedAt?.ToString("O"),
                ["expectedCommit"] = record.ExpectedCommit,
                ["manifestSha256"] = record.ManifestSha256,
                ["errorCode"] = record.ErrorCode,
                ["errorMessage"] = record.ErrorMessage,
                ["lastEventSeq"] = lastSeq,
                ["ackedThrough"] = record.AckedThrough,
                ["result"] = result,
                ["resultError"] = resultError,
                ["artifacts"] = new JsonArray(record.Artifacts.Select(a => (JsonNode)new JsonObject
                    { ["name"] = a.Name, ["size"] = a.Size, ["sha256"] = a.Sha256 }).ToArray()),
                ["idempotent"] = idempotent,
            };
        }
    }

    private BuildAnswer Fetch(JsonElement body)
    {
        var run = Find(body, "name");
        var name = StringMember(body, "name");
        if (!BuildRuntimeProtocol.IsArtifactName(name)) throw new BuildRuntimeException("invalid_request", "name is a plain artefact file name.", 400);
        BuildArtifact artifact;
        lock (run.Gate)
        {
            if (!BuildRunStates.IsTerminal(run.Record.State))
                throw new BuildRuntimeException("run_not_finished", "The run has not finished; its artefacts are listed when it has.");
            artifact = run.Record.Artifacts.FirstOrDefault(a => a.Name == name)
                       ?? throw new BuildRuntimeException("artifact_unknown", "The run produced no such artefact.", 404);
        }
        var path = Path.Combine(run.ArtifactFolder, artifact.Name);
        FileStream stream;
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new BuildRuntimeException("artifact_changed", "The artefact is no longer the file the run produced.");
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new BuildRuntimeException("artifact_changed", "The artefact cannot be read.");
        }
        if (stream.Length != artifact.Size)
        {
            stream.Dispose();
            throw new BuildRuntimeException("artifact_changed", "The artefact's size is not what the run recorded.");
        }
        // The forward closes the exchange with {bytes, sha256} of what it sent; the SHA-256 recorded at the end of the run
        // travels in a header so the server compares the two.
        return new BuildAnswer(200, Stream: stream, Headers:
        [
            new("content-type", "application/octet-stream"),
            new("content-length", artifact.Size.ToString(CultureInfo.InvariantCulture)),
            new("x-leaf-artifact-sha256", artifact.Sha256),
            new("cache-control", "no-store"),
        ]);
    }

    // ================================================================= retention

    private void Prune(BuildProvisioning provisioning)
    {
        List<Run> old;
        lock (_gate)
            old = _runs.Values.Where(r => BuildRunStates.IsTerminal(r.Record.State) && r.Folder.StartsWith(provisioning.BuildRoot, StringComparison.Ordinal))
                .OrderByDescending(r => r.Record.StartedAt).Skip(KeptRuns).ToList();
        foreach (var run in old)
        {
            lock (_gate) _runs.Remove(run.Record.RunId);
            lock (run.Gate)
            {
                run.Spool?.Dispose();
                run.Spool = null;
            }
            TryDeleteFolder(run.Folder);
        }
    }

    private void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _env.Log.Warn($"Build folder {folder} could not be removed ({error.Message}).");
        }
    }

    public void Dispose()
    {
        List<Run> runs;
        lock (_gate) runs = _runs.Values.ToList();
        foreach (var run in runs)
        {
            if (!BuildRunStates.IsTerminal(run.Record.State)) KillTree(run);
            lock (run.Gate)
            {
                run.Spool?.Dispose();
                run.Spool = null;
            }
        }
        lock (_gate) ReleaseMachineLock();
    }
}
