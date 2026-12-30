using System.Diagnostics;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.Plugin.VoicePipeline.Text;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>Square-bracket cues: in the performed variant where they were written, in no caption and no limit.</summary>
public sealed class SpeechCueTests
{
    [Theory]
    [InlineData("[chuckles] Okay, yeah, that one works.", "Okay, yeah, that one works.", "[chuckles] Okay, yeah, that one works.")]
    [InlineData("Well, [sighs] it broke again this morning.", "Well, it broke again this morning.", "Well, [sighs] it broke again this morning.")]
    [InlineData("Well [sighs], it broke again this morning.", "Well, it broke again this morning.", "Well [sighs], it broke again this morning.")]
    [InlineData("That went better than expected. [laughs]", "That went better than expected.", "That went better than expected. [laughs]")]
    [InlineData("That went better than expected [laughs].", "That went better than expected.", "That went better than expected [laughs].")]
    [InlineData("That went better than expected [laughs]", "That went better than expected.", "That went better than expected [laughs].")]
    [InlineData("*[clears throat]* Right, **here it is** then.", "Right, here it is then.", "[clears throat] Right, here it is then.")]
    [InlineData("[laughs][gasps] You did it, really?", "You did it, really?", "[laughs] [gasps] You did it, really?")]
    [InlineData("That was close. [sighs][Blue Cinema](https://example.org) has two seats.", "That was close. Blue Cinema has two seats.", "That was close. [sighs] Blue Cinema has two seats.")]
    [InlineData("Ah [rires] ! C'est vraiment très bien.", "Ah ! C'est vraiment très bien.", "Ah [rires]! C'est vraiment très bien.")]
    [InlineData("[Blue Cinema](https://example.org) lists it. [happy sigh] Finally.", "Blue Cinema lists it. Finally.", "Blue Cinema lists it. [happy sigh] Finally.")]
    [InlineData("It opens on Friday at seven. [sighs] [Listing](https://example.org)", "It opens on Friday at seven.", "It opens on Friday at seven. [sighs]")]
    [InlineData("[laughs]", "", "[laughs]")]
    [InlineData("[laughs].", "", "[laughs]")]
    [InlineData("[laughs]\n\n[sighs]", "", "[laughs] [sighs]")]
    public void A_cue_is_performed_in_place_and_is_no_word(string content, string words, string performed)
    {
        var spoken = Oralizer.OralizeWithCues(content);
        Assert.Equal([words], spoken.Sentences);
        Assert.Equal([performed], spoken.Performed!);
    }

    [Theory]
    [InlineData("[chuckles](https://example.org) is the name of the show.")]
    [InlineData("It is written in note [12] and in [v0.3] as well.")]
    [InlineData("Look at [see https://example.org now] in the file.")]
    [InlineData("They said [this is far too long to be a sound that anyone makes] and left.")]
    [InlineData("They said [well, sort of] and left it there.")]
    public void Other_brackets_and_links_are_read_as_before(string content)
    {
        var spoken = Oralizer.OralizeWithCues(content);
        Assert.Equal(Oralizer.Oralize(content), spoken.Sentences);
        Assert.Null(spoken.Performed);
    }

    [Fact]
    public void A_cue_between_sentences_or_paragraphs_attaches_to_a_neighbour()
    {
        var spoken = Oralizer.OralizeWithCues("The first build went through without a problem. [sighs] The second one did not, sadly.\n\n[laughs]\n\nWe can try it again tomorrow morning.");
        Assert.Equal(["The first build went through without a problem.", "The second one did not, sadly.", "We can try it again tomorrow morning."],
            spoken.Sentences);
        Assert.Equal([null, "[sighs] The second one did not, sadly.", "[laughs] We can try it again tomorrow morning."], spoken.Performed!);
    }

    [Fact]
    public void Cues_change_neither_the_split_nor_the_length_limits()
    {
        foreach (var reply in OralizerTests.Corpus.Concat(OralizerTests.Negations))
        {
            var cued = "[clears throat] " + reply.Replace(", ", " [sighs], ").Replace(". ", ". [laughs] ");
            var spoken = Oralizer.OralizeWithCues(cued);
            Assert.Equal(Oralizer.Oralize(reply), spoken.Sentences);
        }
    }
}

