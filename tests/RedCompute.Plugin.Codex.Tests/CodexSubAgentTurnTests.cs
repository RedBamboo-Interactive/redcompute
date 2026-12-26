using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Codex;
using Xunit;
using Harness = RedCompute.Plugin.Codex.Tests.CodexProviderRetryTests.Harness;

namespace RedCompute.Plugin.Codex.Tests;

// One app-server connection carries the session's own thread and the threads of the sub-agents it
// spawns. Only the session's own thread may move its turn state. Order and ids of the first test are
// those of session dd6543b27a35 on 2026-12-26 (chat stability journal, same date).
public sealed class CodexSubAgentTurnTests
{
    private const string Parent = "thread-1";
    private const string Child = "thread-child";

    private static object Turn(string threadId, string id, string status = "inProgress") => new
    {
        threadId, turn = new { id, status, items = Array.Empty<object>() },
    };

    private static object Message(string threadId, string turnId, string id, string text) => new
    {
        threadId, turnId, item = new { type = "agentMessage", id, text, phase = "final_answer" },
    };

    private static Harness Running()
    {
        var harness = new Harness();
        harness.Info.ThreadId = Parent;
        harness.Notify("turn/started", Turn(Parent, "turn-parent"));
        return harness;
    }

    [Fact]
    public void A_sub_agent_turn_never_becomes_or_ends_the_sessions_turn()
    {
        var harness = Running();

        harness.Notify("turn/started", Turn(Child, "turn-child"));
        Assert.Equal("turn-parent", harness.SteeringTurn);

        harness.Notify("turn/completed", Turn(Child, "turn-child", "completed"));
        Assert.Equal("turn-parent", harness.SteeringTurn);
        Assert.Equal("Active", harness.Info.Status);
        Assert.Null(harness.Info.LastTurnEndedAt);
        Assert.DoesNotContain(harness.Events, e => e.Type is "status" or "error");

        harness.Notify("item/completed", Message(Parent, "turn-parent", "m-1", "Done."));
        harness.Notify("turn/completed", Turn(Parent, "turn-parent", "completed"));
        Assert.Equal("Idle", harness.Info.Status);
        Assert.Equal(SessionTurnOutcomes.Completed, harness.Info.LastTurnOutcome);
    }

    [Fact]
    public void The_sessions_text_survives_a_running_sub_agent_whose_own_text_stays_out()
    {
        var harness = Running();
        harness.Notify("turn/started", Turn(Child, "turn-child"));

        harness.Notify("item/completed", Message(Child, "turn-child", "m-child", "Child report"));
        harness.Notify("item/completed", Message(Parent, "turn-parent", "m-parent", "Parent answer"));

        Assert.Equal(["Parent answer"], harness.Store.Messages.Where(m => m.EventType == "text").Select(m => m.Content));
    }

    [Fact]
    public void A_sub_agent_that_outlives_the_turn_does_not_reopen_the_session()
    {
        var harness = Running();
        harness.Notify("turn/started", Turn(Child, "turn-child"));
        harness.Notify("item/completed", Message(Parent, "turn-parent", "m-1", "Done."));
        harness.Notify("turn/completed", Turn(Parent, "turn-parent", "completed"));

        harness.Notify("turn/started", Turn(Child, "turn-child-2"));
        harness.Notify("item/completed", Message(Child, "turn-child-2", "m-child", "Late report"));

        Assert.Equal("Idle", harness.Info.Status);
        Assert.Null(harness.SteeringTurn);
        Assert.DoesNotContain(harness.Store.Messages, m => m.Content == "Late report");
    }

    [Fact]
    public void A_sub_agents_usage_name_and_retries_are_not_the_sessions()
    {
        var harness = Running();
        harness.Notify("turn/started", Turn(Child, "turn-child"));
        harness.Info.Title = "Parent title";
        harness.Info.InputTokens = 100;
        var counts = new { inputTokens = 7, cachedInputTokens = 0, outputTokens = 1, totalTokens = 8 };

        harness.Notify("thread/tokenUsage/updated", new
        {
            threadId = Child, turnId = "turn-child", tokenUsage = new { total = counts, last = counts },
        });
        harness.Notify("thread/name/updated", new { threadId = Child, name = "Child title" });
        harness.Notify("error", new
        {
            threadId = Child, turnId = "turn-child", willRetry = true,
            error = new { message = "Reconnecting... 1/5", codexErrorInfo = "serverOverloaded" },
        });

        Assert.Equal(100, harness.Info.InputTokens);
        Assert.Equal("Parent title", harness.Info.Title);
        Assert.Null(harness.Info.ProviderRetry);
    }

    [Fact]
    public void A_sub_agents_tool_activity_still_shows()
    {
        var harness = Running();
        harness.Notify("turn/started", Turn(Child, "turn-child"));

        harness.Notify("item/started", new
        {
            threadId = Child, turnId = "turn-child",
            item = new { type = "commandExecution", id = "exec-child", command = "git status" },
        });

        Assert.Contains(harness.Events, e => e.Type == "tool_use" && e.MessageId == "exec-child");
    }
}
