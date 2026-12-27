using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Codex;

/// <summary>
/// Keeps a session's prompt cache warm: an ephemeral <c>thread/fork</c> in an app-server of its own, launched with
/// the session's own environment and configuration, whose one short turn reads the cache. The fork is never written
/// to disk, never becomes the session's connection, and cannot run a tool.
/// </summary>
public sealed partial class CodexInteractiveService
{
    internal TimeSpan KeepWarmTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Test seam: a fork asked to use a tool must still not run it.</summary>
    internal string KeepWarmPrompt { get; set; } = PromptCacheKeepWarmSettings.Prompt;

    internal event Action<PromptCacheRequestObservation>? PromptCacheRequestObserved;

    // Counted until there are two: more change nothing.
    private readonly ConcurrentDictionary<string, int> _keepWarmTurns = new();

    private void ReportPromptCacheRequest(CodexSessionInfo info, DateTimeOffset? previousRequestAt, DateTimeOffset requestAt, string? model)
    {
        try
        {
            PromptCacheRequestObserved?.Invoke(new(info.Id, previousRequestAt, requestAt,
                info.PromptCache?.LatestRequest?.CachedInputTokens ?? 0, model));
        }
        catch (Exception ex) { _log($"[Codex] Cache request observer failed: {ex.Message}", info.JobId); }
    }

    /// <summary>An item that is a tool at work, not something the model said.</summary>
    private static bool IsToolItem(JsonElement parameters)
        => parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("item", out var item)
            && item.ValueKind == JsonValueKind.Object && CodexEventMapper.NormaliseItemType(Str(item, "type"))
                is not (null or "userMessage" or "agentMessage" or "reasoning" or "plan");

    internal IReadOnlyList<PromptCacheKeepWarmCandidate> GetKeepWarmCandidates(DateTimeOffset since)
        => _store.GetSessionsActiveSince(since)
            .Select(KeepWarmCandidate).OfType<PromptCacheKeepWarmCandidate>()
            .Where(candidate => candidate.LastRequestAt >= since)
            .ToArray();

    internal PromptCacheKeepWarmCandidate? GetKeepWarmCandidate(string sessionId)
        => _store.FindSession(sessionId) is { } record ? KeepWarmCandidate(record) : null;

    private PromptCacheKeepWarmCandidate? KeepWarmCandidate(CodexSessionRecord record)
    {
        // A loaded session's row can be behind its live state.
        var info = _sessions.TryGetValue(record.Id, out var live) ? live.Info : ToInfo(record);
        if (record.Dismissed || string.IsNullOrEmpty(info.ThreadId)
            || info.PromptCache is not { GuaranteedSeconds: { } seconds, InvalidatedBy: null, LastRequestAt: { } requestAt }
            // The next request runs the session's present model: its cache is the one that counts.
            || CodexPromptCache.GuaranteedSecondsFor(info.Model) is null
            || CodexProvider.UnifiedStatus(info.Status) is not { } status)
            return null;
        // A running turn's own messages are still being written.
        if (!_keepWarmTurns.TryGetValue(record.Id, out var turns) && info.Status is not ("Active" or "Starting")
            && (turns = _store.CountUserTurns(record.Id)) >= 2)
            _keepWarmTurns[record.Id] = turns;
        return new(record.Id, info.JobId, info.Model, status, info.StopReason, requestAt,
            TimeSpan.FromSeconds(seconds), turns, info.PromptCache.LatestRequest?.InputTokens);
    }

