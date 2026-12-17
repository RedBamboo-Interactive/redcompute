using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class ClaudePromptCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "redcompute-claude-prompt-cache", Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = [];

    public ClaudePromptCacheTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void AccumulatePromptCache_WeightsByInputAndCountsWritesOnlyInDenominator()
    {
        using var first = JsonDocument.Parse("""{"input_tokens":1,"cache_read_input_tokens":0,"cache_creation_input_tokens":99}""");
        using var second = JsonDocument.Parse("""{"input_tokens":10,"cache_read_input_tokens":190,"cache_creation_input_tokens":0}""");

        var miss = ClaudeSessionService.AccumulatePromptCache(null, first.RootElement);
        Assert.Equal(new PromptCacheCounts(100, 0), miss.Session);
        Assert.False(miss.Partial);
        var both = ClaudeSessionService.AccumulatePromptCache(miss, second.RootElement);
        Assert.Equal(new PromptCacheCounts(300, 190), both.Session);
        Assert.False(both.Partial);
    }

    [Fact]
    public void AccumulatePromptCache_DoesNotAssumeCoverageForMissingOrLegacyCounts()
    {
        using var missing = JsonDocument.Parse("""{"input_tokens":200,"cache_creation_input_tokens":100}""");
        using var valid = JsonDocument.Parse("""{"input_tokens":10,"cache_read_input_tokens":50,"cache_creation_input_tokens":0}""");

        var unavailable = ClaudeSessionService.AccumulatePromptCache(null, missing.RootElement);
        Assert.Null(unavailable.Session);
        Assert.True(unavailable.Partial);
        var resumed = ClaudeSessionService.AccumulatePromptCache(unavailable, valid.RootElement);
        Assert.Equal(new PromptCacheCounts(60, 50), resumed.Session);
        Assert.True(resumed.Partial);
    }

    // --- cache freshness: lastRequestAt, ttlSeconds, invalidatedBy ---

    [Theory]
    [InlineData(0, 20_000, 0, 20_000, 3600)]   // wrote into the 1h bucket
    [InlineData(0, 20_000, 20_000, 0, 300)]    // wrote into the 5m bucket
    [InlineData(0, 20_000, 500, 19_500, 3600)] // both: a 5m write can only be a shorter tail after the 1h prefix
    [InlineData(19_000, 0, 0, 0, null)]        // only read: the TTL stands
    [InlineData(0, 0, 0, 0, null)]             // neither
    public void Ttl_comes_from_the_bucket_the_request_wrote(long read, long written, long fiveMinute, long oneHour, int? ttl)
    {
        using var usage = Usage(read, written, fiveMinute, oneHour);
        Assert.Equal(ttl, ClaudeSessionService.ReadCacheWriteTtl(usage.RootElement));
    }

    [Fact]
    public void A_write_without_its_bucket_breakdown_reports_no_ttl()
    {
        using var usage = JsonDocument.Parse("""{"input_tokens":3,"cache_read_input_tokens":0,"cache_creation_input_tokens":900}""");
        Assert.Null(ClaudeSessionService.ReadCacheWriteTtl(usage.RootElement));
    }

    [Fact]
    public void A_read_only_request_keeps_the_ttl_and_moves_last_request_at()
    {
        var t0 = DateTimeOffset.Parse("2026-12-17T10:00:00Z");
        using var write = Usage(read: 0, written: 20_000, fiveMinute: 0, oneHour: 20_000);
        var first = ClaudeSessionService.ObservePromptCacheRequest(null, write.RootElement, t0);
        Assert.Equal(t0, first.LastRequestAt);
        Assert.Equal(3600, first.TtlSeconds);
        Assert.Null(first.InvalidatedBy);

        using var readOnly = Usage(read: 20_000, written: 0, fiveMinute: 0, oneHour: 0);
        var second = ClaudeSessionService.ObservePromptCacheRequest(first, readOnly.RootElement, t0.AddMinutes(4));
        Assert.Equal(t0.AddMinutes(4), second.LastRequestAt);
        Assert.Equal(3600, second.TtlSeconds);

        using var fiveMinutes = Usage(read: 20_000, written: 300, fiveMinute: 300, oneHour: 0);
        var third = ClaudeSessionService.ObservePromptCacheRequest(second, fiveMinutes.RootElement, t0.AddMinutes(5));
        Assert.Equal(300, third.TtlSeconds);

        // A request that neither read nor wrote the cache says nothing of when it was last touched.
        using var untouched = Usage(read: 0, written: 0, fiveMinute: 0, oneHour: 0);
        var fourth = ClaudeSessionService.ObservePromptCacheRequest(third with { InvalidatedBy = PromptCacheInvalidations.Compacted },
            untouched.RootElement, t0.AddMinutes(9));
        Assert.Equal(t0.AddMinutes(5), fourth.LastRequestAt);
        Assert.Equal(300, fourth.TtlSeconds);
        Assert.Null(fourth.InvalidatedBy);
    }

    [Fact]
    public void Turn_usage_keeps_the_freshness_fields()
    {
        var cache = new PromptCacheUsage(null, LastRequestAt: DateTimeOffset.Parse("2026-12-17T10:00:00Z"), TtlSeconds: 3600,
            InvalidatedBy: PromptCacheInvalidations.ModelChanged);
        using var usage = JsonDocument.Parse("""{"input_tokens":10,"cache_read_input_tokens":190,"cache_creation_input_tokens":0}""");

        var accumulated = ClaudeSessionService.AccumulatePromptCache(cache, usage.RootElement);

        Assert.Equal(new PromptCacheCounts(200, 190), accumulated.Session);
        Assert.Equal(cache.LastRequestAt, accumulated.LastRequestAt);
        Assert.Equal(3600, accumulated.TtlSeconds);
        Assert.Equal(PromptCacheInvalidations.ModelChanged, accumulated.InvalidatedBy);
    }

    [Fact]
    public async Task Last_request_at_is_the_main_requests_message_start_not_a_subagents_nor_the_turns_end()
    {
        var (service, id) = await StartTurn();
        var before = DateTimeOffset.UtcNow;
        Feed(service, id, MessageStart(read: 0, written: 8_000, fiveMinute: 0, oneHour: 8_000));
        var after = DateTimeOffset.UtcNow;
        var main = service.GetSessionInfo(id)!.PromptCache!;
        Assert.InRange(main.LastRequestAt!.Value, before, after);
        Assert.Equal(TimeSpan.Zero, main.LastRequestAt.Value.Offset);
        Assert.Equal(3600, main.TtlSeconds);

        // A subagent (or background task) request has its own prefix: nothing of this session's cache moves.
        await Task.Delay(20);
        Feed(service, id, MessageStart(read: 0, written: 900, fiveMinute: 900, oneHour: 0, parentToolUseId: "toolu_agent"));
        Assert.Equal(main.LastRequestAt, service.GetSessionInfo(id)!.PromptCache!.LastRequestAt);
        Assert.Equal(3600, service.GetSessionInfo(id)!.PromptCache!.TtlSeconds);

        // The turn ending later does not move it either; the result's usage keeps it.
        await Task.Delay(20);
        Feed(service, id, """{"type":"result","subtype":"success","is_error":false,"result":"Done.","total_cost_usd":0.01,"usage":{"input_tokens":3,"cache_read_input_tokens":0,"cache_creation_input_tokens":8000,"output_tokens":5}}""");
        var settled = service.GetSessionInfo(id)!.PromptCache!;
        Assert.Equal(main.LastRequestAt, settled.LastRequestAt);
        Assert.Equal(3600, settled.TtlSeconds);
        Assert.NotNull(settled.Session);
    }

    [Fact]
    public async Task A_subagent_request_between_main_requests_leaves_context_latest_request_and_last_request_at_alone()
    {
        const string Result = """{"type":"result","subtype":"success","is_error":false,"result":"Done.","total_cost_usd":0.01,"usage":{"input_tokens":3,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"output_tokens":5}}""";
        var (service, id) = await StartTurn();

        // Turn 1: main request A, then an Agent/Task subagent's request with its own, larger context.
        Feed(service, id, MessageStart(read: 150_000, written: 34_000, fiveMinute: 0, oneHour: 34_000));
        var a = service.GetSessionInfo(id)!;
        Assert.Equal(184_003, a.ContextTokens);
        var aAt = a.PromptCache!.LastRequestAt;
        await Task.Delay(20);
        Feed(service, id, MessageStart(read: 0, written: 900_000, fiveMinute: 900_000, oneHour: 0, parentToolUseId: "toolu_agent"));
        Assert.Equal(184_003, service.GetSessionInfo(id)!.ContextTokens);
        Assert.Equal(aAt, service.GetSessionInfo(id)!.PromptCache!.LastRequestAt);
        Assert.Equal(3600, service.GetSessionInfo(id)!.PromptCache!.TtlSeconds);
        Feed(service, id, Result);
        Assert.Equal(new PromptCacheCounts(184_003, 150_000), service.GetSessionInfo(id)!.PromptCache!.LatestRequest);

        // Turn 2: main request B, a subagent request, then the result: still B's.
        Assert.True(await service.SendInput(id, [SessionInputPart.TextPart("next")], messageUid: "user-2"));
        Feed(service, id, UserEcho("next"));
        await Task.Delay(20);
        Feed(service, id, MessageStart(read: 184_000, written: 2_000, fiveMinute: 0, oneHour: 2_000));
        var bAt = service.GetSessionInfo(id)!.PromptCache!.LastRequestAt;
        Assert.True(bAt > aAt);
        await Task.Delay(20);
        Feed(service, id, MessageStart(read: 40_000, written: 1_000, fiveMinute: 1_000, oneHour: 0, parentToolUseId: "toolu_agent_2"),
            Result);
        var settled = service.GetSessionInfo(id)!;
        Assert.Equal(186_003, settled.ContextTokens);
        Assert.Equal(new PromptCacheCounts(186_003, 184_000), settled.PromptCache!.LatestRequest);
        Assert.Equal(bAt, settled.PromptCache.LastRequestAt);
        Assert.Equal(3600, settled.PromptCache.TtlSeconds);
    }

    [Fact]
    public async Task A_model_change_between_turns_invalidates_the_cache_until_the_next_request()
    {
        var (service, id) = await StartTurn();
        Feed(service, id, MessageStart(read: 0, written: 8_000, fiveMinute: 8_000, oneHour: 0),
            """{"type":"result","subtype":"success","is_error":false,"result":"Done.","total_cost_usd":0.01}""");
        SetCatalogue(service);

        // An alias and the id it resolves to are one model, one cache.
        Assert.True(await ApplyLive(service, id, "claude-a", "high"));
        Assert.Null(service.GetSessionInfo(id)!.PromptCache!.InvalidatedBy);

        Assert.True(await ApplyLive(service, id, "haiku", "high"));
        Assert.Equal(PromptCacheInvalidations.ModelChanged, service.GetSessionInfo(id)!.PromptCache!.InvalidatedBy);
        Assert.Equal(PromptCacheInvalidations.ModelChanged, _store!.FindSession(id)!.PromptCache!.InvalidatedBy);

        Assert.True(await service.SendInput(id, [SessionInputPart.TextPart("next")], messageUid: "user-2"));
        Feed(service, id, UserEcho("next"), MessageStart(read: 0, written: 9_000, fiveMinute: 9_000, oneHour: 0));
        Assert.Null(service.GetSessionInfo(id)!.PromptCache!.InvalidatedBy);
    }

    [Fact]
    public async Task A_model_change_of_a_stopped_session_is_kept_for_its_next_launch()
    {
        var (service, store) = Service();
        var cache = new PromptCacheUsage(new(1000, 900), LastRequestAt: DateTimeOffset.UtcNow.AddMinutes(-1), TtlSeconds: 3600);
        store.SaveSession(new ClaudeSessionRecord
        {
            Id = "stopped", ProjectName = "p", ProjectPath = _root, Status = "Stopped", Model = "opus",
            ClaudeSessionId = "c-stopped", MessageCount = 4, PromptCache = cache,
        });

        Assert.True(await service.TrySetInferenceSettingsAsync("stopped", "opus", "low", default));
        Assert.Null(store.FindSession("stopped")!.PromptCache!.InvalidatedBy);

        // The unnamed default may be the same model: not counted without a catalogue to say.
        Assert.True(await service.TrySetInferenceSettingsAsync("stopped", null, "low", default));
        Assert.Null(store.FindSession("stopped")!.PromptCache!.InvalidatedBy);

        Assert.True(await service.TrySetInferenceSettingsAsync("stopped", "opus", "low", default));
        Assert.True(await service.TrySetInferenceSettingsAsync("stopped", "sonnet", "low", default));
        var changed = store.FindSession("stopped")!.PromptCache!;
        Assert.Equal(PromptCacheInvalidations.ModelChanged, changed.InvalidatedBy);
        Assert.Equal(cache.LastRequestAt, changed.LastRequestAt);
        Assert.Equal(3600, changed.TtlSeconds);
    }

    [Fact]
    public void A_relaunch_that_loses_a_native_mcp_tool_changes_the_tools()
    {
        var server = Guid.NewGuid();
        var other = Guid.NewGuid();
        ClaudeNativeMcp.Server Declared(Guid id, string revision, params string[] tools)
            => new(id, new("fixture", new string('a', 64), revision, tools));
        var scope = new ClaudeNativeMcp.Scope("session", Guid.NewGuid(), "owner", "discussion");
        var installed = new ClaudeNativeMcp.Generation(scope, ["fixture"],
            [Declared(server, "r1", "read_note", "write_note"), Declared(other, "r1")]);
        ClaudeNativeMcp.Plan Plan(params ClaudeNativeMcp.Server[] servers) => new(1, "session", scope.AgentId.ToString(), "owner", "discussion", servers);

        // Removed with its tools, or a tool no longer declared: the relaunch cannot offer it.
        Assert.True(ClaudeNativeMcp.LosesTools(installed, Plan(Declared(other, "r1"))));
        Assert.True(ClaudeNativeMcp.LosesTools(installed, Plan(Declared(server, "r2", "read_note"), Declared(other, "r1"))));
        // A new revision with the same tool names may or may not differ: not counted. A server without tools changes nothing.
        Assert.False(ClaudeNativeMcp.LosesTools(installed, Plan(Declared(server, "r2", "read_note", "write_note"))));
        Assert.False(ClaudeNativeMcp.LosesTools(installed, Plan(Declared(server, "r1", "read_note", "write_note", "extra"))));
    }

    // --- harness ---

    private ClaudeBackgroundWorkTests.RecordingStore? _store;

    private (ClaudeSessionService Service, ClaudeBackgroundWorkTests.RecordingStore Store) Service()
    {
        var claudePath = Path.Combine(_root, "claude.exe");
        if (!File.Exists(claudePath)) File.WriteAllText(claudePath, "");
        var store = _store = new ClaudeBackgroundWorkTests.RecordingStore();
        var service = new ClaudeSessionService(new ClaudeConfig { ClaudePath = claudePath },
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), store, new ClaudeBackgroundWorkTests.NullQualityModes(),
            () => null, (_, _) => { }, action => action());
        service.LaunchSessionProcess = HostSeams.From(_ =>
        {
            // Swallows stdin without echoing it: a control request must be answered by this test, not by
            // RedCompute refusing its own request read back from an echoing CLI.
            var start = TestProcesses.WriteStdinTo(Path.Combine(_root, $"stdin-{Guid.NewGuid():N}.txt"));
            start.CreateNoWindow = true;
            start.UseShellExecute = false;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            var process = Process.Start(start)!;
            _processes.Add(process);
            return process;
        });
        return (service, store);
    }

    private async Task<(ClaudeSessionService Service, string Id)> StartTurn()
    {
        var (service, _) = Service();
        var info = service.StartSession(_root, "opus", "owner", null, null, "high", null, null, null,
            JobProvenance.DirectRedCompute("POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "request-1", null));
        Assert.NotNull(info);
        Assert.True(await service.SendInput(info!.Id, [SessionInputPart.TextPart("work")], messageUid: "user-1"));
        Feed(service, info.Id, JsonSerializer.Serialize(new { type = "system", subtype = "init", session_id = "c1", model = "opus" }),
            UserEcho("work"));
        return (service, info.Id);
    }

    private static void SetCatalogue(ClaudeSessionService service)
    {
        using var document = JsonDocument.Parse("""
            {"models":[
                {"value":"opus","resolvedModel":"claude-a","displayName":"Opus","supportsAutoMode":true},
                {"value":"haiku","resolvedModel":"claude-b","displayName":"Haiku","supportsAutoMode":true}
            ]}
            """);
        typeof(ClaudeSessionService).GetField("_inferenceModels", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, ClaudeSessionService.ParseInferenceModels(document.RootElement));
    }

    /// <summary>A live change, with the CLI's acknowledgement of its apply_flag_settings request.</summary>
    private static async Task<bool> ApplyLive(ClaudeSessionService service, string id, string model, string effort)
    {
        var change = service.TrySetInferenceSettingsAsync(id, model, effort, default);
        var sessions = (System.Collections.IDictionary)typeof(ClaudeSessionService)
            .GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        var session = sessions[id]!;
        var pending = (System.Collections.IDictionary)session.GetType().GetProperty("PendingControlRequests")!.GetValue(session)!;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!change.IsCompleted && DateTime.UtcNow < deadline)
        {
            foreach (var key in pending.Keys.Cast<string>().ToList())
                Feed(service, id, JsonSerializer.Serialize(new
                {
                    type = "control_response",
                    response = new { subtype = "success", request_id = key, response = new { } },
                }));
            await Task.Delay(5);
        }
        return await change;
    }

    // The CLI echoing a written user message as it takes it into a turn.
    private static string UserEcho(string text) => JsonSerializer.Serialize(new
    {
        type = "user", isReplay = true, session_id = "c1", uuid = Guid.NewGuid().ToString(),
        message = new { role = "user", content = text },
    });

    private static void Feed(ClaudeSessionService service, string id, params string[] lines)
    {
        foreach (var line in lines)
            Assert.True(service.ProcessOutputLine(id, line));
    }

    private static JsonDocument Usage(long read, long written, long fiveMinute, long oneHour) => JsonDocument.Parse(
        JsonSerializer.Serialize(new
        {
            input_tokens = 3, cache_read_input_tokens = read, cache_creation_input_tokens = written,
            cache_creation = new { ephemeral_5m_input_tokens = fiveMinute, ephemeral_1h_input_tokens = oneHour },
        }));

    private static string MessageStart(long read, long written, long fiveMinute, long oneHour, string? parentToolUseId = null)
        => JsonSerializer.Serialize(new
        {
            type = "stream_event", session_id = "c1", parent_tool_use_id = parentToolUseId,
            @event = new
            {
                type = "message_start",
                message = new
                {
                    id = "msg_" + Guid.NewGuid().ToString("N"),
                    usage = new
                    {
                        input_tokens = 3, cache_read_input_tokens = read, cache_creation_input_tokens = written,
                        cache_creation = new { ephemeral_5m_input_tokens = fiveMinute, ephemeral_1h_input_tokens = oneHour },
                        output_tokens = 1,
                    },
                },
            },
        });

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
