using System.Reflection;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Codex;
using Xunit;

namespace RedCompute.Plugin.Codex.Tests;

// 2026-12-12: OpenAI throttled gpt-6.2-sol and Codex retried every 429 / "Selected model is at capacity"
// itself, up to five times with waits of minutes, reporting each one as an app-server `error` with
// willRetry: true. RedCompute dropped them and the UI showed a bare "Responding..." for up to 45 minutes.
// A retry is now live session state: on the session read and session.updated, never a transcript row,
// never a turn outcome, cleared by the next model output, the end of the turn, interrupt or stop.
public sealed class CodexProviderRetryTests
{
    // app-server v2 ErrorNotification as codex-cli 0.177 sends it during a retry: the message is the
    // counter ("Reconnecting... N/M"), the cause is in additionalDetails.
    private static object RetryNotification(string turnId, int attempt, int max, object? info, string? details) => new
    {
        error = new { message = $"Reconnecting... {attempt}/{max}", codexErrorInfo = info, additionalDetails = details },
        willRetry = true,
        threadId = "thread-1",
        turnId,
    };

    [Fact]
    public void WillRetry_error_shows_on_the_session_read_and_update_then_clears_on_the_next_delta()
    {
        var harness = new Harness();
        harness.Start("turn-1");
        var updatesBefore = harness.Updates.Count;

        harness.Notify("error", RetryNotification("turn-1", 2, 5,
            new { responseStreamDisconnected = new { httpStatusCode = 429 } },
            "exceeded retry limit, last status: 429 Too Many Requests"));

        var retry = Assert.IsType<SessionProviderRetry>(harness.Info.ProviderRetry);
        Assert.Equal(SessionProviderRetryReasons.RateLimited, retry.Reason);
        Assert.Equal(2, retry.Attempt);
        Assert.Equal(5, retry.MaxAttempts);
        Assert.Equal(429, retry.HttpStatus);
        Assert.Equal("OpenAI", retry.Service);
        Assert.Equal("gpt-test", retry.Model);
        Assert.Equal("exceeded retry limit, last status: 429 Too Many Requests", retry.Message);
        // Codex does not announce its backoff delay: no countdown, clients show the time waited.
        Assert.Null(retry.RetryAt);
        Assert.Null(retry.DelaySeconds);
        Assert.Equal(updatesBefore + 1, harness.Updates.Count);
        // Not a transcript row, not a status that would end the turn on a client, not an outcome.
        Assert.Empty(harness.Events);
        Assert.Empty(harness.Store.Messages);
        Assert.Null(harness.Info.LastTurnOutcome);

        // The session read and the session.updated payload are the same projection.
        var read = harness.Read();
        Assert.Same(retry, read.ProviderRetry);
        Assert.Equal(SessionStatus.Active, read.Status);
        var wire = JsonSerializer.SerializeToElement(read, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .GetProperty("providerRetry");
        Assert.Equal("rate_limited", wire.GetProperty("reason").GetString());
        Assert.Equal(5, wire.GetProperty("maxAttempts").GetInt32());

        harness.Notify("item/agentMessage/delta", new { turnId = "turn-1", itemId = "item-1", delta = "Back." });
        Assert.Null(harness.Info.ProviderRetry);
        Assert.Null(harness.Read().ProviderRetry);
        Assert.Equal(updatesBefore + 2, harness.Updates.Count);
        Assert.Equal("text", Assert.Single(harness.Events).Type);
    }

    [Fact]
    public void Capacity_refusal_is_at_capacity_with_the_provider_reason()
    {
        var harness = new Harness();
        harness.Start("turn-1");
        harness.Notify("error", RetryNotification("turn-1", 3, 5, "serverOverloaded",
            "Selected model is at capacity. Please try a different model."));

        var retry = harness.Info.ProviderRetry!;
        Assert.Equal(SessionProviderRetryReasons.AtCapacity, retry.Reason);
        Assert.Equal(3, retry.Attempt);
        Assert.Null(retry.HttpStatus);
        Assert.Equal("Selected model is at capacity. Please try a different model.", retry.Message);
    }

    [Fact]
    public void Waiting_for_network_is_transport_without_a_counter()
    {
        var harness = new Harness();
        harness.Start("turn-1");
        harness.Notify("error", new
        {
            error = new { message = "Reconnecting... waiting for network", codexErrorInfo = new { httpConnectionFailed = new { httpStatusCode = (int?)null } } },
            willRetry = true, threadId = "thread-1", turnId = "turn-1",
        });
        var retry = harness.Info.ProviderRetry!;
        Assert.Equal(SessionProviderRetryReasons.Transport, retry.Reason);
        Assert.Null(retry.Attempt);
        Assert.Null(retry.Message);
    }

    [Fact]
    public void Exhausted_retries_end_through_the_existing_terminal_failure_and_clear()
    {
        var harness = new Harness();
        harness.Start("turn-1");
        harness.Notify("error", RetryNotification("turn-1", 5, 5, "serverOverloaded",
            "Selected model is at capacity. Please try a different model."));
        harness.Notify("turn/completed", new
        {
            turn = new { id = "turn-1", status = "failed", error = new
            {
                message = "Selected model is at capacity. Please try a different model.",
                codexErrorInfo = "serverOverloaded",
            } },
        });

        Assert.Null(harness.Info.ProviderRetry);
        Assert.Null(harness.Read().ProviderRetry);
        Assert.Equal(SessionTurnOutcomes.Failed, harness.Info.LastTurnOutcome);
        Assert.Equal("error", Assert.Single(harness.Events).Type);
        Assert.Null(harness.Updates[^1].ProviderRetry);
    }

    [Fact]
    public void Terminal_error_notification_is_not_a_retry()
    {
        var harness = new Harness();
        harness.Start("turn-1");
        harness.Notify("error", new
        {
            error = new { message = "Selected model is at capacity. Please try a different model.", codexErrorInfo = "serverOverloaded" },
            willRetry = false, threadId = "thread-1", turnId = "turn-1",
        });
        Assert.Null(harness.Info.ProviderRetry);
        Assert.Empty(harness.Events);
    }

    [Fact]
    public void Retry_for_another_turn_or_an_interrupted_turn_is_ignored()
    {
        var harness = new Harness();
        harness.Start("turn-2");
        harness.Notify("error", RetryNotification("turn-1", 1, 5, "serverOverloaded", "at capacity"));
        Assert.Null(harness.Info.ProviderRetry);

        harness.Notify("error", RetryNotification("turn-2", 1, 5, "serverOverloaded", "at capacity"));
        Assert.NotNull(harness.Info.ProviderRetry);
        harness.Interrupt();
        Assert.Null(harness.Info.ProviderRetry);
        harness.Notify("error", RetryNotification("turn-2", 2, 5, "serverOverloaded", "at capacity"));
        Assert.Null(harness.Info.ProviderRetry);
    }

    [Fact]
    public void A_session_that_is_not_active_never_reports_a_retry()
    {
        var harness = new Harness();
        harness.Start("turn-1");
        harness.Notify("error", RetryNotification("turn-1", 1, 5, "serverOverloaded", "at capacity"));
        harness.Info.Status = "Stopped";
        Assert.Null(harness.Read().ProviderRetry);
    }

    internal sealed class Harness
    {
        private readonly CodexInteractiveService _service;
        private readonly object _session;
        private readonly Type _sessionType;
        public CodexTestStore Store { get; } = new();
        public List<CodexStreamEvent> Events { get; } = [];
        public List<UnifiedSessionInfo> Updates { get; } = [];

        public Harness()
        {
            _service = new CodexInteractiveService(new CodexConfig(), Store, null!, null!, null!, null!, null!, () => null, (_, _) => { });
            _service.StreamEvent += (_, e) => { lock (Events) Events.Add(e); };
            _service.SessionUpdated += info => { lock (Updates) Updates.Add(ToUnified(info)); };
            _sessionType = typeof(CodexInteractiveService).GetNestedType("ManagedSession", BindingFlags.NonPublic)!;
            _session = Activator.CreateInstance(_sessionType, nonPublic: true)!;
            _sessionType.GetProperty("Info")!.SetValue(_session, new CodexSessionInfo
            {
                Id = "session-1", ProjectName = "Test", ProjectPath = ".", Model = "gpt-test",
            });
            var sessions = typeof(CodexInteractiveService).GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_service)!;
            sessions.GetType().GetMethod("TryAdd")!.Invoke(sessions, ["session-1", _session]);
        }

        public CodexSessionInfo Info => (CodexSessionInfo)_sessionType.GetProperty("Info")!.GetValue(_session)!;

        public void Notify(string method, object payload)
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload));
            typeof(CodexInteractiveService).GetMethod("OnNotification", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(_service, ["session-1", method, json.RootElement]);
        }

        public string? SteeringTurn => _service.GetExactSteeringTurn("session-1");

        public void Start(string id)
        {
            // Sending the message that starts a turn records the model it runs on.
            _sessionType.GetProperty("TurnModel")!.SetValue(_session, Info.Model);
            Notify("turn/started", new { turn = new { id } });
        }

        public bool SetInference(string? model, string? effort) => _service.TrySetInferenceSettings("session-1", model, effort);

        public bool RecordMissingTier(string tier) => _service.TryRecordMissingQualityTier("session-1", tier);

        /// <summary>Leaves only the stored row, as for a parked session.</summary>
        public void Park()
        {
            var sessions = (System.Collections.IDictionary)typeof(CodexInteractiveService)
                .GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_service)!;
            sessions.Clear();
        }

        // The interrupt route's own bookkeeping, without sending turn/interrupt to an app-server.
        public void Interrupt()
        {
            _sessionType.GetProperty("InterruptRequested")!.SetValue(_session, true);
            typeof(CodexInteractiveService).GetMethod("ClearRetry", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(_service, [_session]);
        }

        /// <summary>What GET /ai-session/sessions/{id} and session.updated carry for this session.</summary>
        public UnifiedSessionInfo Read() => ToUnified(Info);

        private static UnifiedSessionInfo ToUnified(CodexSessionInfo info)
            => (UnifiedSessionInfo)typeof(CodexProvider).GetMethod("ToUnified", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [info])!;
    }

    internal sealed class CodexTestStore : ICodexSessionStore
    {
        public List<CodexMessageRecord> Messages { get; } = [];
        private CodexSessionRecord? _record;
        public void SetUserTurnId(string sessionId, string messageUid, string turnId) { }
        public List<CodexSessionRecord> GetActiveSessions() => [];
        public List<CodexSessionRecord> GetSessionsWithStopReason(string status, string stopReason) => [];
        public void SaveSession(CodexSessionRecord record) => _record = record;
        public CodexSessionRecord? FindSession(string sessionId) => _record?.Id == sessionId ? _record : null;
        public CodexSessionRecord? FindSessionByJobId(Guid jobId) => null;
        public List<CodexSessionRecord> GetSessionsWithoutJobs() => [];
        public List<CodexSessionRecord> GetRecentSessions(HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false) => [];
        public void DismissSession(string sessionId) { }
        public void AddMessage(CodexMessageRecord message) { lock (Messages) Messages.Add(message); }
        public void AddMessages(List<CodexMessageRecord> messages) { lock (Messages) Messages.AddRange(messages); }
        public List<CodexMessageRecord> GetMessages(string sessionId, int limit = 50_000) => Messages;
        public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds) => [];
    }
}