    internal async Task<PromptCacheRefresh> RefreshPromptCacheAsync(PromptCacheRefreshRequest request, CancellationToken ct)
    {
        static PromptCacheRefresh NotLaunched(string why) => new(PromptCacheRefreshOutcome.NotLaunched, Error: why);

        if (_store.FindSession(request.SessionId) is not { ThreadId: not null } record || KeepWarmCandidate(record) is null)
            return NotLaunched("the session's cache cannot be kept any more");
        if (!ProjectPathExists(record.ProjectPath))
            return NotLaunched("the session's folder is gone");

        var info = ToInfo(record);
        var conversationOnly = SessionExecutionProfile.IsConversationOnly(record.ExecutionProfile);
        var scratch = conversationOnly ? null
            : await SessionScratch.ForSessionAsync(_scratchAllocator, _host, record.Id, record.ScratchDirectory, _log);
        if (scratch is not null) info.ScratchDirectory = scratch.Persisted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        timeout.CancelAfter(KeepWarmTimeout);
        try
        {
            return await LaunchGate.RunWhenInstallIdleAsync(async spawned =>
            {
                if (!await request.ConfirmLaunch()) return NotLaunched("no longer wanted");
                await using var conn = await OpenAppServerAsync(record.Id, record.ProjectPath,
                    scratch is null ? ScratchDirectoryForResume(record) : scratch.Launch, suiteAccess: !conversationOnly,
                    _jobLifecycle.IsConfidentialOrUnknown(info), spawned, experimentalApi: true, timeout.Token);
                // Its own exit is the end of the fork: nothing is worth a clean shutdown.
                try { return await RunKeepWarmForkAsync(conn, info, request, timeout.Token); }
                finally { conn.Kill(); }
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested)
        {
            return new(PromptCacheRefreshOutcome.Failed, info.Model, Error: $"No answer within {KeepWarmTimeout.TotalSeconds:0} s");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new((ex as CodexAppServerException)?.Failure == SessionTurnFailure.UsageLimit
                || SessionTurnErrors.IsUsageLimit(ex.Message)
                    ? PromptCacheRefreshOutcome.UsageLimited : PromptCacheRefreshOutcome.Failed, info.Model, Error: ex.Message);
        }
    }

    private async Task<PromptCacheRefresh> RunKeepWarmForkAsync(CodexAppServerConnection conn, CodexSessionInfo info,
        PromptCacheRefreshRequest request, CancellationToken ct)
    {
        var reading = new CodexKeepWarmReading();
        conn.ServerRequest += (id, method, parameters) =>
        {
            // Every approval, question and tool call: nobody is there to give one.
            _ = conn.RespondErrorAsync(id, "Declined: this fork only keeps the prompt cache warm");
            reading.ToolAsked(method);
        };
        conn.Notification += reading.Read;
        conn.Exited += code => reading.Ended($"codex app-server exited with code {code}");

        info.WritableScratchDirectory = await ResolveWritableScratchAsync(info, conn.InitializeResult, () => request.Provenance);
        var threadConfig = await ReadThreadConfigAsync(conn, info);
        var forked = await conn.SendRequestAsync("thread/fork", BuildKeepWarmForkParams(info, threadConfig), 60, ct);
        if (ThreadIdFromStartResult(forked) is not { } forkId || forkId == info.ThreadId)
            return new(PromptCacheRefreshOutcome.Failed, info.Model, Error: "Codex did not fork the thread");

        var startupTokens = ReadStartupTokens(conn, info.ThreadId!);
        info.ThreadId = forkId;
        reading.ThreadId = forkId;
        await conn.SendRequestAsync("turn/start", BuildKeepWarmTurnParams(info), 60, ct);
        await reading.Completion.WaitAsync(ct);
        return reading.Result(info.Model) with { StartupTokens = startupTokens };
    }

    /// <summary>
    /// The session's own thread/resume, asked of thread/fork: never written to disk, its history not returned (a
    /// paginated thread refuses to). Only RedLeaf's gateway asks before a tool instead of running it, which leaves the
    /// tool definitions as they are.
    /// </summary>
    internal static JsonObject BuildKeepWarmForkParams(CodexSessionInfo info, Dictionary<string, object> threadConfig)
    {
        var parameters = JsonSerializer.SerializeToNode(BuildThreadResumeParams(info, threadConfig))!.AsObject();
        parameters["ephemeral"] = true;
        parameters["excludeTurns"] = true;
        if (parameters["config"]?["mcp_servers"]?[LeafMcpGateway.ServerName] is JsonObject leaf)
            leaf["default_tools_approval_mode"] = "prompt";
        return parameters;
    }

    /// <summary>
    /// The session's own turn, except that its sandbox can write nothing and reach nothing. Without that a session
    /// with full access can start a command in the moment before the fork is killed. Codex tells the model about the
    /// new sandbox at the end of the conversation, so the cached prefix is still read whole; it costs about 2,500
    /// uncached tokens (measured on gpt-6.2-sol, 2026-12-27: 15,417 of the 15,420 tokens before it read from cache).
    /// </summary>
    internal JsonObject BuildKeepWarmTurnParams(CodexSessionInfo info)
    {
        var parameters = JsonSerializer.SerializeToNode(BuildTurnStartParams(info,
            BuildTurnInput([SessionInputPart.TextPart(KeepWarmPrompt)])))!.AsObject();
        parameters["sandboxPolicy"] = new JsonObject { ["type"] = "readOnly", ["networkAccess"] = false };
        return parameters;
    }

    /// <summary>What the thread's first request read from cache, from Codex's own rollout.</summary>
    private long? ReadStartupTokens(CodexAppServerConnection conn, string threadId)
    {
        try
        {
            var home = Str(conn.InitializeResult, "codexHome") ?? _host.PathRules.Combine(
                _host.Platform.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            var root = _host.Path(_host.PathRules.Combine(home, "sessions"));
            if (!_host.Files.DirectoryExists(root)) return null;
            foreach (var file in _host.Files.EnumerateFiles(root, $"rollout-*{threadId}.jsonl", SearchOption.AllDirectories))
            {
                using var stream = _host.Files.OpenRead(file, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                    if (ReadStartupTokens(line) is { } tokens) return tokens;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    internal static long? ReadStartupTokens(string rolloutLine)
    {
        if (!rolloutLine.Contains("\"token_count\"", StringComparison.Ordinal)) return null;
        try
        {
            using var document = JsonDocument.Parse(rolloutLine);
            return document.RootElement.TryGetProperty("payload", out var payload) && Str(payload, "type") == "token_count"
                && payload.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("last_token_usage", out var last)
                && PromptCacheCounts.From(Long(last, "input_tokens"), Long(last, "cached_input_tokens")) is { } counts
                    ? counts.CachedInputTokens : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>What the fork's app-server says: its turn's usage, and whether it must end now.</summary>
    internal sealed class CodexKeepWarmReading
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        private JsonElement? _usage;
        private CodexTurnFailure? _failure;
        private string? _error;

        /// <summary>The fork's thread. Until it is known nothing counts.</summary>
        public string? ThreadId { get; set; }

        // Opening a thread repeats the usage it already had, so only what the fork's own turn reports counts.
        private string? _turnId;

        /// <summary>The turn is over, or must not go on.</summary>
        public Task Completion => _completion.Task;

        public void Read(string method, JsonElement parameters)
        {
            if (ThreadId is null || Str(parameters, "threadId") is { } thread && thread != ThreadId) return;
            switch (method.Replace('.', '/'))
            {
                case "turn/started" when parameters.TryGetProperty("turn", out var started):
                    _turnId = Str(started, "id");
                    break;
                case "thread/tokenUsage/updated" when _turnId is not null && Str(parameters, "turnId") == _turnId
                    && parameters.TryGetProperty("tokenUsage", out var usage)
                    && usage.TryGetProperty("last", out var last):
                    lock (_gate) _usage = last.Clone();
                    break;
                case "item/started" when IsToolItem(parameters):
                    ToolAsked("item/started");
                    break;
                case "turn/completed":
                    if (parameters.TryGetProperty("turn", out var turn) && Str(turn, "status") is "failed" or "interrupted")
                    {
                        _failure = turn.TryGetProperty("error", out var error) ? CodexTurnFailure.Read(error) : null;
                        Ended(_failure?.Message ?? "The turn did not complete");
                    }
                    _completion.TrySetResult();
                    break;
            }
        }

        public void ToolAsked(string method) => Ended($"The fork asked for a tool ({method})");

        public void Ended(string reason)
        {
            lock (_gate) if (!_completion.Task.IsCompleted) _error ??= reason;
            _completion.TrySetResult();
        }

        public PromptCacheRefresh Result(string? model)
        {
            lock (_gate)
            {
                var counts = _usage is { } usage ? ReadCacheCounts(usage) : null;
                var outcome = _failure?.Kind == SessionTurnFailure.UsageLimit || SessionTurnErrors.IsUsageLimit(_error)
                    ? PromptCacheRefreshOutcome.UsageLimited
                    : _error is not null || counts is null ? PromptCacheRefreshOutcome.Failed : PromptCacheRefreshOutcome.Completed;
                return new(outcome, model, counts?.InputTokens, counts?.CachedInputTokens,
                    counts is null ? null : counts.InputTokens - counts.CachedInputTokens,
                    _usage is { } output ? Long(output, "outputTokens") : null,
                    Error: _error ?? (counts is null ? "Codex reported no usage" : null));
            }
        }
    }
}