/// <summary>A call without a fast layer: the agent's own words are said while its turn goes on.</summary>
[Collection("VoicePipeline")]
public sealed class VoiceOwnWordsTests
{
    private const string Interim = "Oh, the video! Hang on, let me pull it up.";
    private const string Final = "It is the one from last Sunday.";
    private const int Ceiling = 20_000;

    private static async Task<string> TurnAsync(FakePeer peer, EventLog log, CancellationToken ct)
    {
        peer.Say();
        return (await log.WaitAsync(e => e.Type == "session.delegation.created", ct)).DelegationId!;
    }

    private static string[] Captions(EventLog log) => [.. log.Of("session.output_transcript.delta").Select(e => e.Delta!.Trim())];

    [Theory]
    [InlineData(true)]  // the final arrives after the line was heard
    [InlineData(false)] // the final arrives before the line has any audio
    public async Task An_interim_line_leaves_the_work_open_and_the_final_follows_it(bool heardFirst)
    {
        using var deadline = new CancellationTokenSource(Ceiling);
        var ct = deadline.Token;
        var synthesis = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (heardFirst) synthesis.SetResult();
        var calls = new FakeCalls { TtsGate = synthesis.Task };
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["ttsProvider"] = "elevenlabs", "elevenlabs/Voice", ct: ct);
        try
        {
            var d = await TurnAsync(peer, log, ct);
            await provider.SendDelegationUpdateAsync(id, d, Update("s1", "spoken", "[gasps] " + Interim), ct);
            if (heardFirst)
            {
                await DrainToCaptionAsync(peer, log, Interim, ct);
                Assert.Empty(log.Of("session.delegation.cancelled"));
            }
            await provider.SendDelegationUpdateAsync(id, d, Update("s1", "spoken", "[gasps] " + Interim), ct); // delivered twice
            await provider.SendDelegationUpdateAsync(id, d, Update("s2", "spoken", "Still looking, nearly there now."), ct);
            await provider.SendDelegationUpdateAsync(id, d, Update("result", "commentary", Final + " [laughs]"), ct);
            synthesis.TrySetResult();
            await DrainToCaptionAsync(peer, log, Final, ct);

            Assert.Equal([Interim, "Still looking, nearly there now.", Final], Captions(log));
            // Sentences are prepared in parallel, so their synthesis calls arrive in any order.
            var cues = calls.TtsCalls.ToDictionary(call => (string)call.Parameters["text"]!,
                call => call.Parameters.GetValueOrDefault("expressiveText") as string);
            Assert.Equal(3, cues.Count);
            Assert.Equal("[gasps] " + Interim, cues[Interim]);
            Assert.Null(cues["Still looking, nearly there now."]);
            Assert.Equal(Final + " [laughs]", cues[Final]);
            Assert.All(log.Of("session.output_transcript.delta"), e => Assert.Equal(d, e.DelegationId));
            Assert.Equal(1, provider.MetricsOf(id)!.StaleUpdatesIgnored);
            Assert.Empty(log.Of("session.delegation.cancelled"));
            Assert.Empty(log.Of("session.notice"));
            Assert.DoesNotContain(peer.Sent, json => json.Contains("gasps") || json.Contains("laughs"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Speaking_over_an_interim_line_cuts_it_and_the_work_behind_it(bool finalQueued)
    {
        using var deadline = new CancellationTokenSource(Ceiling);
        var ct = deadline.Token;
        var calls = new FakeCalls { TtsDurationMs = 3000 };
        using var peer = new FakePeer(TimeSpan.FromMilliseconds(20));
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["fullDuplex"] = true, ct: ct);
        try
        {
            var d = await TurnAsync(peer, log, ct);
            await provider.SendDelegationUpdateAsync(id, d, Update("s1", "spoken", Interim), ct);
            Assert.True(await UntilAsync(() => peer.FramesPlayed >= 5 && peer.Playback.QueuedSamples > 0));
            if (finalQueued)
            {
                await provider.SendDelegationUpdateAsync(id, d, Update("result", "commentary", Final), ct);
                Assert.True(await UntilAsync(() => calls.SpokenTexts.Contains(Final))); // prepared while the line plays
            }

            peer.Voice(400);
            var cancelled = await log.WaitAsync(e => e.Type == "session.delegation.cancelled", ct);
            Assert.Equal(d, cancelled.DelegationId);
            Assert.Equal(finalQueued ? "retired" : "barge_in", cancelled.TranscriptReason);
            Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples == 0));
            await provider.SendDelegationUpdateAsync(id, d, Update("late", "commentary", "This came too late to be said."), ct);
            Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.StaleUpdatesIgnored == 1));
            Assert.Equal(1, provider.MetricsOf(id)!.Interrupts);
            Assert.Empty(Captions(log));
            Assert.DoesNotContain("This came too late to be said.", calls.SpokenTexts);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory]
    [InlineData("playing")]
    [InlineData("queued")]
    [InlineData("alone")]
    public async Task The_nothing_new_result_completes_the_work_without_touching_what_is_being_said(string interim)
    {
        using var deadline = new CancellationTokenSource(Ceiling);
        var ct = deadline.Token;
        const string second = "Still looking, nearly there now.";
        var calls = new FakeCalls();
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var stages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var provider = NewProvider(Config(c => c["novaTimeoutMs"] = 1_000), stages.Enqueue, calls, _ => peer);
        await provider.StartAsync();
        var id = (await provider.CreateVoiceSessionAsync(Request(), log.Sink, ct)).ProviderSessionId;
        await log.WaitForType("session.started");
        try
        {
            var d = await TurnAsync(peer, log, ct);
            string[] said = interim switch { "alone" => [], "playing" => [Interim], _ => [Interim, second] };
            for (int i = 0; i < said.Length; i++)
                await provider.SendDelegationUpdateAsync(id, d, Update($"s{i}", "spoken", said[i]), ct);
            if (said.Length > 0)
            {
                Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0));
                Assert.True(peer.TakeFrame(new short[RedCompute.Plugin.VoicePipeline.Audio.PlaybackBuffer.FrameSamples]));
            }

            await provider.SendDelegationUpdateAsync(id, d,
                Update($"result:vs_test:{d}", "commentary", $" {PipelineSession.NothingNewContent}\n"), ct);
            Assert.True(await UntilAsync(() => stages.Any(line => line.Contains("stage=result_ready "))));
            if (said.Length > 0) await DrainToCaptionAsync(peer, log, said[^1], ct);
            await Task.Delay(1_200, ct); // past the "taking longer" wait: its timer is stopped

            Assert.Equal(said, Captions(log));
            Assert.Equal(said.Order(), calls.SpokenTexts.Order()); // prepared in parallel
            Assert.Empty(log.Of("session.notice"));
            Assert.Empty(log.Of("session.output_transcript.ended"));
            Assert.Empty(log.Of("session.delegation.cancelled"));
            Assert.DoesNotContain(peer.Sent, json => json.Contains("nothing-new"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact]
    public async Task Another_answer_with_nothing_to_say_keeps_its_notice()
    {
        using var deadline = new CancellationTokenSource(Ceiling);
        var calls = new FakeCalls();
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, ct: deadline.Token);
        try
        {
            var d = await TurnAsync(peer, log, deadline.Token);
            await provider.SendDelegationUpdateAsync(id, d, Update("result", "commentary", "<!-- something else -->"), default);
            Assert.Equal("answer_in_chat", (await log.WaitForType("session.notice")).ErrorCode);
            Assert.Empty(calls.TtsCalls);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory]
    [InlineData("elevenlabs", null)]
    [InlineData("elevenlabs", EphemeralErrorCodes.BackendError)] // a model without audio tags refuses it
    [InlineData("tts-test", null)]
    public async Task A_sound_alone_is_performed_or_skipped_but_never_read_shown_or_reported_as_a_failure(string tts, string? error)
    {
        using var deadline = new CancellationTokenSource(Ceiling);
        var ct = deadline.Token;
        var calls = new FakeCalls { TtsError = error };
        using var peer = new FakePeer();
        var log = new EventLog();
        var stages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["ttsProvider"] = tts, tts + "/Voice", ct: ct, trace: stages.Enqueue);
        try
        {
            var d = await TurnAsync(peer, log, ct);
            await provider.SendDelegationUpdateAsync(id, d, Update("s1", "spoken", "[laughs]"), ct);
            var ended = await log.WaitAsync(e => e.Type == "session.output_transcript.ended", ct);
            Assert.Equal("completed", ended.TranscriptReason);
            Assert.Equal(tts == "elevenlabs" ? ["[laughs]"] : [], calls.TtsCalls.Select(call => (string)call.Parameters["expressiveText"]!));
            Assert.DoesNotContain(calls.SpokenTexts, text => text.Contains('['));
            string? reason = tts == "elevenlabs" ? error : EphemeralErrorCodes.ValidationFailed;
            var skipped = stages.Where(line => line.Contains("stage=sound_skipped ")).ToArray();
            if (reason is null) Assert.Empty(skipped);
            else Assert.Contains($"reason={reason} ", Assert.Single(skipped)); // the log says why, without the sound
            Assert.DoesNotContain(stages, line => line.Contains("laughs"));

            calls.TtsError = null;
            await provider.SendDelegationUpdateAsync(id, d, Update("result", "commentary", Final), ct);
            await log.WaitAsync(e => e.Type == "session.output_transcript.delta", ct);
            Assert.Equal([Final], Captions(log));
            Assert.Empty(log.Of("session.notice"));
            Assert.DoesNotContain(peer.Sent, json => json.Contains("laughs"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact]
    public async Task A_speech_provider_without_tags_gets_the_words_alone()
    {
        using var deadline = new CancellationTokenSource(Ceiling);
        var calls = new FakeCalls();
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, ct: deadline.Token);
        try
        {
            var d = await TurnAsync(peer, log, deadline.Token);
            await provider.SendDelegationUpdateAsync(id, d, Update("s1", "spoken", "Oh, [sighs] that one again."), default);
            await log.WaitForType("session.output_transcript.delta");
            var call = Assert.Single(calls.TtsCalls);
            Assert.Equal("Oh, that one again.", call.Parameters["text"]);
            Assert.False(call.Parameters.ContainsKey("expressiveText"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact]
    public async Task An_interim_line_starts_the_taking_longer_wait_again()
    {
        using var deadline = new CancellationTokenSource(Ceiling);
        var calls = new FakeCalls();
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["novaTimeoutMs"] = 2_000, ct: deadline.Token);
        try
        {
            var d = await TurnAsync(peer, log, deadline.Token);
            await Task.Delay(1_000);
            var sinceSpoken = Stopwatch.StartNew();
            await provider.SendDelegationUpdateAsync(id, d, Update("s1", "spoken", Interim), default);
            Assert.Equal("taking_longer", (await log.WaitForType("session.notice", Ceiling)).ErrorCode);
            Assert.InRange(sinceSpoken.ElapsedMilliseconds, 1_900, Ceiling);
            Assert.Single(log.Of("session.notice"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact]
    public async Task A_call_with_a_fast_layer_reads_brackets_as_before_and_ignores_spoken_updates()
    {
        using var deadline = new CancellationTokenSource(Ceiling);
        var ct = deadline.Token;
        const string answer = "They wrote [chuckles] in the script twice.";
        var calls = new FakeCalls();
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c =>
        {
            c["conversationEnabled"] = true;
            c["conversationProvider"] = "fixture";
            c["conversationModel"] = "fixture-model";
            c["conversationTimeoutMs"] = 150;
            c["fullDuplex"] = true;
            c["ttsProvider"] = "elevenlabs";
        }, "elevenlabs/Voice", ct: ct);
        try
        {
            var d = await TurnAsync(peer, log, ct);
            await provider.SendDelegationUpdateAsync(id, d, Update("s1", "spoken", Interim), ct);
            await provider.SendDelegationUpdateAsync(id, d, Update("result", "commentary", answer), ct);
            await log.WaitAsync(e => e.Type == "session.output_transcript.delta", ct);
            Assert.Equal([answer], Captions(log));
            Assert.Equal([answer], calls.SpokenTexts);
            Assert.False(Assert.Single(calls.TtsCalls).Parameters.ContainsKey("expressiveText"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }
}
