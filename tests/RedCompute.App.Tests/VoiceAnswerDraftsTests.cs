using RedCompute.App.Services;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.PluginSdk;
using System.Text.Json;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class VoiceAnswerDraftsTests
{
    [Fact]
    public void Voice_caption_wire_timestamp_uses_server_occurrence()
    {
        var occurred = new DateTimeOffset(2026, 12, 12, 18, 25, 54, TimeSpan.Zero);
        var caption = new VoiceProviderEvent("session.output_transcript.preview", "frame", "The journal");
        using var json = JsonDocument.Parse(PipelineSession.Serialize(caption, occurredAt: occurred));
        Assert.Equal(occurred, json.RootElement.GetProperty("occurred_at").GetDateTimeOffset());
    }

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
