using System.Text.Json;
using RedCompute.Plugin.Codex;
using Xunit;

namespace RedCompute.Plugin.Codex.Tests;

public class CodexTerminalActivityTests
{
    [Fact]
    public void PollsRetainOnlyFreshOutputFromTheirCommand()
    {
        var activity = new CodexTerminalActivity();
        Start(activity, "first");
        Start(activity, "second");
        Delta(activity, "first", "build ");
        Delta(activity, "second", "other");
        Delta(activity, "first", "ready");

        var first = Poll(activity, "first");
        Assert.Collection(first,
            call =>
            {
                Assert.Equal("tool_use", call.Type);
                Assert.Equal("TerminalPoll", call.ToolName);
                Assert.Equal("first", call.ParentToolUseId);
            },
            result =>
            {
                Assert.Equal("tool_result", result.Type);
                Assert.Equal("first", result.ParentToolUseId);
                Assert.Equal("build ready", result.ToolResult);
            });
        Assert.Equal(first[0].MessageId, first[1].MessageId);
        Assert.Equal("other", Poll(activity, "second")[1].ToolResult);
        var empty = Assert.Single(Poll(activity, "first"));
        Assert.NotEqual(first[0].MessageId, empty.MessageId);
    }

    [Fact]
    public void InputIsASeparateActionLinkedToItsCommand()
    {
        var activity = new CodexTerminalActivity();
        var input = Assert.Single(activity.Observe("item/commandExecution/terminalInteraction",
            JsonSerializer.SerializeToElement(new { itemId = "original", stdin = "private line" })));
        Assert.Equal("TerminalInput", input.ToolName);
        Assert.Null(input.ParentToolUseId);
        Assert.Equal("original", JsonSerializer.SerializeToElement(input.ToolInput).GetProperty("commandId").GetString());
        Assert.DoesNotContain("private line", JsonSerializer.Serialize(input));
    }

    [Fact]
    public void FinishingACommandDropsItsUnpolledCopy()
    {
        var activity = new CodexTerminalActivity();
        Start(activity, "finished");
        Delta(activity, "finished", "already retained by the command result");
        activity.Observe("item/completed",
            JsonSerializer.SerializeToElement(new { item = new { type = "commandExecution", id = "finished" } }));
        Assert.Single(Poll(activity, "finished"));
    }


    [Fact]
    public void PollOutputPreviewIsBoundedAndMarked()
    {
        var activity = new CodexTerminalActivity();
        Start(activity, "large");
        Delta(activity, "large", new string('x', 17_000));
        var preview = Poll(activity, "large")[1].ToolResult;
        Assert.NotNull(preview);
        Assert.StartsWith(new string('x', 16 * 1024), preview);
        Assert.EndsWith("[More output may be available in the command result.]", preview);
        Assert.Single(Poll(activity, "large"));
    }

    private static void Start(CodexTerminalActivity activity, string id) =>
        activity.Observe("item/started",
            JsonSerializer.SerializeToElement(new { item = new { type = "commandExecution", id } }));

    private static void Delta(CodexTerminalActivity activity, string itemId, string delta) =>
        activity.Observe("item/commandExecution/outputDelta", JsonSerializer.SerializeToElement(new { itemId, delta }));

    private static CodexStreamEvent[] Poll(CodexTerminalActivity activity, string itemId) =>
        activity.Observe("item/commandExecution/terminalInteraction",
            JsonSerializer.SerializeToElement(new { itemId, stdin = "" })).ToArray();
}
