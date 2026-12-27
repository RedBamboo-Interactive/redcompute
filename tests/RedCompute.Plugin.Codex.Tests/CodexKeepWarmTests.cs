using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;
using Harness = RedCompute.Plugin.Codex.Tests.CodexProviderRetryTests.Harness;
using Reading = RedCompute.Plugin.Codex.CodexInteractiveService.CodexKeepWarmReading;

namespace RedCompute.Plugin.Codex.Tests;

/// <summary>What is known of a Codex cache's life, and the fork that keeps it.</summary>
public sealed class CodexKeepWarmTests
{
    // --- the one lifetime ---

    [Theory]
    [InlineData("gpt-5.6", 1800)]
    [InlineData("gpt-5.6-codex", 1800)]
    [InlineData("gpt-5.10", 1800)]
    [InlineData("gpt-6-luna", 1800)]
    [InlineData("gpt-6.2-sol", 1800)]
    [InlineData("gpt-10", 1800)]
    [InlineData("gpt-5.5", null)]
    [InlineData("gpt-5", null)]
    [InlineData("gpt-5-codex", null)]
    [InlineData("gpt-4.1", null)]
    [InlineData("o3", null)]
    [InlineData("my-gpt-6", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Thirty_minutes_are_documented_for_gpt_5_6_and_later_only(string? model, int? seconds)
        => Assert.Equal(seconds, CodexPromptCache.GuaranteedSecondsFor(model));

    [Fact]
    public void The_policy_is_derived_from_the_same_thirty_minutes()
    {
        var policy = CodexPromptCache.KeepWarmPolicy;
        Assert.Equal(TimeSpan.FromMinutes(25), TimeSpan.FromSeconds(CodexPromptCache.GuaranteedSeconds) - policy.RefreshBefore);
        Assert.Equal(TimeSpan.FromMinutes(50), policy.StopAfter);
        Assert.Equal(1.25, policy.WriteMultiplier);
    }

    // --- the last real request ---

    [Fact]
    public void A_request_publishes_when_it_started_and_the_documented_minimum_and_no_ttl()
    {
        var harness = Session();
        var before = DateTimeOffset.UtcNow;
        harness.Start("turn-1");
        var started = DateTimeOffset.UtcNow;
        Thread.Sleep(30);
        harness.Notify("thread/tokenUsage/updated", Usage(total: 1_000, input: 1_000, cached: 900));

        var cache = harness.Info.PromptCache!;
        Assert.InRange(cache.LastRequestAt!.Value, before, started);
        Assert.Equal(1800, cache.GuaranteedSeconds);
        Assert.Null(cache.TtlSeconds);
        // Durable and read back as published.
        Assert.Equal(cache, harness.Store.FindSession("session-1")?.PromptCache ?? cache);
        Assert.Equal(cache, harness.Read().PromptCache);
    }

    [Fact]
    public void The_next_request_starts_after_the_tool_it_waited_for()
    {
        var harness = Session();
        harness.Start("turn-1");
        harness.Notify("thread/tokenUsage/updated", Usage(total: 1_000, input: 1_000, cached: 900));
        Thread.Sleep(30);
        var toolEnds = DateTimeOffset.UtcNow;
        harness.Notify("item/completed", new
        {
            threadId = "thread-1", turnId = "turn-1", item = new { type = "commandExecution", id = "call-1", command = "ls", status = "completed" },
        });
        harness.Notify("thread/tokenUsage/updated", Usage(total: 2_100, input: 1_100, cached: 1_000));
        Assert.True(harness.Info.PromptCache!.LastRequestAt >= toolEnds);
    }

    [Fact]
    public void Usage_repeated_without_a_request_moves_nothing()
    {
        var harness = Session();
        var at = DateTimeOffset.Parse("2026-12-27T10:00:00Z");
        harness.Info.PromptCache = new(new(1_000, 900), LatestRequest: new(1_000, 900), LastRequestAt: at, GuaranteedSeconds: 1800);
        // Opening a thread repeats the usage it already had.
        harness.Notify("thread/tokenUsage/updated", Usage(total: 1_000, input: 1_000, cached: 900));
        harness.Start("turn-1");
        harness.Notify("thread/tokenUsage/updated", Usage(total: 1_000, input: 1_000, cached: 900));
        Assert.Equal(at, harness.Info.PromptCache!.LastRequestAt);
        Assert.Equal(1800, harness.Info.PromptCache.GuaranteedSeconds);
    }

    [Fact]
    public void A_model_without_a_documented_minimum_publishes_none()
    {
        var harness = Session("gpt-5.1");
        harness.Start("turn-1");
        harness.Notify("thread/tokenUsage/updated", Usage(total: 1_000, input: 1_000, cached: 900));
        Assert.NotNull(harness.Info.PromptCache!.LastRequestAt);
        Assert.Null(harness.Info.PromptCache.GuaranteedSeconds);
    }

    // --- the fork ---

    [Fact]
    public void The_fork_is_the_sessions_resume_that_is_never_saved_and_asks_before_a_gateway_tool()
    {
        var info = Session().Info;
        var config = new Dictionary<string, object>
        {
            ["mcp_servers"] = new Dictionary<string, object>
            {
                [LeafMcpGateway.ServerName] = new Dictionary<string, object> { ["url"] = "http://leaf", ["default_tools_approval_mode"] = "approve" },
                ["other"] = new Dictionary<string, object> { ["command"] = "x" },
            },
        };
        var resume = JsonSerializer.SerializeToNode(CodexInteractiveService.BuildThreadResumeParams(info, config))!.AsObject();
        var fork = CodexInteractiveService.BuildKeepWarmForkParams(info, config);

        Assert.True((bool)fork["ephemeral"]!);
        Assert.True((bool)fork["excludeTurns"]!);
        Assert.Equal("prompt", (string?)fork["config"]!["mcp_servers"]![LeafMcpGateway.ServerName]!["default_tools_approval_mode"]);
        // Nothing else differs, so the two cannot drift apart.
        fork.Remove("ephemeral");
        fork.Remove("excludeTurns");
        fork["config"]!["mcp_servers"]![LeafMcpGateway.ServerName]!["default_tools_approval_mode"] = "approve";
        Assert.Equal(resume.ToJsonString(), fork.ToJsonString());
    }

    [Fact]
    public async Task The_forks_turn_can_write_nothing_and_reach_nothing_even_with_full_access()
    {
        var info = Session().Info;
        info.AccessLevel = SessionAccessLevels.Full;
        await using var service = new CodexInteractiveService(new CodexConfig(), new CodexProviderRetryTests.CodexTestStore(),
            null!, null!, null!, null!, null!, () => null, (_, _) => { });
        var turn = service.BuildKeepWarmTurnParams(info);
        Assert.Equal("""{"type":"readOnly","networkAccess":false}""", turn["sandboxPolicy"]!.ToJsonString());
        Assert.Equal("thread-1", (string?)turn["threadId"]);
        Assert.Contains(PromptCacheKeepWarmSettings.Prompt, turn["input"]!.ToJsonString());
    }

    // --- what the fork's app-server says ---

    [Fact]
    public void Only_the_forks_own_turn_counts()
    {
        var reading = new Reading();
        Tell(reading, "thread/tokenUsage/updated", Usage(5, 5, 5, "fork", "old"));
        reading.ThreadId = "fork";
        // The usage the thread already had, then another thread's.
        Tell(reading, "thread/tokenUsage/updated", Usage(900, 900, 0, "fork", "old"));
        Tell(reading, "turn/started", new { threadId = "fork", turn = new { id = "t" } });
        Tell(reading, "thread/tokenUsage/updated", Usage(7, 7, 7, "child", "t"));
        Tell(reading, "thread/tokenUsage/updated", Usage(100_000, 100_000, 99_000, "fork", "t"));
        Assert.False(reading.Completion.IsCompleted);
        Tell(reading, "turn/completed", new { threadId = "fork", turn = new { id = "t", status = "completed" } });

        Assert.True(reading.Completion.IsCompleted);
        var result = reading.Result("gpt-6.2-sol");
        Assert.Equal(PromptCacheRefreshOutcome.Completed, result.Outcome);
        Assert.Equal((100_000L, 99_000L, 1_000L, 5L), (result.InputTokens, result.CachedTokens, result.WrittenTokens, result.OutputTokens));
        Assert.Null(result.CostUsd);
    }

    [Fact]
    public void A_turn_that_reported_no_usage_of_its_own_failed()
    {
        var reading = new Reading { ThreadId = "fork" };
        Tell(reading, "thread/tokenUsage/updated", Usage(900, 900, 900, "fork", "old"));
        Tell(reading, "turn/started", new { threadId = "fork", turn = new { id = "t" } });
        Tell(reading, "turn/completed", new { threadId = "fork", turn = new { id = "t", status = "completed" } });
        Assert.Equal(PromptCacheRefreshOutcome.Failed, reading.Result(null).Outcome);
    }

    [Theory]
    [InlineData("commandExecution", true)]
    [InlineData("mcpToolCall", true)]
    [InlineData("fileChange", true)]
    [InlineData("webSearch", true)]
    [InlineData("collabAgentToolCall", true)]
    [InlineData("somethingNew", true)]
    [InlineData("reasoning", false)]
    [InlineData("agentMessage", false)]
    [InlineData("userMessage", false)]
    public void The_fork_ends_at_the_first_tool(string item, bool ends)
    {
        var reading = new Reading { ThreadId = "fork" };
        Tell(reading, "item/started", new { threadId = "fork", turnId = "t", item = new { type = item, id = "i" } });
        Assert.Equal(ends, reading.Completion.IsCompleted);
        if (ends) Assert.Equal(PromptCacheRefreshOutcome.Failed, reading.Result(null).Outcome);
    }

    [Fact]
    public void A_usage_limit_is_told_from_any_other_failure()
    {
        Assert.Equal(PromptCacheRefreshOutcome.UsageLimited, Fail(new { message = "You've hit your usage limit.", codexErrorInfo = "usageLimitExceeded" }));
        Assert.Equal(PromptCacheRefreshOutcome.Failed, Fail(new { message = "stream disconnected", codexErrorInfo = "other" }));

        static PromptCacheRefreshOutcome Fail(object error)
        {
            var reading = new Reading { ThreadId = "fork" };
            Tell(reading, "turn/completed", new { threadId = "fork", turn = new { id = "t", status = "failed", error } });
            return reading.Result(null).Outcome;
        }
    }

    [Fact]
    public void The_shared_start_is_what_the_threads_first_request_read_from_cache()
    {
        Assert.Null(CodexInteractiveService.ReadStartupTokens("""{"type":"event_msg","payload":{"type":"agent_message"}}"""));
        Assert.Null(CodexInteractiveService.ReadStartupTokens("""{"type":"event_msg","payload":{"type":"token_count","info":null}}"""));
        Assert.Null(CodexInteractiveService.ReadStartupTokens("\"token_count\" {"));
        Assert.Equal(11_520, CodexInteractiveService.ReadStartupTokens(
            """{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":15400,"cached_input_tokens":11520}}}}"""));
    }

    private static Harness Session(string model = "gpt-6.2-sol")
    {
        var harness = new Harness();
        harness.Info.ThreadId = "thread-1";
        harness.Info.Model = model;
        return harness;
    }

    private static object Usage(long total, long input, long cached, string threadId = "thread-1", string turnId = "turn-1") => new
    {
        threadId, turnId,
        tokenUsage = new
        {
            total = new { inputTokens = total, cachedInputTokens = cached, outputTokens = 5, totalTokens = total + 5 },
            last = new { inputTokens = input, cachedInputTokens = cached, outputTokens = 5, totalTokens = input + 5 },
        },
    };

    private static void Tell(Reading reading, string method, object parameters)
        => reading.Read(method, JsonSerializer.SerializeToElement(parameters));
}
