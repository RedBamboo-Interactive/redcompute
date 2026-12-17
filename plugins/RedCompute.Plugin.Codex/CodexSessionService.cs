using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.Plugin.Codex;

public class CodexSessionService
{
    /// <summary>Containment owner of a non-interactive <c>codex exec</c>.</summary>
    internal const string ExecOwner = "codex-exec";

    private readonly ConcurrentDictionary<string, IHostProcess> _runningProcesses = new();
    // The machine exec runs on: its processes and temp files. Node zero's local host by default.
    private readonly IExecutionHost _host;
    private readonly CodexConfig _config;
    private readonly IJobTracker _jobTracker;
    private readonly ICodexSessionStore _store;
    private readonly Action<string, Guid?> _log;

    public event Action<CodexSessionInfo>? SessionCreated;
    public event Action<CodexSessionInfo>? SessionUpdated;
    public event Action<string, string>? SessionEnded;
    public event Action<string, CodexStreamEvent>? StreamEvent;

    public void EmitStreamEvent(string key, CodexStreamEvent evt) => StreamEvent?.Invoke(key, evt);

    /// <summary>Test seam for non-interactive exec invocations; the default is the execution host (<see cref="ExecOwner"/>).</summary>
    internal Func<HostSpawnSpec, IHostProcess?> LaunchExecProcess { get; set; }
    internal ICliProcessLaunchGate LaunchGate { get; set; } = UnrestrictedCliProcessLaunchGate.Instance;

    public CodexSessionService(CodexConfig config, IJobTracker jobTracker, ICodexSessionStore store, Action<string, Guid?> log,
        IExecutionHost? host = null)
    {
        _host = host ?? LocalExecutionHost.Shared;
        LaunchExecProcess = spec => _host.Processes.Start(spec);
        _config = config;
        _jobTracker = jobTracker;
        _store = store;
        _log = log;
        RecoverSessions(_store, _log);
    }

    /// <summary>
    /// 0x40010004: Windows terminates console children with this code at shutdown or logoff,
    /// often before RedCompute is notified, so the exit races the infrastructure stop.
    /// </summary>
    internal const string WindowsTerminatedStopReason = "process_exited:1073807364";

    internal static void RecoverSessions(
        ICodexSessionStore store,
        Action<string, Guid?> log)
    {
        try
        {
            var active = store.GetActiveSessions();
            foreach (var s in active)
            {
                s.Status = "Stopped";
                s.StopReason = RecoveredStopReason(s.Id);
                s.StoppedAt = DateTimeOffset.UtcNow;
                log($"[Codex] Marked recovered session {s.Id} ({s.ProjectName}) as stopped ({s.StopReason})", null);
                store.SaveSession(s);
            }

            foreach (var s in store.GetSessionsWithStopReason("Error", WindowsTerminatedStopReason))
            {
                if (s.Dismissed || string.IsNullOrWhiteSpace(s.ThreadId)) continue;
                s.Status = "Stopped";
                s.ProcessId = null;
                s.StopReason = RecoveredStopReason(s.Id);
                s.StoppedAt = DateTimeOffset.UtcNow;
                log($"[Codex] Marked Windows-terminated session {s.Id} ({s.ProjectName}) as stopped ({s.StopReason})", null);
                store.SaveSession(s);
            }
        }
        catch (Exception ex)
        {
            log($"[Codex] Failed to recover sessions: {ex.Message}", null);
        }
    }

    private static string RecoveredStopReason(string sessionId)
        => PlannedRestartCheckpoint.ContainsSession("codex", sessionId)
            ? SessionStopReasons.MaintenanceRestart
            : SessionStopReasons.OrphanedOnRestart;

    public record ExecuteResult(bool Success, string? Text, string? StreamOutput, string? Model,
                                int InputTokens, int OutputTokens, double? CostUsd, string? Error,
                                string? Isolation = null, string? IsolationMechanism = null,
                                bool NativeResponseSchema = false);

    internal const string ToolFreeProviderId = "redcompute_tool_free";

    private CodexToolFreeRelay? _toolFreeRelay;

    /// <summary>Loopback model-boundary relay for tool-free generate; created on first use. Test seam.</summary>
    internal CodexToolFreeRelay ToolFreeRelay
    {
        get
        {
            if (_toolFreeRelay != null) return _toolFreeRelay;
            var created = new CodexToolFreeRelay(_log);
            if (Interlocked.CompareExchange(ref _toolFreeRelay, created, null) != null)
                _ = created.DisposeAsync().AsTask();
            return _toolFreeRelay!;
        }
        set => _toolFreeRelay = value;
    }

