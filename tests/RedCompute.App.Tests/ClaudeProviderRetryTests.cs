using System.Diagnostics;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

// The Claude CLI answers a 429, 529 or network failure by waiting and retrying on its own, and says so
// on a `system/api_retry` line (attempt, max_retries, retry_delay_ms, error_status, error). RedCompute
// used to log "ignoring system subtype 'api_retry'" and show nothing. The retry is now live session
// state on the session read and on session.updated, never a transcript row or a status event, and it
// clears as soon as the model streams again, the turn ends, or it is interrupted.
public sealed class ClaudeProviderRetryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "redcompute-claude-retry", Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = [];

    public ClaudeProviderRetryTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Api_retry_shows_on_the_session_read_and_update_then_clears_on_the_next_delta()
    {
        var (service, provider, store, live, updates, id) = await StartTurn();
        var before = DateTimeOffset.UtcNow;

        Feed(service, id, ApiRetry(attempt: 2, maxRetries: 10, delayMs: 5000, status: 429, error: "rate_limit"));

        var read = provider.GetSessionInfo(id)!;
        var retry = Assert.IsType<SessionProviderRetry>(read.ProviderRetry);
        Assert.Equal(SessionProviderRetryReasons.RateLimited, retry.Reason);
        Assert.Equal(2, retry.Attempt);
        Assert.Equal(10, retry.MaxAttempts);
        Assert.Equal(429, retry.HttpStatus);
        Assert.Equal(5, retry.DelaySeconds);
        Assert.Equal("Anthropic", retry.Service);
        Assert.Equal("opus", retry.Model);
        Assert.InRange(retry.RetryAt!.Value, before.AddSeconds(5), DateTimeOffset.UtcNow.AddSeconds(5));
        Assert.Equal(RedCompute.Core.Sessions.SessionStatus.Active, read.Status);
        // The event stream carries it as session.updated; nothing becomes a transcript row or a turn end.
        Assert.NotNull(updates[^1].ProviderRetry);
        Assert.Empty(live);
        Assert.DoesNotContain(store.Messages, m => m.EventType is "status" or "error");
        Assert.Null(read.LastTurnOutcome);

        // Serialized exactly as clients read it.
        var json = JsonSerializer.SerializeToElement(read, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var wire = json.GetProperty("providerRetry");
        Assert.Equal("rate_limited", wire.GetProperty("reason").GetString());
        Assert.Equal(2, wire.GetProperty("attempt").GetInt32());
        Assert.False(wire.TryGetProperty("providerTurnId", out _));

        var count = updates.Count;
        Feed(service, id, TextDelta("Back."));
        Assert.Null(provider.GetSessionInfo(id)!.ProviderRetry);
        Assert.Null(updates[^1].ProviderRetry);
        Assert.True(updates.Count > count);
        Assert.Equal("text", Assert.Single(live).Type);
    }

    [Fact]
    public async Task Overloaded_retry_is_at_capacity_and_the_result_clears_it_with_the_settled_turn()
    {
        var (service, provider, _, _, updates, id) = await StartTurn();
        Feed(service, id, ApiRetry(attempt: 1, maxRetries: 10, delayMs: 1200, status: 529, error: "overloaded"));
        Assert.Equal(SessionProviderRetryReasons.AtCapacity, provider.GetSessionInfo(id)!.ProviderRetry!.Reason);

        Feed(service, id, Result());
        var settled = provider.GetSessionInfo(id)!;
        Assert.Null(settled.ProviderRetry);
        Assert.Equal(RedCompute.Core.Sessions.SessionStatus.Idle, settled.Status);
        Assert.Null(updates[^1].ProviderRetry);
    }

    [Fact]
    public async Task Exhausted_retries_end_through_the_ordinary_failed_result()
    {
        var (service, provider, _, live, _, id) = await StartTurn();
        Feed(service, id,
            ApiRetry(attempt: 10, maxRetries: 10, delayMs: 30000, status: 529, error: "overloaded"),
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"API Error: 529 Overloaded","total_cost_usd":0.0}""");

        var settled = provider.GetSessionInfo(id)!;
        Assert.Null(settled.ProviderRetry);
        Assert.Equal(SessionTurnOutcomes.Failed, settled.LastTurnOutcome);
        Assert.Contains(live, e => e.Type == "error");
    }

    [Fact]
    public async Task Interrupt_clears_a_pending_retry()
    {
        var (service, provider, _, _, updates, id) = await StartTurn();
        Feed(service, id, ApiRetry(attempt: 1, maxRetries: 10, delayMs: 60000, status: null, error: "server_error"));
        Assert.Equal(SessionProviderRetryReasons.Transport, provider.GetSessionInfo(id)!.ProviderRetry!.Reason);

        Assert.Equal(ClaudeSessionService.InterruptResult.Interrupted, service.InterruptSession(id));
        Assert.Null(provider.GetSessionInfo(id)!.ProviderRetry);
        Assert.Null(updates[^1].ProviderRetry);
    }

    [Fact]
    public async Task No_response_retry_is_transport_with_a_plain_reason()
    {
        var (service, provider, _, _, _, id) = await StartTurn();
        Feed(service, id, JsonSerializer.Serialize(new
        {
            type = "system", subtype = "api_retry", attempt = 1, max_retries = 1, retry_delay_ms = 0,
            error_status = (int?)null, error = "unknown", no_response = new { waited_ms = 30000, retry_wait_ms = 60000 },
            uuid = Guid.NewGuid().ToString(), session_id = "c1",
        }));
        var retry = provider.GetSessionInfo(id)!.ProviderRetry!;
        Assert.Equal(SessionProviderRetryReasons.Transport, retry.Reason);
        Assert.Equal("No response from the API", retry.Message);
    }

    [Fact]
    public async Task A_retry_never_survives_into_the_next_turn()
    {
        var (service, provider, _, _, _, id) = await StartTurn();
        Feed(service, id, ApiRetry(attempt: 1, maxRetries: 10, delayMs: 1000, status: 429, error: "rate_limit"));
        // Killing the process ends the turn without a result line.
        await service.ForceKill(id);
        Assert.Null(provider.GetSessionInfo(id)!.ProviderRetry);
    }

    // --- harness ---

    private async Task<(ClaudeSessionService Service, ISessionProvider Provider, ClaudeBackgroundWorkTests.RecordingStore Store,
        List<ClaudeStreamEvent> Live, List<UnifiedSessionInfo> Updates, string Id)> StartTurn()
    {
        var claudePath = Path.Combine(_root, "claude.exe");
        if (!File.Exists(claudePath)) File.WriteAllText(claudePath, "");
        var store = new ClaudeBackgroundWorkTests.RecordingStore();
        var service = new ClaudeSessionService(new ClaudeConfig { ClaudePath = claudePath },
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), store, new ClaudeBackgroundWorkTests.NullQualityModes(),
            () => null, (_, _) => { }, action => action());
        service.LaunchSessionProcess = HostSeams.From(_ =>
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = TestProcesses.StdinSink,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            _processes.Add(process);
            return process;
        });
        var provider = new ClaudeCodeProvider("ai-session", service, store,
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), (_, _) => { });
        var updates = new List<UnifiedSessionInfo>();
        ((IPluginEventSource)provider).PluginEvent += (type, data) =>
        {
            if (type == "session.updated" && data is UnifiedSessionInfo info) lock (updates) updates.Add(info);
        };
        var live = new List<ClaudeStreamEvent>();
        service.StreamEvent += (_, e) => { lock (live) live.Add(e); };
        var started = service.StartSession(_root, "opus", "owner", null, null, "high", null, null, null,
            JobProvenance.DirectRedCompute("POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "request-1", null));
        Assert.NotNull(started);
        Assert.True(await service.SendInput(started!.Id, [SessionInputPart.TextPart("work")], messageUid: "user-1"));
        Feed(service, started.Id, JsonSerializer.Serialize(new { type = "system", subtype = "init", session_id = "c1", model = "opus" }));
        return (service, provider, store, live, updates, started.Id);
    }

    private static void Feed(ClaudeSessionService service, string id, params string[] lines)
    {
        foreach (var line in lines)
            Assert.True(service.ProcessOutputLine(id, line));
    }

    // Shape of SDKAPIRetryMessage in @anthropic-ai/claude-agent-sdk.
    private static string ApiRetry(int attempt, int maxRetries, int delayMs, int? status, string error) =>
        JsonSerializer.Serialize(new
        {
            type = "system", subtype = "api_retry", attempt, max_retries = maxRetries, retry_delay_ms = delayMs,
            error_status = status, error, uuid = Guid.NewGuid().ToString(), session_id = "c1",
        });

    private static string TextDelta(string text) => JsonSerializer.Serialize(new
    {
        type = "stream_event", session_id = "c1",
        @event = new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } },
    });

    private static string Result() =>
        """{"type":"result","subtype":"success","is_error":false,"result":"Done.","total_cost_usd":0.01}""";

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
