using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Plugin.ClaudeCode;

/// <summary>
/// Keeps a session's prompt cache warm: a throwaway <c>--fork-session</c> of the conversation, launched with
/// the session's own arguments and environment, whose one short request reads the cache and so restarts its
/// lifetime. It is not saved, its process never becomes the session's, and it cannot run a tool.
/// </summary>
public partial class ClaudeSessionService
{
    /// <summary>Containment owner of a cache refresh.</summary>
    internal const string KeepWarmOwner = "claude-code-keep-warm";

    /// <summary>
    /// The only lifetime kept warm, in seconds, and only when the session's own latest real request reported it.
    /// A 5-minute cache would need a refresh every few minutes; an unknown one may already be gone.
    /// </summary>
    internal const int KeepWarmTtlSeconds = 3600;

    /// <summary>
    /// Refreshed 57 minutes after the last use, until 3 hours after the last real request: the point where two weeks
    /// of sessions, replayed on 2026-12-27, saved the most. Not earlier: a session with an hourly heartbeat comes
    /// back by itself after up to about 58 minutes, and would pay for a refresh it does not need every hour. A 1-hour cache write costs twice the input
    /// price (Anthropic's pricing page, checked 2026-12-19).
    /// </summary>
    internal static readonly PromptCacheKeepWarmPolicy KeepWarmPolicy =
        new(RefreshBefore: TimeSpan.FromMinutes(3), StopAfter: TimeSpan.FromHours(3), WriteMultiplier: 2.0);

    internal TimeSpan KeepWarmTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Test seam: a fork asked to use a tool must still not run it.</summary>
    internal string KeepWarmPrompt { get; set; } = PromptCacheKeepWarmSettings.Prompt;

    /// <summary>Test seam for the refresh process; the default is the execution host.</summary>
    internal Func<HostSpawnSpec, IHostProcess?>? LaunchKeepWarmProcess { get; set; }

    internal event Action<PromptCacheRequestObservation>? PromptCacheRequestObserved;

    // Counted until there are two: more change nothing.
    private readonly ConcurrentDictionary<string, int> _keepWarmTurns = new();

    private void ReportPromptCacheRequest(ManagedSession session, DateTimeOffset? previousRequestAt)
    {
        if (session.Info.PromptCache is not { LastRequestAt: { } requestAt } || requestAt == previousRequestAt) return;
        try
        {
            PromptCacheRequestObserved?.Invoke(new(session.Info.Id, previousRequestAt, requestAt,
                session.LatestPromptCacheRequest?.CachedInputTokens ?? 0, session.Info.Model));
        }
        catch (Exception ex) { _log($"[Claude] Cache request observer failed: {ex.Message}", session.Info.JobId); }
    }

    internal IReadOnlyList<PromptCacheKeepWarmCandidate> GetKeepWarmCandidates(DateTimeOffset since)
        => _sessionStore.GetSessionsActiveSince(since)
            .Select(KeepWarmCandidate).OfType<PromptCacheKeepWarmCandidate>()
            .Where(candidate => candidate.LastRequestAt >= since)
            .ToArray();

    internal PromptCacheKeepWarmCandidate? GetKeepWarmCandidate(string sessionId)
        => _sessionStore.FindSession(sessionId) is { } record ? KeepWarmCandidate(record) : null;

    private PromptCacheKeepWarmCandidate? KeepWarmCandidate(ClaudeSessionRecord record)
    {
        // A loaded session's row can be behind its live state.
        var info = _sessions.TryGetValue(record.Id, out var live) ? live.Info : ToUnloadedSessionInfo(record);
        if (record.Dismissed || string.IsNullOrEmpty(info.ClaudeSessionId)
            || info.PromptCache is not { TtlSeconds: KeepWarmTtlSeconds, InvalidatedBy: null, LastRequestAt: { } requestAt }
            // A pending rollback: the next launch continues from an earlier point of the conversation.
            || _sessionStore.GetForkTarget(record.Id) is not null)
            return null;
        // A running turn's own messages are still being written.
        if (!_keepWarmTurns.TryGetValue(record.Id, out var turns) && info.Status is not (SessionStatus.Active or SessionStatus.Starting)
            && (turns = _sessionStore.CountUserTurns(record.Id)) >= 2)
            _keepWarmTurns[record.Id] = turns;
        return new(record.Id, info.JobId, info.Model, (Core.Sessions.SessionStatus)(int)info.Status, info.StopReason, requestAt,
            TimeSpan.FromSeconds(KeepWarmTtlSeconds), turns, info.PromptCache.LatestRequest?.InputTokens);
    }