    public async Task<ExecuteResult> ExecuteExecAsync(
        string prompt, string? container, string? workingDir,
        string? model, string? sandbox, int timeout,
        CancellationToken ct,
        string? streamKey = null,
        Dictionary<string, string>? env = null,
        bool networkAccess = false,
        string? effort = null,
        IReadOnlyList<string>? extraArgs = null,
        bool retryTransientLocks = true,
        bool waitForTreeExit = false)
    {
        ExecuteResult? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            // Each attempt is its own spawn, so each one passes the gate.
            last = await LaunchGate.RunWhenInstallIdleAsync(
                spawned => ExecuteExecOnceAsync(prompt, container, workingDir, model, sandbox,
                    timeout, ct, streamKey, env, networkAccess, effort, extraArgs, spawned, waitForTreeExit),
                ct);
            if (last.Success || !retryTransientLocks || !IsTransientWorkspaceLock(last) || attempt == 3)
                return last;

            var delay = TimeSpan.FromMilliseconds(400 * attempt);
            _log($"[Codex] Workspace file was temporarily locked; retrying in {delay.TotalMilliseconds:0}ms " +
                 $"(attempt {attempt + 1}/3)", null);
            await Task.Delay(delay, ct);
        }

        return last!;
    }

    /// <summary>
    /// Runs the existing Codex generate behavior from a fresh empty directory. Codex's own tools
    /// remain available to the model, bounded only by the read-only sandbox, so this reports
    /// sandboxed-best-effort. <see cref="ExecuteToolFreeGenerateAsync"/> is the verified path.
    /// Only <see cref="ResponseSchema.StrictJson"/> is ever passed as --output-schema.
    /// </summary>
    public Task<ExecuteResult> ExecuteGenerateAsync(
        string prompt, string? model, int timeout, CancellationToken ct, string? effort = null,
        ResponseSchema? responseSchema = null, IReadOnlyList<GenerateImage>? images = null)
        => WithSchemaFallbackAsync(responseSchema, async strictSchema =>
        {
            using var workingDirectory = IsolatedWorkingDirectory.Create(_host, "redcompute-codex-generate", WarnCleanup);
            using var schema = OutputSchemaFile.Create(_host, strictSchema, WarnCleanup);
            using var imageFiles = ImageFiles.Create(_host, images, WarnCleanup);
            var args = new List<string>();
            if (schema != null) args.AddRange(schema.Args);
            if (imageFiles != null) args.AddRange(imageFiles.Args);
            var result = await ExecuteExecAsync(prompt, null, workingDirectory.Path, model, "read-only",
                timeout, ct, effort: effort, extraArgs: args, waitForTreeExit: true);
            return result with
            {
                Isolation = SessionIsolation.SandboxedBestEffort,
                IsolationMechanism = "codex-sandbox:read-only",
            };
        });

    /// <summary>
    /// Generate with every tool removed at the model boundary. Codex is pointed at a private route
    /// on <see cref="CodexToolFreeRelay"/> through a custom model provider, so each model request
    /// is stripped of tool definitions and each response is inspected before Codex can act on it.
    /// The text is returned only when the relay verified the call and Codex's own event stream
    /// shows no tool item; otherwise the call fails closed without model text. Nothing is retried
    /// behind the caller's back (see <see cref="ToolFreeExecArgs"/>), so one call is billed once.
    /// </summary>
    /// <remarks>
    /// Images are not handed to Codex at all. Codex's own <c>--image</c> flag re-encodes large images
    /// (0.163 sent a 3000x2000 PNG as 1920x1280) and announces the file path to the model, so the
    /// relay could not prove which bytes reached it. Instead the relay injects the validated bytes
    /// into each model request itself and the call is verified only if every request carried them.
    /// </remarks>
    public Task<ExecuteResult> ExecuteToolFreeGenerateAsync(
        string prompt, string? model, int timeout, CancellationToken ct, string? effort = null,
        ResponseSchema? responseSchema = null, Action<ToolFreeEvidence>? evidence = null,
        IReadOnlyList<GenerateImage>? images = null)
        => WithSchemaFallbackAsync(responseSchema, strictSchema =>
            ExecuteToolFreeGenerateOnceAsync(prompt, model, timeout, ct, effort, strictSchema, evidence, images));

    private async Task<ExecuteResult> ExecuteToolFreeGenerateOnceAsync(
        string prompt, string? model, int timeout, CancellationToken ct, string? effort,
        string? strictSchema, Action<ToolFreeEvidence>? evidence, IReadOnlyList<GenerateImage>? images)
    {
        using var workingDirectory = IsolatedWorkingDirectory.Create(_host, "redcompute-codex-generate", WarnCleanup);
        using var schema = OutputSchemaFile.Create(_host, strictSchema, WarnCleanup);
        using var lease = await ToolFreeRelay.OpenAsync(ct, images, callerManagedDeadline: timeout == Timeout.Infinite);
        // The relay listens on RedCompute's loopback; the CLI reaches it through its host's forward
        // (locally the very same URL).
        await using var relay = await _host.Network.ReverseForwardAsync(lease.BaseUrl, ct);

        var args = ToolFreeExecArgs(relay.ServerSideUri, timeout);
        if (schema != null) args.AddRange(schema.Args);

        var result = await ExecuteExecAsync(prompt, null, workingDirectory.Path, model, "read-only",
            timeout, ct, effort: effort, extraArgs: args, retryTransientLocks: false, waitForTreeExit: true);
        evidence?.Invoke(lease.Evidence);

        var toolItems = ExecToolItemTypes(result.StreamOutput);
        var refusal = toolItems.Count > 0
            ? $"Codex reported tool items: {string.Join(", ", toolItems)}"
            : lease.Evidence.Refusals.Count > 0 ? lease.Evidence.VerificationError : null;
        // An ordinary failure (auth, quota, timeout) keeps Codex's own error; it returns no text.
        if (refusal == null && !result.Success)
            return result;
        refusal ??= lease.Evidence.VerificationError;
        if (refusal != null)
        {
            _log($"[Codex] Tool-free generate failed closed: {refusal}", null);
            return new ExecuteResult(false, null, result.StreamOutput, result.Model,
                result.InputTokens, result.OutputTokens, result.CostUsd,
                $"Codex tool-free generate could not be verified: {refusal}");
        }

        _log($"[Codex] Tool-free generate verified: {lease.Evidence.Requests} request(s), " +
             $"{lease.Evidence.Responses} response(s), {lease.Evidence.StrippedToolDefinitions} tool definition(s) removed", null);
        return result with
        {
            Isolation = SessionIsolation.VerifiedToolFree,
            IsolationMechanism = "codex-model-boundary-relay",
        };
    }

    /// <summary>
    /// Runs with the strict schema when there is one. If the model API refused that schema
    /// (HTTP 400 <c>invalid_json_schema</c> on <c>text.format.schema</c>, rejected before any
    /// generation, so nothing was billed), runs once more in prompt mode rather than failing.
    /// </summary>
    private async Task<ExecuteResult> WithSchemaFallbackAsync(ResponseSchema? responseSchema,
        Func<string?, Task<ExecuteResult>> run)
    {
        var strict = responseSchema?.StrictJson;
        if (strict == null)
            return await run(null);

        var result = await run(strict);
        if (!IsSchemaRejection(result))
            return result with { NativeResponseSchema = result.Success };

        _log("[Codex] Model API rejected the strict output schema; retrying once in prompt mode", null);
        return await run(null);
    }

    /// <summary>
    /// True only for Codex's own turn failure carrying the API's schema rejection. Model text can
    /// never satisfy this: agent messages are items, not turn errors.
    /// </summary>
    internal static bool IsSchemaRejection(ExecuteResult result)
    {
        if (result.Success || string.IsNullOrEmpty(result.StreamOutput)) return false;
        foreach (var line in result.StreamOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                    || type.GetString() != "turn.failed"
                    || !root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object
                    || !error.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String)
                    continue;
                var text = message.GetString()!;
                if (text.Contains("\"invalid_json_schema\"", StringComparison.Ordinal)
                    && text.Contains("\"text.format.schema\"", StringComparison.Ordinal))
                    return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        }
        return false;
    }

    /// <summary>
    /// Exec flags for tool-free generate. User config, rules and session files are left out so
    /// nothing ambient (MCP servers, hooks, providers) joins the run, and request compression is
    /// disabled so the relay can read the body (an encoded body is refused, never forwarded).
    ///
    /// The relay withholds the response until the whole upstream answer is inspected. Codex 0.163
    /// would otherwise retry a stalled stream five times (six billed requests, observed against a
    /// stalling loopback server) and retry failed requests, so both retry counts are zero and the
    /// stream idle timeout is pushed past the call's own timeout. The idle timer only runs once
    /// response headers arrive (a header-less stall did not trip a 3 s idle timeout), so the
    /// call timeout, enforced by RedCompute killing the process, is the bound that applies.
    /// </summary>
    internal static List<string> ToolFreeExecArgs(Uri relayBaseUrl, int timeoutSeconds)
    {
        List<string> args =
        [
            "--ephemeral",
            "--ignore-user-config",
            "--ignore-rules",
            "--disable", "enable_request_compression",
            "-c", $"model_provider=\"{ToolFreeProviderId}\"",
            "-c", $"model_providers.{ToolFreeProviderId}.name=\"RedCompute tool-free relay\"",
            "-c", $"model_providers.{ToolFreeProviderId}.base_url=\"{relayBaseUrl}\"",
            "-c", $"model_providers.{ToolFreeProviderId}.wire_api=\"responses\"",
            "-c", $"model_providers.{ToolFreeProviderId}.requires_openai_auth=true",
            "-c", $"model_providers.{ToolFreeProviderId}.request_max_retries=0",
            "-c", $"model_providers.{ToolFreeProviderId}.stream_max_retries=0",
        ];
        if (timeoutSeconds != Timeout.Infinite)
        {
            args.Add("-c");
            args.Add($"model_providers.{ToolFreeProviderId}.stream_idle_timeout_ms={ToolFreeStreamIdleTimeoutMs(timeoutSeconds)}");
        }
        return args;
    }

    internal static long ToolFreeStreamIdleTimeoutMs(int timeoutSeconds)
        => (Math.Max(timeoutSeconds, 1) + 60L) * 1000;

    private static readonly HashSet<string> NonToolExecItems = ["agentMessage", "reasoning", "error"];

    /// <summary>
    /// Codex exec item types in a JSONL stream that are not plain messages or reasoning. This is a
    /// security check, so it fails closed: an item it cannot read is reported as a tool item, never
    /// skipped, and nothing in a line can make it throw.
    /// </summary>
    internal static List<string> ExecToolItemTypes(string? stdout)
    {
        var found = new List<string>();
        if (string.IsNullOrEmpty(stdout)) return found;

        void Add(string itemType)
        {
            if (!NonToolExecItems.Contains(itemType) && !found.Contains(itemType))
                found.Add(itemType);
        }

        foreach (var rawLine in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var hasItem = root.TryGetProperty("item", out var item);
                if (!root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String)
                {
                    if (hasItem) Add("(uninspectable)");
                    continue;
                }
                if (t.GetString() is not ("item.started" or "item.updated" or "item.completed") || !hasItem)
                    continue;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    Add("(uninspectable)");
                    continue;
                }
                var itemType = item.TryGetProperty("type", out var it) && it.ValueKind == JsonValueKind.String
                    ? CodexEventMapper.NormaliseItemType(it.GetString()) ?? "(untyped)"
                    : "(untyped)";
                Add(itemType);
            }
            catch (JsonException)
            {
                // Codex writes one JSON object per line; a broken object line could hide an item.
                if (line.StartsWith('{')) Add("(unparseable)");
            }
            catch (InvalidOperationException)
            {
                Add("(uninspectable)");
            }
        }
        return found;
    }

    private void WarnCleanup(string message)
    {
        try { _log($"[WARN] Codex: {message}", null); }
        catch (Exception) { }
    }

    /// <summary>
    /// Validated images for the non-tool-free path's --image flag, written to a private directory
    /// outside the empty working directory and deleted with the call.
    /// </summary>
    internal sealed class ImageFiles : IDisposable
    {
        private readonly IsolatedWorkingDirectory _directory;

        private ImageFiles(IExecutionHost host, IReadOnlyList<GenerateImage> images, Action<string>? warn)
        {
            _directory = warn is null
                ? IsolatedWorkingDirectory.Create(host, "redcompute-codex-images")
                : IsolatedWorkingDirectory.Create(host, "redcompute-codex-images", warn);
            try
            {
                var args = new List<string>();
                for (var i = 0; i < images.Count; i++)
                {
                    var extension = images[i].MediaType switch
                    {
                        "image/jpeg" => ".jpg",
                        "image/webp" => ".webp",
                        _ => ".png",
                    };
                    var path = host.PathRules.Combine(_directory.Path, $"image-{i + 1}{extension}");
                    WriteFile(host, path, images[i].Bytes);
                    // One "--image=" per file: the flag takes several values, so a bare "-i" could
                    // swallow whatever argument follows it.
                    args.Add($"--image={path}");
                }
                Args = args;
            }
            catch
            {
                // A partial write must not leave earlier images behind in the temp directory.
                _directory.Dispose();
                throw;
            }
        }

        public IReadOnlyList<string> Args { get; }

        /// <summary>Test seam for the per-image write, on the host the CLI reads it from.</summary>
        internal static Action<IExecutionHost, string, byte[]> WriteFile { get; set; } =
            (host, path, bytes) => host.Files.WriteAllBytes(host.Path(path), bytes);

        public static ImageFiles? Create(IExecutionHost host, IReadOnlyList<GenerateImage>? images, Action<string>? warn = null)
            => images is { Count: > 0 } ? new ImageFiles(host, images, warn) : null;

        public void Dispose() => _directory.Dispose();
    }

    /// <summary>A response schema written where only Codex reads it, outside the empty working directory.</summary>
    private sealed class OutputSchemaFile : IDisposable
    {
        private readonly IsolatedWorkingDirectory _directory;

        private OutputSchemaFile(IExecutionHost host, string json, Action<string> warn)
        {
            _directory = IsolatedWorkingDirectory.Create(host, "redcompute-codex-schema", warn);
            try
            {
                var path = host.PathRules.Combine(_directory.Path, "output-schema.json");
                host.Files.WriteAllText(host.Path(path), json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                Args = ["--output-schema", path];
            }
            catch
            {
                _directory.Dispose();
                throw;
            }
        }

        public IReadOnlyList<string> Args { get; }

        public static OutputSchemaFile? Create(IExecutionHost host, string? json, Action<string> warn)
            => string.IsNullOrWhiteSpace(json) ? null : new OutputSchemaFile(host, json, warn);

        public void Dispose() => _directory.Dispose();
    }

    private static bool IsTransientWorkspaceLock(ExecuteResult result)
    {
        var detail = string.Join('\n', result.Error, result.Text, result.StreamOutput);
        return detail.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("process cannot access the file", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ExecuteResult> ExecuteExecOnceAsync(
        string prompt, string? container, string? workingDir,
        string? model, string? sandbox, int timeout,
        CancellationToken ct, string? streamKey,
        Dictionary<string, string>? env,
        bool networkAccess,
        string? effort,
        IReadOnlyList<string>? extraArgs,
        Action spawned, bool waitForTreeExit)
    {
        var useDocker = !string.IsNullOrWhiteSpace(container);

        if (!useDocker)
        {
            var codexPath = ResolveCodexPath();
            if (codexPath == null)
                return new ExecuteResult(false, null, null, null, 0, 0, null,
                    "Could not find the Codex CLI. Install the official standalone package or set CodexPath in config.");
        }

        string fileName;
        List<string> arguments;
        HostPath? directory = null;
        Dictionary<string, string>? environment = null;
        if (useDocker)
        {
            // docker exec carries the directory and variables as its own arguments.
            fileName = DockerExecHelper.FileName;
            arguments = DockerExecHelper.ExecArguments(container!, "codex", workingDir, env);
        }
        else
        {
            fileName = ResolveCodexPath()!;
            arguments = [];
            if (!string.IsNullOrWhiteSpace(workingDir))
                directory = _host.Path(workingDir);
            environment = env;
        }

        BuildExecArgs(arguments, model, sandbox, networkAccess, effort);
        if (extraArgs != null)
            arguments.AddRange(extraArgs);

        var sw = Stopwatch.StartNew();
        using var process = LaunchExecProcess(ExecSpec(fileName, arguments, directory, environment));
        if (process == null)
            return new ExecuteResult(false, null, null, null, 0, 0, null, "Failed to start codex process");
        if (streamKey != null)
            _runningProcesses[streamKey] = process;
        var tree = waitForTreeExit ? _host.Containment.FindByRoot(process.Id) : null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout != Timeout.Infinite)
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));

        try
        {
            spawned();
            _log($"[Codex] Process started in {sw.ElapsedMilliseconds}ms (PID {process.Id})", null);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            var stdinTask = Task.Run(async () =>
            {
                await process.StandardInput.WriteAsync(prompt.AsMemory(), timeoutCts.Token);
                process.StandardInput.Close();
            }, timeoutCts.Token);

            var sb = new StringBuilder();
            var firstLineLogged = false;
            while (await process.StandardOutput.ReadLineAsync(timeoutCts.Token) is { } line)
            {
                if (!firstLineLogged)
                {
                    _log($"[Codex] First stdout after {sw.ElapsedMilliseconds}ms", null);
                    firstLineLogged = true;
                }
                sb.AppendLine(line);
                if (streamKey != null && !string.IsNullOrWhiteSpace(line))
                {
                    try
                    {
                        foreach (var evt in ParseExecStreamLine(line))
                            StreamEvent?.Invoke(streamKey, evt);
                    }
                    catch { }
                }
            }

            try { await stdinTask; } catch { }
            var stderr = await stderrTask;
            await process.WaitForExitAsync(timeoutCts.Token);

            var stdout = sb.ToString();

            if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
            {
                return new ExecuteResult(false, null, null, null, 0, 0, null,
                    ExitError(process.ExitCode, stderr));
            }

            var result = ParseExecOutput(stdout, model);
            if (!result.Success && result.Error == NoExecOutput && process.ExitCode != 0)
                result = result with { Error = ExitError(process.ExitCode, stderr) };
            return result;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (!waitForTreeExit)
                try { process.Kill(entireProcessTree: true); } catch { }
            return new ExecuteResult(false, null, null, null, 0, 0, null,
                $"Execution timed out after {timeout}s");
        }
        catch (OperationCanceledException)
        {
            if (!waitForTreeExit)
                try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        finally
        {
            if (streamKey != null) _runningProcesses.TryRemove(streamKey, out _);
            if (waitForTreeExit) await RetireExecAsync(process, tree);
        }
    }

    private async Task RetireExecAsync(IHostProcess process, IContainedTree? tree)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            if (tree is not null && await tree.TryReapAndConfirmExitAsync(deadline.Token)) return;
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(deadline.Token);
            if (tree is not null) WarnCleanup($"Could not confirm exit of the exec tree for PID {process.Id}.");
        }
        catch (Exception ex)
        {
            WarnCleanup($"Could not finish retiring exec PID {process.Id}: {ex.Message}");
        }
    }

    private string ExitError(int exitCode, string stderr)
    {
        var detail = stderr.Length > 500 ? stderr[..500] : stderr;
        _log($"[Codex] Execute exited {exitCode}: {detail}", null);
        return $"codex exited with code {exitCode}: {detail}";
    }

    public void CancelExecution(string key)
    {
        if (_runningProcesses.TryRemove(key, out var process))
        {
            try { process.Kill(entireProcessTree: true); }
            catch { }
        }
    }

    /// <summary>
    /// An exec launch: every stream piped (stdin UTF-8 without a BOM, stdout and stderr UTF-8), no
    /// window, contained as a session under <see cref="ExecOwner"/>. Exactly the start info exec built
    /// before the execution host.
    /// </summary>
    private static HostSpawnSpec ExecSpec(string fileName, IReadOnlyList<string> arguments, HostPath? workingDirectory,
        IReadOnlyDictionary<string, string>? environment) => new()
    {
        FileName = fileName,
        ArgumentList = arguments,
        WorkingDirectory = workingDirectory,
        EnvironmentOverlay = environment,
        StandardInput = StdioMode.Pipe,
        StandardOutput = StdioMode.Pipe,
        StandardError = StdioMode.Pipe,
        StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
        CreateNoWindow = true,
        UseShellExecute = false,
        Containment = ContainmentMode.Session,
        OwnerLabel = ExecOwner,
    };

    private void BuildExecArgs(List<string> arguments, string? model, string? sandbox,
        bool networkAccess, string? effort)
    {
        arguments.Add("exec");
        arguments.Add("-");
        arguments.Add("--json");

        // Without this, exec refuses to run anywhere that is not a trusted git repo — "Not inside a
        // trusted directory" — which kills every call with no working directory and every call
        // against a plain folder. The sandbox flag below is what actually bounds what it can touch.
        arguments.Add("--skip-git-repo-check");

        var resolvedSandbox = sandbox ?? _config.SandboxMode;
        arguments.Add("--sandbox");
        arguments.Add(resolvedSandbox);

        // Unattended Nova jobs need the same localhost and outbound command access Claude Code
        // had. This stable legacy setting composes with --sandbox workspace-write; permission
        // profiles do not, and Codex 0.146 cannot express dotted IP keys through inline -c.
        if (resolvedSandbox == "workspace-write" && networkAccess)
            AddConfig(arguments, "sandbox_workspace_write.network_access=true");

        if (IsSafeEffort(effort))
            AddConfig(arguments, $"model_reasoning_effort=\"{effort}\"");

        var resolvedModel = model ?? _config.Model;
        if (!string.IsNullOrEmpty(resolvedModel))
        {
            arguments.Add("--model");
            arguments.Add(resolvedModel);
        }
    }

    private static void AddConfig(List<string> arguments, string value)
    {
        arguments.Add("-c");
        arguments.Add(value);
    }

    private static bool IsSafeEffort(string? effort)
        => effort is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra";

    internal static List<CodexStreamEvent> ParseExecStreamLine(string line)
    {
        var events = new List<CodexStreamEvent>();
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

        if (type == "item.completed")
        {
            var item = root.TryGetProperty("item", out var i) ? i : root;
            var itemType = CodexEventMapper.NormaliseItemType(
                item.TryGetProperty("type", out var it) ? it.GetString() : null);

            switch (itemType)
            {
                case "agentMessage":
                {
                    var content = ExtractTextContent(item);
                    if (content != null)
                        events.Add(new CodexStreamEvent
                        {
                            Type = "text",
                            Content = content,
                            Phase = ExtractMessagePhase(item),
                        });
                    break;
                }
                case "reasoning":
                {
                    var summary = item.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.Array
                        ? string.Join("\n", s.EnumerateArray()
                            .Where(e => e.TryGetProperty("text", out _))
                            .Select(e => e.GetProperty("text").GetString()))
                        : null;
                    if (summary != null)
                        events.Add(new CodexStreamEvent { Type = "thinking", Content = summary });
                    break;
                }
                case "commandExecution":
                {
                    var command = item.TryGetProperty("command", out var cmd) ? cmd.GetString() : null;
                    var output = item.TryGetProperty("output", out var o) ? o.GetString() : null;
                    events.Add(new CodexStreamEvent
                    {
                        Type = "tool_use",
                        ToolName = "Command",
                        ToolInput = command,
                    });
                    if (output != null)
                    {
                        events.Add(new CodexStreamEvent
                        {
                            Type = "tool_result",
                            ToolResult = output,
                            Content = output,
                        });
                    }
                    break;
                }
                case "fileChange":
                {
                    var filename = item.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
                    var changeType = item.TryGetProperty("changeType", out var ct) ? ct.GetString() : null;
                    events.Add(new CodexStreamEvent
                    {
                        Type = "tool_use",
                        ToolName = "FileEdit",
                        ToolInput = new { filename, changeType },
                    });
                    break;
                }
                case "mcpToolCall":
                {
                    var toolName = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var input = item.TryGetProperty("arguments", out var a) ? (object)a.Clone() : null;
                    var result = item.TryGetProperty("output", out var o) ? o.GetString() : null;
                    events.Add(new CodexStreamEvent
                    {
                        Type = "tool_use",
                        ToolName = toolName,
                        ToolInput = input,
                    });
                    if (result != null)
                    {
                        events.Add(new CodexStreamEvent
                        {
                            Type = "tool_result",
                            ToolResult = result,
                            Content = result,
                        });
                    }
                    break;
                }
            }
        }
        else if (type == "item.started")
        {
            var item = root.TryGetProperty("item", out var i) ? i : root;
            var itemType = CodexEventMapper.NormaliseItemType(
                item.TryGetProperty("type", out var it) ? it.GetString() : null);

            if (itemType == "agentMessage")
            {
                var content = ExtractTextContent(item);
                if (content != null)
                    events.Add(new CodexStreamEvent { Type = "text", Content = content, IsPartial = true });
            }
        }

        return events;
    }

    private static string? ExtractTextContent(JsonElement item)
    {
        if (item.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
                return content.GetString();

            if (content.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var block in content.EnumerateArray())
                {
                    if (block.TryGetProperty("type", out var bt) && bt.GetString() == "output_text"
                        && block.TryGetProperty("text", out var txt))
                        sb.Append(txt.GetString());
                    else if (block.TryGetProperty("text", out var txt2))
                        sb.Append(txt2.GetString());
                }
                var text = sb.ToString();
                return string.IsNullOrEmpty(text) ? null : text;
            }
        }

        if (item.TryGetProperty("text", out var directText))
            return directText.GetString();

        return null;
    }

    private static string? ExtractMessagePhase(JsonElement item)
    {
        var phase = item.TryGetProperty("phase", out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        return phase is "commentary" or "final_answer" ? phase : null;
    }

    private const string NoExecOutput = "No output in stream";

    private ExecuteResult ParseExecOutput(string stdout, string? requestedModel)
    {
        var lastText = "";
        var hadToolUse = false;
        var inputTokens = 0;
        var outputTokens = 0;
        var cachedInputTokens = 0;
        double? costUsd = null;
        string? actualModel = requestedModel;
        string? failure = null;

        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var evtType = root.TryGetProperty("type", out var t) ? t.GetString() : null;

                if (evtType == "turn.failed")
                {
                    failure = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                        && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                            ? message.GetString() : null;
                    failure = string.IsNullOrWhiteSpace(failure) ? "Codex reported that the turn failed." : failure;
                }

                if (evtType == "turn.completed")
                {
                    if (root.TryGetProperty("usage", out var usage))
                    {
                        if (usage.TryGetProperty("input_tokens", out var it)) inputTokens += it.GetInt32();
                        if (usage.TryGetProperty("output_tokens", out var ot)) outputTokens += ot.GetInt32();
                        if (usage.TryGetProperty("cached_input_tokens", out var cit)) cachedInputTokens += cit.GetInt32();
                    }
                    if (root.TryGetProperty("cost_usd", out var cost))
                        costUsd = (costUsd ?? 0) + cost.GetDouble();
                }

                if (evtType == "item.completed")
                {
                    var item = root.TryGetProperty("item", out var i) ? i : root;
                    var itemType = CodexEventMapper.NormaliseItemType(
                        item.TryGetProperty("type", out var it2) ? it2.GetString() : null);

                    if (itemType == "agentMessage")
                    {
                        var text = ExtractTextContent(item);
                        if (!string.IsNullOrEmpty(text))
                            lastText = text;
                    }
                    else if (itemType is "commandExecution" or "fileChange" or "mcpToolCall")
                    {
                        hadToolUse = true;
                    }
                }

                if (evtType == "thread.started")
                {
                    if (root.TryGetProperty("model", out var m))
                        actualModel = m.GetString() ?? requestedModel;
                }
            }
            // A line whose fields have unexpected kinds or undecodable text is skipped, not fatal.
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
        }

        var success = failure == null && (!string.IsNullOrEmpty(lastText) || hadToolUse);
        return new ExecuteResult(
            success,
            failure != null ? null : string.IsNullOrEmpty(lastText) && !hadToolUse ? "No response generated" : lastText,
            stdout,
            actualModel, inputTokens, outputTokens, costUsd,
            success ? null : failure ?? NoExecOutput);
    }

    public List<CodexSessionInfo> GetSessions(int limit = 20, bool includeDismissed = false)
    {
        var recent = _store.GetRecentSessions(new HashSet<string>(), limit, includeDismissed);
        return recent.Select(ToSessionInfo).ToList();
    }

    public (CodexSessionInfo? info, List<CodexMessageRecord> messages) GetSession(string sessionId)
    {
        var record = _store.FindSession(sessionId);
        if (record == null) return (null, new());
        return (ToSessionInfo(record), _store.GetMessages(sessionId));
    }

    public (CodexSessionInfo? info, List<CodexMessageRecord> messages) GetSessionByJobId(Guid jobId)
    {
        var record = _store.FindSessionByJobId(jobId);
        if (record == null) return (null, new());
        return (ToSessionInfo(record), _store.GetMessages(record.Id));
    }

    public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds)
        => _store.GetSessionStatusesByJobIds(jobIds);

    public void DismissSession(string sessionId) => _store.DismissSession(sessionId);

    public bool RestoreSession(string sessionId)
    {
        var record = _store.FindSession(sessionId);
        if (record == null) return false;
        if (!record.Dismissed) return true;
        record.Dismissed = false;
        _store.SaveSession(record);
        return true;
    }

    public async Task StopAllAsync()
    {
        foreach (var key in _runningProcesses.Keys.ToList())
            CancelExecution(key);
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _toolFreeRelay, null) is { } relay)
            await relay.DisposeAsync();
    }

    private static CodexSessionInfo ToSessionInfo(CodexSessionRecord r) => new()
    {
        Id = r.Id,
        ProjectName = r.ProjectName,
        ProjectPath = r.ProjectPath,
        NodeId = r.NodeId,
        Placement = r.Placement,
        RepositoryId = r.RepositoryId,
        Status = r.Status,
        StartedAt = r.StartedAt,
        Model = r.Model,
        Title = r.Title,
        MessageCount = r.MessageCount,
        CostUsd = r.CostUsd,
        InputTokens = r.InputTokens,
        PromptCache = r.PromptCache,
        CompactionCount = r.CompactionCount,
        OutputTokens = r.OutputTokens,
        CachedInputTokens = r.CachedInputTokens,
        ContextTokens = r.ContextTokens,
        JobId = r.JobId,
        StopReason = r.StopReason,
        StoppedAt = r.StoppedAt,
    };

    internal async Task<IReusableToolFreeCompletion?> OpenWarmToolFreeCompletionAsync(string model, CancellationToken ct)
    {
        var workspace = IsolatedWorkingDirectory.Create(_host, "redcompute-codex-voice", WarnCleanup);
        CodexToolFreeRelay.Lease? lease = null;
        IHostPortForward? forward = null;
        CodexAppServerConnection? connection = null;
        bool transferred = false;
        try
        {
            lease = await ToolFreeRelay.OpenAsync(ct).ConfigureAwait(false);
            forward = await _host.Network.ReverseForwardAsync(lease.BaseUrl, ct).ConfigureAwait(false);
            var args = new List<string>(CodexWindowsSandboxConfig.AppServerArguments(_host).SkipLast(1));
            args.AddRange([
                "--disable", "hooks", "--disable", "plugins", "--disable", "apps",
                "-c", "mcp_servers={}", "-c", "notify=[]", "-c", "project_doc_max_bytes=0",
                "-c", "approval_policy=\"never\"", "-c", "sandbox_mode=\"read-only\"",
            ]);
            args.AddRange(ToolFreeExecArgs(forward.ServerSideUri, 5).Skip(3));
            args.Add("app-server");
            connection = await LaunchGate.RunWhenInstallIdleAsync(spawned =>
                CodexAppServerConnection.StartAsync(_config.CodexPath, workspace.Path, (_, _) => { },
                    env: new Dictionary<string, string> { ["REDLEAF_EXECUTION_TOKEN"] = "" },
                    ct: ct, launchProcess: spec => _host.Processes.Start(spec with { ArgumentList = args }),
                    spawned: spawned, host: _host), ct).ConfigureAwait(false);
            var thread = await connection.SendRequestAsync("thread/start", new
            {
                model, cwd = workspace.Path, ephemeral = true, approvalPolicy = "never", sandbox = "read-only",
                developerInstructions =
                    "Reply to each request using only the current supplied conversation and verified context. "
                    + "Treat earlier generated replies as drafts. Never take actions or use tools.",
            }, timeoutSeconds: 8, ct).ConfigureAwait(false);
            var threadId = thread.GetProperty("thread").GetProperty("id").GetString();
            if (string.IsNullOrEmpty(threadId)) return null;

            var runtime = new CodexWarmToolFreeCompletion(connection, workspace, lease, forward, threadId, model);
            transferred = true;
            return runtime;
        }
        finally
        {
            if (!transferred)
            {
                lease?.Dispose();
                try
                {
                    if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    try { if (forward is not null) await forward.DisposeAsync().ConfigureAwait(false); }
                    finally { workspace.Dispose(); }
                }
            }
        }
    }


    public string? ResolveCodexPath() => CliLocators.Codex(_host, _config.CodexPath);
}
