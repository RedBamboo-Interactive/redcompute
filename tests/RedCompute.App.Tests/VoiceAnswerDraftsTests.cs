using RedCompute.App.Services;
using RedCompute.Core.Sessions;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class VoiceAnswerDraftsTests
{
    [Fact]
    public void Only_complete_paragraphs_of_the_bound_final_item_are_visible()
    {
        const string turn = "voice:call:delegation:user";
        var drafts = new VoiceAnswerDrafts();
        drafts.Observe("session", Frame(1, "Commentary\n\n", phase: "commentary"));
        drafts.Observe("session", Frame(2, "First paragraph.", phase: "final_answer"));
        Assert.Null(drafts.Read("session", turn));

        drafts.Observe("session", Frame(3, "\n", phase: "final_answer"));
        drafts.Observe("session", Frame(4, "\nNext", phase: "final_answer"));
        drafts.Observe("session", Frame(4, "repeated delta", phase: "final_answer"));
        drafts.Observe("session", Frame(5, "other item.", phase: "final_answer", item: "other"));
        Assert.Equal("First paragraph.", drafts.Read("session", turn));
        Assert.Null(drafts.Read("different-session", turn));
        Assert.Null(drafts.Read("session", "voice:call:other:user"));

        drafts.Observe("session", Frame(6, " paragraph.\n\n", phase: "final_answer"));
        Assert.Equal("First paragraph.\n\nNext paragraph.", drafts.Read("session", turn));

        static UnifiedStreamEvent Frame(long sequence, string text, string phase, string item = "m") => new()
        {
            Type = "text", Content = text, Phase = phase, IsPartial = true, MessageId = item,
            TurnId = "voice:call:delegation:user", Sequence = sequence, Epoch = "epoch",
        };
    }
}
