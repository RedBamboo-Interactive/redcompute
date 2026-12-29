using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Codex;
using Xunit;
using Harness = RedCompute.Plugin.Codex.Tests.CodexProviderRetryTests.Harness;

namespace RedCompute.Plugin.Codex.Tests;

// Session health: a completed contextCompaction item is one successful compaction of the thread
// (UnifiedSessionInfo.CompactionCount), and the prompt cache is invalidated until the next request's
// usage arrives. Session metadata only: the ContextCompaction pair the mapper emits is unchanged.
public sealed class CodexCompactionTests
{
    private static object Item(string method, string id, string turnId = "turn-1", string threadId = "thread-1") => new
    {
        threadId, turnId, item = new { type = "contextCompaction", id },
    };

    [Fact]
    public void A_completed_compaction_counts_once_and_its_start_never()
    {
        var harness = new Harness();
        harness.Info.ThreadId = "thread-1";
        harness.Info.CompactionCount = 0;
        harness.Info.PromptCache = new PromptCacheUsage(new(1000, 900), LatestRequest: new(500, 450));
        harness.Info.ContextTokens = 240_000;
        harness.Start("turn-1");

        harness.Notify("item/started", Item("item/started", "c-1"));
        Assert.Equal(0, harness.Info.CompactionCount);
        Assert.Null(harness.Info.PromptCache!.InvalidatedBy);
        Assert.Equal(240_000, harness.Info.ContextTokens);

        harness.Notify("item/completed", Item("item/completed", "c-1"));
        Assert.Equal(1, harness.Info.CompactionCount);
        Assert.Equal(PromptCacheInvalidations.Compacted, harness.Info.PromptCache!.InvalidatedBy);
        // Persisted with the item, and on the session read.
        Assert.Equal(1, harness.Store.FindSession("session-1")!.CompactionCount);
        Assert.Equal(1, harness.Read().CompactionCount);
        Assert.Equal(PromptCacheInvalidations.Compacted, harness.Read().PromptCache!.InvalidatedBy);
        // The size before the compaction is not what the next request sends.
        Assert.Null(harness.Info.ContextTokens);
        Assert.Null(harness.Store.FindSession("session-1")!.ContextTokens);

        // Delivered again, it is the same compaction; another thread's (a sub-agent's) is not this session's.
        harness.Notify("item/completed", Item("item/completed", "c-1"));
        harness.Notify("item/completed", Item("item/completed", "c-9", threadId: "thread-child"));
        Assert.Equal(1, harness.Info.CompactionCount);

        harness.Notify("item/completed", Item("item/completed", "c-2"));
        Assert.Equal(2, harness.Info.CompactionCount);

        // The pair is still exactly what the mapper emits: one use on start, one result per completion.
        Assert.Equal(["tool_use", "tool_result", "tool_result", "tool_result"],
            harness.Events.Where(e => e.MessageId is "c-1" or "c-2").Select(e => e.Type));
        Assert.All(harness.Events.Where(e => e.Type == "tool_result"), e => Assert.Equal("Context compacted", e.Content));

        // The next request's usage replaces the mark.
        harness.Notify("thread/tokenUsage/updated", new
        {
            tokenUsage = new
            {
                total = new { inputTokens = 2000, cachedInputTokens = 900, outputTokens = 10, totalTokens = 2010 },
                last = new { inputTokens = 1000, cachedInputTokens = 0, outputTokens = 10, totalTokens = 1010 },
            },
        });
        Assert.Null(harness.Info.PromptCache!.InvalidatedBy);
        Assert.Equal(1010, harness.Info.ContextTokens);
        Assert.Equal(2, harness.Info.CompactionCount);
    }

    [Fact]
    public void A_session_from_before_the_count_stays_unknown()
    {
        var harness = new Harness();
        harness.Info.ThreadId = "thread-1";
        harness.Start("turn-1");

        harness.Notify("item/completed", Item("item/completed", "c-1"));

        Assert.Null(harness.Info.CompactionCount);
        Assert.Null(harness.Read().CompactionCount);
    }

    [Fact]
    public void Codex_reports_no_cache_ttl_or_request_start()
    {
        var info = new CodexSessionInfo { Id = "s", ProjectName = "p", ProjectPath = "." };
        using var usage = JsonDocument.Parse("""
            {"tokenUsage":{"total":{"inputTokens":2000,"cachedInputTokens":900},"last":{"inputTokens":1000,"cachedInputTokens":900}}}
            """);
        CodexInteractiveService.ApplyUsage(info, usage.RootElement);

        Assert.Null(info.PromptCache!.TtlSeconds);
        Assert.Null(info.PromptCache.LastRequestAt);
    }

    [Theory]
    [InlineData("gpt-a", "gpt-b", true)]
    [InlineData("gpt-a", "gpt-a", false)]
    [InlineData(null, "gpt-b", false)]
    [InlineData("gpt-a", null, false)]
    public void Only_a_change_between_two_named_models_invalidates_the_cache(string? previous, string? next, bool invalidated)
        => Assert.Equal(invalidated, CodexInteractiveService.RunsDifferentModel(previous, next));

    [Fact]
    public void A_live_model_change_marks_the_cache_until_the_next_request()
    {
        var harness = new Harness();
        harness.Info.ThreadId = "thread-1";
        harness.Info.Status = "Idle";
        harness.Info.PromptCache = new PromptCacheUsage(new(1000, 900));

        Assert.True(harness.SetInference("gpt-test", "high"));
        Assert.Null(harness.Info.PromptCache!.InvalidatedBy);
        Assert.True(harness.SetInference("gpt-other", "high"));
        Assert.Equal(PromptCacheInvalidations.ModelChanged, harness.Info.PromptCache!.InvalidatedBy);
        Assert.Equal(PromptCacheInvalidations.ModelChanged, harness.Store.FindSession("session-1")!.PromptCache!.InvalidatedBy);
    }
}