    internal async Task<PromptCacheRefresh> RefreshPromptCacheAsync(PromptCacheRefreshRequest request, CancellationToken ct)
    {
        static PromptCacheRefresh NotLaunched(string why) => new(PromptCacheRefreshOutcome.NotLaunched, Error: why);

        if (_sessionStore.FindSession(request.SessionId) is not { } record || KeepWarmCandidate(record) is null)
            return NotLaunched("the session's cache cannot be kept any more");
        if (!_host.Files.DirectoryExists(_host.Path(record.ProjectPath)))
            return NotLaunched("the session's folder is gone");
        if (ResolveClaudePath() is not { } claudePath)
            return NotLaunched("the claude CLI was not found");

        var saveHook = ClaudeWorkspaceSaveHookScope.For(record.Id);
        var scratch = await SessionScratch.ForSessionAsync(_scratchAllocator, _host, record.Id, record.ScratchDirectory, _log)
            ?? SessionScratchChoice.AsGiven(record.ScratchDirectory);
        return await LaunchGate.RunWhenInstallIdleAsync(async spawned =>
        {
            var handoffFile = PrepareHandoffInstructionsFile(record.Id, record.DeveloperInstructions);
            if (handoffFile is null && DeveloperInstructionLaunchError(claudePath, record.DeveloperInstructions) is { } error)
                return NotLaunched(error);
            var (arguments, environment, _) = await BuildResumeLaunchAsync(record, claudePath, record.DeveloperInstructions,
                handoffFile, scratch.Launch, forkTarget: null, saveHook, request.Provenance, ct);
            AsKeepWarmFork(arguments);
            var spec = CliSpec(claudePath, arguments, _host.Path(record.ProjectPath), environment, KeepWarmOwner);
            if (!await request.ConfirmLaunch()) return NotLaunched("no longer wanted");
            return await RunKeepWarmForkAsync(spec, spawned, ct) with { StartupTokens = ReadStartupTokens(record) };
        }, ct);
    }

    /// <summary>
    /// Turns a session's own launch into the throwaway fork. Nothing here may change the cached prefix: the
    /// tool definitions stay in the request, so no tool is removed or denied by name. Execution is blocked
    /// instead: every tool needs an approval (an explicit ask rule holds in every permission mode, bypass
    /// included) and nobody gives one, and <see cref="RunKeepWarmForkAsync"/> ends the process at the first
    /// tool call. Hooks are off, so the fork triggers none of the person's own.
    /// </summary>
    internal static void AsKeepWarmFork(List<string> arguments)
    {
        arguments.Insert(0, "-p");
        arguments.AddRange(["--fork-session", "--no-session-persistence", "--max-turns", "1"]);
        // A launch may already carry settings (the native MCP guard, a worker's save hook); the CLI takes one.
        var index = arguments.IndexOf("--settings");
        var settings = index >= 0 ? JsonNode.Parse(arguments[index + 1])!.AsObject() : [];
        settings["disableAllHooks"] = true;
        settings["permissions"] = new JsonObject { ["ask"] = new JsonArray("*") };
        if (index >= 0) arguments[index + 1] = settings.ToJsonString();
        else arguments.AddRange(["--settings", settings.ToJsonString()]);
    }

    private async Task<PromptCacheRefresh> RunKeepWarmForkAsync(HostSpawnSpec spec, Action spawned, CancellationToken ct)
    {
        IHostProcess? process;
        try { process = LaunchKeepWarmProcess is { } launch ? launch(spec) : _host.Processes.Start(spec); }
        catch (Exception ex) { return new(PromptCacheRefreshOutcome.Failed, Error: $"The CLI did not start: {ex.Message}"); }
        if (process is null) return new(PromptCacheRefreshOutcome.Failed, Error: "The CLI did not start");

        using (process)
        {
            spawned();
            var reading = new ClaudeKeepWarmReading();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(KeepWarmTimeout);
            try
            {
                process.ErrorLine += _ => { };
                process.BeginErrorReadLine();
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    type = "user",
                    message = new { role = "user", content = KeepWarmPrompt },
                    parent_tool_use_id = (string?)null,
                }).AsMemory(), timeout.Token);
                await process.StandardInput.FlushAsync(timeout.Token);
                while (!reading.Finished && await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                    reading.Read(line);
                return reading.Result();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return reading.Result($"No answer within {KeepWarmTimeout.TotalSeconds:0} s");
            }
            catch (IOException ex)
            {
                return reading.Result($"The CLI ended early: {ex.Message}");
            }
            finally
            {
                // Always, and at once: the answer is in, and a fork left running could start background work.
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    /// <summary>What the conversation's first request read from cache, from the CLI's own transcript.</summary>
    private long? ReadStartupTokens(ClaudeSessionRecord record)
    {
        try
        {
            if (record.ClaudeSessionId is not { } nativeId || ClaudeTranscriptPaths.FindTranscript(
                    _host, record.ProjectPath, nativeId, ProjectsRootOverride) is not { } path) return null;
            using var stream = _host.Files.OpenRead(_host.Path(path), FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
                if (ReadStartupTokens(line) is { } tokens) return tokens;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static long? ReadStartupTokens(string transcriptLine)
    {
        if (!transcriptLine.Contains("\"cache_read_input_tokens\"", StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(transcriptLine);
            var root = document.RootElement;
            return ReadOptionalString(root, "type") == "assistant"
                && !(root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True)
                && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("usage", out var usage) && ReadPromptCacheCounts(usage) is { InputTokens: > 0 } counts
                    ? counts.CachedInputTokens : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// What a refresh's stream-json output says: its usage, and whether it must end now. Never its cost: the CLI
    /// resumes with the total the session's last process left in the transcript, so <c>total_cost_usd</c> can be
    /// dollars of earlier work on top of a refresh of cents. The tokens price it instead.
    /// </summary>
    internal sealed class ClaudeKeepWarmReading
    {
        private PromptCacheCounts? _counts;
        private long? _output;
        private bool _shorterLifetime;
        private string? _model;
        private DateTimeOffset? _limitResetsAt;
        private bool _answered;
        private string? _error;

        /// <summary>The process has nothing left to do, or must not go on.</summary>
        public bool Finished { get; private set; }

        public void Read(string line)
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(line); }
            catch (JsonException) { return; }
            using (document)
                if (document.RootElement.ValueKind == JsonValueKind.Object) Read(document.RootElement);
        }

        private void Read(JsonElement root)
        {
            switch (ReadOptionalString(root, "type"))
            {
                case "stream_event" when root.TryGetProperty("event", out var evt):
                    ReadEvent(evt);
                    break;
                case "assistant" when root.TryGetProperty("message", out var message) && CallsTool(message):
                // Something asked to run. Nobody answers it.
                case "control_request":
                    EndAtTool();
                    break;
                // The fork would summarize the conversation instead of reading its cache.
                case "system" when ReadOptionalString(root, "status") == "compacting"
                    || ReadOptionalString(root, "subtype") == "compact_boundary":
                    _error = "The conversation is due for compaction";
                    Finished = true;
                    break;
                case "rate_limit_event" when root.TryGetProperty("rate_limit_info", out var limit)
                    && ReadOptionalString(limit, "status") == "rejected"
                    && limit.TryGetProperty("resetsAt", out var resets) && resets.ValueKind == JsonValueKind.Number
                    && resets.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800:
                    _limitResetsAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    break;
                case "result":
                    ReadResult(root);
                    break;
            }
        }

        private void ReadEvent(JsonElement evt)
        {
            switch (ReadOptionalString(evt, "type"))
            {
                case "message_start" when evt.TryGetProperty("message", out var message):
                    _model = ReadOptionalString(message, "model") ?? _model;
                    if (message.TryGetProperty("usage", out var usage)) ReadUsage(usage);
                    break;
                case "message_delta" when evt.TryGetProperty("usage", out var delta):
                    _output = Count(delta, "output_tokens") ?? _output;
                    break;
                case "content_block_start" when evt.TryGetProperty("content_block", out var block) && IsToolCall(block):
                    EndAtTool();
                    break;
            }
        }

        private void ReadUsage(JsonElement usage)
        {
            _counts = ReadPromptCacheCounts(usage) is { InputTokens: > 0 } counts ? counts : _counts;
            // All that is known when the answer is cut off at a tool call.
            _output ??= Count(usage, "output_tokens");
            _shorterLifetime |= usage.TryGetProperty("cache_creation", out var creation)
                && Count(creation, "ephemeral_5m_input_tokens") > 0;
        }

        private void ReadResult(JsonElement root)
        {
            Finished = true;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (_counts is null) ReadUsage(usage);
                _output = Count(usage, "output_tokens") is > 0 and var output ? output : _output;
            }
            _error = ReadTerminalResultError(root);
            _answered = _error is null;
        }

        private void EndAtTool()
        {
            // The request itself did its work: its input was read before the model answered.
            _answered = _counts is not null;
            _error = _answered ? null : "The fork asked for a tool";
            Finished = true;
        }

        public PromptCacheRefresh Result(string? interrupted = null)
        {
            var error = _answered ? null : _error ?? interrupted ?? "The CLI ended without an answer";
            var outcome = error is null
                ? _counts is null ? PromptCacheRefreshOutcome.Failed
                    : _shorterLifetime ? PromptCacheRefreshOutcome.ShorterLifetime : PromptCacheRefreshOutcome.Completed
                : IsUsageLimitError(error) || _limitResetsAt is not null
                    ? PromptCacheRefreshOutcome.UsageLimited : PromptCacheRefreshOutcome.Failed;
            return new(outcome, _model, _counts?.InputTokens, _counts?.CachedInputTokens,
                _counts is { } counts ? counts.InputTokens - counts.CachedInputTokens : null, _output, CostUsd: null,
                error ?? (_counts is null ? "The CLI reported no usage" : null), _limitResetsAt);
        }

        private static bool CallsTool(JsonElement message)
            => message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                && content.EnumerateArray().Any(IsToolCall);

        private static bool IsToolCall(JsonElement block)
            => ReadOptionalString(block, "type") is { } type && type.EndsWith("tool_use", StringComparison.Ordinal);

        private static long? Count(JsonElement value, string name)
            => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
                && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var count) ? count : null;
    }
}
