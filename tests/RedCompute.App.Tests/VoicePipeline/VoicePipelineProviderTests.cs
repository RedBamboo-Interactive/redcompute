using System.Diagnostics;
using System.IO.Pipelines;
using System.Text.Json;
using RedCompute.Core.Providers;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.Plugin.VoicePipeline.Text;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>
/// The provider with a fake transport, fake STT and TTS and a fake host: ordering of events, N commentary, no deadlock
/// with the coordinator's gate, the speaking rules, the failures, two sessions at once. One collection: the session
/// limit and the native library are process-wide.
/// </summary>
[Collection("VoicePipeline")]
public sealed class VoicePipelineProviderTests
{
    [Fact]
    public async Task Local_TTS_receives_the_selected_emotion_as_a_separate_parameter()
    {
        var calls = new FakeCalls();
        var speech = new SpeechCapabilities(calls, new FakeAuthorization(),
            new VoicePipelineSettings(), "tts-local", "voice");
        await using var audio = await speech.OpenSpeechAsync("Hello.", "voice", default, VoiceEmotion.Happy);

        var invocation = Assert.Single(calls.TtsCalls);
        Assert.Equal("Hello.", invocation.Parameters["text"]);
        Assert.Equal("happy", invocation.Parameters["emotion"]);
    }

    [Theory]
    [InlineData("en", "fr", 0.80, "auto")]        // clear French on an English call stays French
    [InlineData("en", "en", 0.36, "auto")]        // the expected language needs no second look
    [InlineData("en", "es", 0.36, "auto,en")]     // too unsure: the expected language settles it
    [InlineData("en", "cy", 0.90, "auto,en")]     // a language no call supports
    [InlineData("auto", "ja", 0.36, "auto")]      // nothing was expected
    public async Task Speech_decides_its_language_and_the_call_language_settles_a_doubt(string expected, string detected,
        double probability, string asked)
    {
        var calls = new FakeCalls
        {
            SttDetects = (detected, probability),
            SttText = call => $"heard as {call.Parameters["language"]}",
        };
        var speech = new SpeechCapabilities(calls, new FakeAuthorization(), new VoicePipelineSettings(), "tts-test", "voice");

        var outcome = await speech.TranscribeAsync(new short[3200], null, default, language: expected);

        Assert.Equal(asked.Split(','), calls.SttCalls.Select(call => call.Parameters["language"]));
        Assert.Equal($"heard as {asked.Split(',')[^1]}", Assert.Single(outcome.Segments!).Text);
    }

    [Fact]
    public async Task A_failed_second_look_keeps_what_was_first_heard()
    {
        var calls = new FakeCalls { SttDetects = ("es", 0.36) };
        calls.BeforeStt = (call, _) => Equals(call.Parameters["language"], "en")
            ? throw new InvalidOperationException("recognizer gone") : Task.CompletedTask;
        var speech = new SpeechCapabilities(calls, new FakeAuthorization(), new VoicePipelineSettings(), "tts-test", "voice");

        var outcome = await speech.TranscribeAsync(new short[3200], null, default, language: "en");

        Assert.True(outcome.Ok);
        Assert.Equal("Bonjour Nova", Assert.Single(outcome.Segments!).Text);
    }

    // ---- events ----
    [Fact(Timeout = 30_000)]
    public async Task Interleaved_participants_keep_their_own_audio_and_caption_identity()
    {
        var calls = new FakeCalls();
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        var first = new VoiceProviderSpeaker("first", "First", "/api/assets/first.png");
        var second = new VoiceProviderSpeaker("second", "Second");
        try
        {
            // First finishes while Second is still speaking. Silence from First must not
            // terminate Second's capture or contribute to Second's recognized utterance.
            for (var frame = 0; frame < 65; frame++)
            {
                peer.OnAudioFrame?.Invoke(new(Enumerable.Repeat((short)(frame < 16 ? 6000 : 0), 320).ToArray(), first));
                peer.OnAudioFrame?.Invoke(new(Enumerable.Repeat((short)(frame < 47 ? 3000 : 0), 320).ToArray(), second));
                if (frame % 20 == 19) await Task.Delay(5);
            }
            for (var frame = 0; frame < 40; frame++)
                peer.OnAudioFrame?.Invoke(new(new short[320], second));

            var firstTurn = await log.WaitAsync(evt => evt.Type == "session.input_transcript.delta" && evt.Speaker == first);
            var secondTurn = await log.WaitAsync(evt => evt.Type == "session.input_transcript.delta" && evt.Speaker == second);
            Assert.NotEqual(firstTurn.UtteranceId, secondTurn.UtteranceId);
            var committed = peer.Sent.Select(json => JsonSerializer.Deserialize<JsonElement>(json))
                .Where(evt => evt.GetProperty("type").GetString() == "session.input_transcript.committed").ToArray();
            Assert.Equal(new[] { "first", "second" },
                committed.Select(evt => evt.GetProperty("voice_speaker").GetProperty("key").GetString()));
            Assert.Equal("/api/assets/first.png", committed[0].GetProperty("voice_speaker").GetProperty("avatarUrl").GetString());
            Assert.Equal(2, calls.SttCalls.Count);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }


    [Fact(Timeout = 30_000)]
    public async Task Room_uses_the_roster_to_admit_turns_and_cut_an_implicit_reply()
    {
        var calls = new FakeCalls { SttDefaultText = "Can you hear me?" };
        using var peer = new FakePeer { RoomAgentName = "Nova" };
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        var speaker = new VoiceProviderSpeaker("speaker", "Speaker");
        Task SayAsync() => FeedParticipantAsync(peer, speaker);
        try
        {
            peer.OnRoomRoster!(["speaker"]);
            await SayAsync();
            var solo = await log.WaitForType("session.delegation.created");
            peer.OnRoomRoster!(["speaker", "quiet"]);
            await log.WaitAsync(evt => evt.Type == "session.delegation.cancelled" && evt.DelegationId == solo.DelegationId);

            await SayAsync();
            Assert.True(await UntilAsync(() => peer.Sent.Count(json => json.Contains("session.input_transcript.committed")) == 2));
            Assert.Single(log.Of("session.delegation.created"));

            calls.SttDefaultText = "Hey, Nova, can you hear me?";
            await SayAsync();
            var named = await log.WaitAsync(evt => evt.Type == "session.delegation.created" && evt.DelegationId != solo.DelegationId);
            peer.OnRoomRoster!(["speaker", "quiet", "another"]);
            await provider.SendDelegationUpdateAsync(id, named.DelegationId!, Update("named", "commentary", "Yes, I hear you."), default);
            await log.WaitAsync(evt => evt.Type == "session.output_transcript.delta" && evt.DelegationId == named.DelegationId);
            Assert.Equal(2, log.Of("session.delegation.created").Length);
            Assert.DoesNotContain(log.Of("session.delegation.cancelled"), evt => evt.DelegationId == named.DelegationId);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    private static async Task FeedParticipantAsync(FakePeer peer, VoiceProviderSpeaker speaker)
    {
        for (var frame = 0; frame < 65; frame++)
        {
            peer.OnAudioFrame?.Invoke(new(Enumerable.Repeat((short)(frame < 20 ? 6000 : 0), 320).ToArray(), speaker));
            if (frame % 20 == 19) await Task.Delay(5);
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("auto", "en", "English")]
    [InlineData("de", "de", "German")]
    [InlineData("es", "es", "Spanish")]
    [InlineData("it", "it", "Italian")]
    public async Task Call_languages_reach_transcription_and_synthesis(string listening, string reply, string language)
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var provider = NewProvider(Config(null), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        var created = await provider.CreateVoiceSessionAsync(
            Request() with { ListeningLanguage = listening, ReplyLanguage = reply }, log.Sink, CancellationToken.None);
        try
        {
            await log.WaitForType("session.started");
            peer.Say();
            var delegation = await log.WaitForType("session.delegation.created");
            await provider.SendDelegationUpdateAsync(created.ProviderSessionId, delegation.DelegationId!,
                Update("english", "commentary", "I heard you."), default);
            await log.WaitForType("session.output_transcript.delta");
            Assert.Equal("auto", Assert.Single(calls.SttCalls).Parameters["language"]);
            Assert.Equal(language, calls.TtsCalls.Single(call => Equals(call.Parameters["text"], "I heard you.")).Parameters["language"]);
        }
        finally { await provider.CloseVoiceSessionAsync(created.ProviderSessionId, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Same_call_settings_keep_the_in_flight_turn_and_change_the_next_one()
    {
        var calls = new FakeCalls();
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        try
        {
            peer.Say();
            var first = (await log.WaitForType("session.delegation.created")).DelegationId!;
            await provider.SetCallSettingsAsync(id, new("Dylan", "auto", "en", "liveportrait"), default);
            await provider.SendDelegationUpdateAsync(id, first, Update("first", "commentary", "Je vous entends."), default);
            await log.WaitAsync(evt => evt.Type == "session.output_transcript.delta" && evt.Delta == "Je vous entends. ");

            peer.Say();
            var second = (await log.WaitAsync(evt => evt.Type == "session.delegation.created"
                && evt.DelegationId != first)).DelegationId!;
            await provider.SendDelegationUpdateAsync(id, second, Update("second", "commentary", "I hear you."), default);
            await log.WaitAsync(evt => evt.Type == "session.output_transcript.delta" && evt.Delta == "I hear you. ");

            Assert.Equal(["auto", "auto"], calls.SttCalls.Select(call => call.Parameters["language"]));
            Assert.Equal(["French", "English"], calls.TtsCalls.Select(call => call.Parameters["language"]));
            Assert.Equal(["Serena", "Dylan"], calls.TtsCalls.Select(call => call.Parameters["voice"]));
            Assert.Single(log.Of("session.started"));
            Assert.Empty(log.Of("session.closed"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task A_turn_gives_started_then_the_user_transcript_then_the_delegation_with_unique_event_ids()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);

        peer.Say();
        var delegation = await log.WaitForType("session.delegation.created");

        Assert.Equal(["session.started", "session.input_transcript.delta", "session.delegation.created"], log.Types.Take(3));
        Assert.Equal("Bonjour Nova", log.Of("session.input_transcript.delta")[0].Delta);
        Assert.False(string.IsNullOrEmpty(delegation.DelegationId));
        var ids = log.All.Select(e => e.EventId).ToArray();
        Assert.All(ids, e => Assert.False(string.IsNullOrEmpty(e)));
        Assert.Equal(ids.Length, ids.Distinct().Count());
        // The browser reads the same events on the data channel, in the GPT-Live shapes.
        var input = Assert.Single(peer.Sent.Select(json => JsonSerializer.Deserialize<JsonElement>(json)),
            e => e.GetProperty("type").GetString() == "session.input_transcript.delta");
        Assert.Equal("Bonjour Nova", input.GetProperty("delta").GetString());
        Assert.Equal(delegation.DelegationId, input.GetProperty("caption_id").GetString());
        Assert.True(input.GetProperty("caption_final").GetBoolean());
        Assert.Contains(peer.Sent, s => s.Contains("\"type\":\"session.delegation.created\"") && s.Contains($"\"delegation\":{{\"id\":\"{delegation.DelegationId}\"}}"));

        // STT: the named provider, French, a WAV of the turn.
        var stt = Assert.Single(calls.SttCalls);
        Assert.Equal("stt-test", stt.ProviderName);
        Assert.Equal("stt", stt.CapabilitySlug);
        Assert.Equal("auto", stt.Parameters["language"]);
        Assert.StartsWith("UklGR", (string)stt.Parameters["audio_base64"]!); // "RIFF" in base64
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact]
    public async Task Several_commentary_are_all_spoken_in_order_and_each_is_acknowledged()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var calls = new FakeCalls();
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, ct: deadline.Token);
        try
        {
            peer.Say();
            var d = (await log.WaitAsync(e => e.Type == "session.delegation.created", deadline.Token)).DelegationId!;

            const string first = "Première partie de la réponse pour Nova.";
            const string second = "Deuxième phrase prononcée sans interruption.";
            await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", $"{first} {second}"), deadline.Token);
            await provider.SendDelegationUpdateAsync(id, d, Update("c2", "commentary", "Autre commentaire."), deadline.Token);
            await provider.SendDelegationUpdateAsync(id, d, Update("c3", "commentary", "Troisième."), deadline.Token);

            Task<VoiceProviderEvent> Acknowledged(string eventId)
                => log.WaitAsync(e => e.Type == "session.delegation.update.accepted" && e.ClientEventId == eventId, deadline.Token);
            await Acknowledged("c1");
            await DrainToCaptionAsync(peer, log, first, deadline.Token);
            await DrainToCaptionAsync(peer, log, second, deadline.Token);
            await Acknowledged("c2");
            await DrainToCaptionAsync(peer, log, "Autre commentaire.", deadline.Token);
            await Acknowledged("c3");
            await DrainToCaptionAsync(peer, log, "Troisième.", deadline.Token);
            Assert.Equal(["c1", "c2", "c3"], log.Of("session.delegation.update.accepted").Select(e => e.ClientEventId));
            Assert.Equal($"{first} {second} Autre commentaire. Troisième. ",
                string.Concat(log.Of("session.output_transcript.delta").Select(e => e.Delta)));
            var browserCaptions = peer.Sent.Select(json => JsonSerializer.Deserialize<JsonElement>(json))
                .Where(e => e.GetProperty("type").GetString() == "session.output_transcript.delta").ToArray();
            Assert.Equal(4, browserCaptions.Length);
            Assert.Equal(browserCaptions[0].GetProperty("caption_id").GetString(), browserCaptions[1].GetProperty("caption_id").GetString());
            Assert.False(browserCaptions[0].TryGetProperty("caption_final", out _));
            Assert.True(browserCaptions[1].GetProperty("caption_final").GetBoolean());
            Assert.NotEqual(browserCaptions[1].GetProperty("caption_id").GetString(), browserCaptions[2].GetProperty("caption_id").GetString());
            // The first reply uses two TTS calls and one caption group.
            Assert.Equal([first, second, "Autre commentaire.", "Troisième."], calls.SpokenTexts);
            Assert.All(calls.TtsCalls, c =>
            {
                Assert.Equal("tts-test", c.ProviderName);
                Assert.Equal("Serena", c.Parameters["voice"]);
                Assert.Equal("French", c.Parameters["language"]);
                Assert.Equal(true, c.Parameters["stream"]);
            });
            var ids = log.All.Select(e => e.EventId).ToArray();
            Assert.Equal(ids.Length, ids.Distinct().Count());
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Changing_voice_pins_the_earlier_reply_and_only_changes_the_next_reply()
    {
        var calls = new FakeCalls();
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        try
        {
            peer.Say();
            var first = (await log.WaitForType("session.delegation.created")).DelegationId!;
            await provider.SetNextVoiceAsync(id, "Dylan", default);
            await provider.SendDelegationUpdateAsync(id, first, Update("voice1", "commentary", "Première réponse."), default);
            await log.WaitAsync(evt => evt.Type == "session.output_transcript.delta" && evt.Delta == "Première réponse. ");

            peer.Say();
            var second = (await log.WaitAsync(evt => evt.Type == "session.delegation.created" && evt.DelegationId != first)).DelegationId!;
            await provider.SendDelegationUpdateAsync(id, second, Update("voice2", "commentary", "Deuxième réponse."), default);
            await log.WaitAsync(evt => evt.Type == "session.output_transcript.delta" && evt.Delta == "Deuxième réponse. ");

            Assert.Equal("Serena", calls.TtsCalls.Single(call => Equals(call.Parameters["text"], "Première réponse.")).Parameters["voice"]);
            Assert.Equal("Dylan", calls.TtsCalls.Single(call => Equals(call.Parameters["text"], "Deuxième réponse.")).Parameters["voice"]);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Sending_an_update_returns_at_once_even_when_the_host_is_stuck_on_its_gate()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;

        // The coordinator holds state.Gate while it calls SendDelegationUpdateAsync, and its own event handler takes the
        // same gate: a provider that awaited onEvent in there would never return.
        var gate = new SemaphoreSlim(1, 1);
        log.Behind = async _ => { await gate.WaitAsync(); gate.Release(); };
        await gate.WaitAsync();
        var sw = Stopwatch.StartNew();
        for (int i = 1; i <= 3; i++)
            await provider.SendDelegationUpdateAsync(id, d, Update($"u{i}", "commentary", $"Réponse numéro {i}."), default).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(sw.ElapsedMilliseconds < 500, $"returned after {sw.ElapsedMilliseconds} ms");

        gate.Release(); // the host frees its gate: the queued events flow
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("numéro 3"));
        Assert.Equal(3, log.Of("session.delegation.update.accepted").Length);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_host_that_throws_on_an_event_does_not_stop_the_events_after_it()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        log.Behind = evt => evt.Type == "session.started" ? throw new InvalidOperationException("host refused") : Task.CompletedTask;
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        await log.WaitForType("session.delegation.created");
        await provider.CloseVoiceSessionAsync(id, default);
        Assert.Contains("session.closed", log.Types);
    }

    // ---- what is said ----

    [Fact(Timeout = 30_000)]
    public async Task Waiting_is_visual_only_even_with_a_legacy_configured_phrase()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => { c["waitPhraseDelayMs"] = 150; c["waitPhrase"] = "Legacy filler."; c["novaTimeoutMs"] = 1_000; });
        peer.Say();
        await log.WaitForType("session.delegation.created");

        var notice = await log.WaitForType("session.notice");
        Assert.Equal("taking_longer", notice.ErrorCode);
        Assert.Equal(0, peer.FramesPlayed);
        Assert.Empty(log.Of("session.output_transcript.delta"));
        Assert.Empty(calls.TtsCalls);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_reply_before_the_timeout_produces_only_its_own_speech()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["novaTimeoutMs"] = 1_000);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Voici la réponse complète."), default);

        await log.WaitAsync(e => e.Type == "session.output_transcript.delta");
        await Task.Delay(1_050); // past the visual timeout
        Assert.Empty(log.Of("session.notice"));
        Assert.Single(calls.TtsCalls);
        Assert.InRange(peer.FramesPlayed, 1, 14);                      // one 200 ms sentence, not two
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Short_speech_has_a_pcm_inactivity_deadline(bool acknowledgment, bool stalls)
    {
        const string sentence = "I'll check that.";
        var audio = new Pipe();
        var calls = new FakeCalls
        {
            TtsFirstByteDelay = TimeSpan.FromMilliseconds(1_600),
            TtsBody = _ => audio.Reader.AsStream(),
            Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(acknowledgment
                ? new(null) { Acknowledgment = sentence }
                : new(sentence))
        };
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, config =>
        {
            config["conversationEnabled"] = true;
            config["conversationProvider"] = "codex";
            config["conversationModel"] = "test-fast";
        });
        try
        {
            var wav = FakeCalls.ToneWav(400, 24_000);
            int split = (wav.Length + 44) / 2;
            await audio.Writer.WriteAsync(wav.AsMemory(0, split));
            peer.Say();
            Assert.True(await UntilAsync(() => peer.FramesPlayed > 0, timeoutMs: 5_000),
                "The first PCM must play within the startup window.");

            if (!stalls)
            {
                // First PCM took 1.6 s. The next chunk arrives after the original 3 s deadline,
                // with only 1.7 s of silence between chunks.
                await Task.Delay(1_700);
                await audio.Writer.WriteAsync(wav.AsMemory(split));
                await audio.Writer.CompleteAsync();
            }

            var output = await log.WaitAsync(e => e.Type is "session.output_transcript.delta" or "session.output_transcript.ended", 7_000);
            if (stalls)
            {
                Assert.Equal("session.output_transcript.ended", output.Type);
                Assert.Equal("error", output.TranscriptReason);
                await log.WaitAsync(e => e.Type == "session.notice" && e.ErrorCode == "tts_failed");
            }
            else
            {
                Assert.Equal("session.output_transcript.delta", output.Type);
                Assert.True(output.TranscriptFinal);
                Assert.Equal(sentence, output.Delta?.Trim());
                Assert.Equal(acknowledgment ? "acknowledgment" : null, output.TranscriptReason);
            }
            Assert.Equal(acknowledgment ? 1 : 0, log.Of("session.delegation.created").Length);
        }
        finally
        {
            await audio.Writer.CompleteAsync();
            await provider.CloseVoiceSessionAsync(id, default);
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Result_hands_off_at_the_actual_first_transmit_frame(bool transmitFirst)
    {
        var calls = new FakeCalls { TtsDurationMs = 300 };
        const string answer = "Short answer.";
        calls.Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new(null) { Acknowledgment = "I’ll check what you asked." });
        calls.TtsBody = inv => new MemoryStream(FakeCalls.ToneWav(
            (string)inv.Parameters["text"]! == answer ? 100 : 300, PlaybackBuffer.SampleRate));
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c =>
        {
            c["conversationEnabled"] = true;
            c["conversationProvider"] = "codex";
            c["conversationModel"] = "test-fast";
        });
        using var releaseFrame = new ManualResetEventSlim();
        Task<bool>? firstFrame = null;
        try
        {
            peer.Say();
            var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
            const int cueFrames = 15;
            var frame = new short[PlaybackBuffer.FrameSamples];
            // The streaming resampler keeps one look-ahead sample at the end.
            int cueSamples = cueFrames * frame.Length - 1;
            Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples == cueSamples));
            if (transmitFirst)
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Stop Take immediately after it claims the first PCM, before its item callbacks run.
                peer.Playback.PlaybackStarted = () =>
                {
                    entered.TrySetResult();
                    releaseFrame.Wait(TimeSpan.FromSeconds(10));
                };
                firstFrame = Task.Run(() => peer.TakeFrame(frame));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }

            await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", answer), default);
            await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", answer), default);
            Assert.True(await UntilAsync(() => calls.SpokenTexts.Contains(answer)));
            if (transmitFirst)
            {
                // TTS begins in parallel. Only the remainder of the cue belongs in the buffer.
                Assert.Equal(cueSamples - frame.Length, peer.Playback.QueuedSamples);
                peer.Playback.PlaybackStarted = null;
                releaseFrame.Set();
                Assert.True(await firstFrame!);
                for (int i = 1; i < cueFrames; i++) Assert.True(peer.TakeFrame(frame));
            }

            Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples == 5 * frame.Length - 1));
            Assert.DoesNotContain(log.Of("session.output_transcript.delta"), part => part.TranscriptReason is null);
            for (int i = 0; i < 5; i++) Assert.True(peer.TakeFrame(frame));
            var caption = await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.TranscriptReason is null);
            Assert.Equal(answer + " ", caption.Delta);
            Assert.Equal(d, caption.DelegationId);
            Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.StaleUpdatesIgnored == 1));
            Assert.Single(calls.SpokenTexts, text => text == answer);
            Assert.Equal((transmitFirst ? cueFrames : 0) + 5, peer.FramesPlayed);
            Assert.Equal(0, peer.Playback.QueuedSamples);
        }
        finally
        {
            releaseFrame.Set();
            if (firstFrame is not null) await firstFrame;
            await provider.CloseVoiceSessionAsync(id, default);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task Only_the_last_delegation_is_read()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d1 = (await log.WaitForType("session.delegation.created")).DelegationId!;
        peer.Say();
        await log.WaitAsync(e => e.Type == "session.delegation.created" && e.DelegationId != d1);
        var d2 = log.Of("session.delegation.created")[1].DelegationId!;

        await provider.SendDelegationUpdateAsync(id, d1, Update("old", "commentary", "Réponse de la première demande."), default);
        await provider.SendDelegationUpdateAsync(id, d2, Update("new", "commentary", "Réponse de la dernière demande."), default);
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta");
        await Task.Delay(200);

        Assert.DoesNotContain(calls.SpokenTexts, t => t.Contains("première"));
        Assert.Contains(calls.SpokenTexts, t => t.Contains("dernière"));
        Assert.Equal(["old", "new"], log.Of("session.delegation.update.accepted").Select(e => e.ClientEventId)); // both acknowledged
        Assert.Equal(1, provider.MetricsOf(id)!.StaleUpdatesIgnored);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Too_many_delegations_a_minute_are_refused_with_a_visual_notice()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["maxDelegationsPerMinute"] = 2);
        peer.Say();
        await log.WaitForType("session.delegation.created");
        peer.Say();
        await log.WaitAsync(e => e.Type == "session.delegation.created" && e != log.Of("session.delegation.created")[0]);
        peer.Say();

        Assert.Equal("rate_limited", (await log.WaitForType("session.notice")).ErrorCode);
        Assert.Empty(calls.TtsCalls);
        Assert.Equal(2, log.Of("session.delegation.created").Length);
        Assert.Equal(1, provider.MetricsOf(id)!.RateLimited);
        Assert.Equal(2, calls.SttCalls.Count); // the refused turn was not even transcribed
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Failed_and_thinking_do_not_synthesize_dialogue()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;

        await provider.SendDelegationUpdateAsync(id, d, Update("t1", "thinking", "Looking at the repository (dynamic English)"), default);
        await provider.SendDelegationUpdateAsync(id, d, Update("f1", "failed", "NullReferenceException at line 12"), default);
        var notice = await log.WaitForType("session.notice");
        Assert.Equal("work_failed", notice.ErrorCode);
        Assert.Empty(calls.TtsCalls);
        Assert.Empty(log.Of("session.output_transcript.delta"));
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Code_and_tables_of_a_reply_are_never_sent_to_the_tts()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary",
            "Voici le résultat :\n\n```csharp\nvar secret = Foo();\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\nVoir https://example.org/x pour la suite 🎉"), default);
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("suite"));

        var said = string.Join(" ", calls.SpokenTexts);
        Assert.DoesNotContain("secret", said);
        Assert.DoesNotContain("example.org", said);
        Assert.DoesNotContain("🎉", said);

        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_ghost_of_the_stt_is_not_delegated()
    {
        var calls = new FakeCalls { SttDefaultText = "Sous-titrage ST' 501" }; var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        Assert.True(await UntilAsync(() => calls.SttCalls.Count == 1));
        await Task.Delay(200);
        Assert.DoesNotContain("session.delegation.created", log.Types);
        Assert.DoesNotContain("session.input_transcript.delta", log.Types);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Slow_work_gets_a_visual_status_and_the_late_reply_is_spoken()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["novaTimeoutMs"] = 1_000);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;

        Assert.Equal("taking_longer", (await log.WaitForType("session.notice")).ErrorCode);
        Assert.Empty(calls.TtsCalls);
        Assert.DoesNotContain("session.closed", log.Types); // the session stays open

        await provider.SendDelegationUpdateAsync(id, d, Update("late", "commentary", "Finalement voici la réponse."), default);
        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("Finalement"));
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Continuous_speech_gets_replaceable_browser_text_before_one_endpoint_commit()
    {
        var calls = new FakeCalls { SttDefaultText = "What have you done" };
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["sttProvider"] = "stt-local");
        JsonElement[] Events(string type) => peer.Sent.Select(json => JsonSerializer.Deserialize<JsonElement>(json))
            .Where(evt => evt.GetProperty("type").GetString() == type).ToArray();
        try
        {
            peer.Voice(1_400);
            Assert.True(await UntilAsync(() => calls.SttCalls.Count > 0));
            peer.Voice(800);
            Assert.True(await UntilAsync(() => Events("session.input_transcript.preview").Length == 1));
            Assert.Empty(log.Of("session.input_transcript.delta"));
            Assert.Empty(log.Of("session.input_transcript.preview"));
            Assert.Empty(Events("session.input_transcript.committed"));
            calls.SttDefaultText = "What have you done today?";
            // The long voiced interval exercises the provisional path without a phrase pause.
            peer.Voice(700);
            Assert.True(await UntilAsync(() => calls.SttCalls.Count >= 2));
            peer.Voice(300);
            var before = Events("session.input_transcript.preview");
            Assert.True(before.Length >= 1);
            peer.Silence(500);
            var delegated = await log.WaitForType("session.delegation.created");
            var committed = Assert.Single(Events("session.input_transcript.committed"));
            Assert.Equal(delegated.UtteranceId, committed.GetProperty("utterance_id").GetString());
            Assert.All(before, evt => Assert.Equal(delegated.UtteranceId, evt.GetProperty("utterance_id").GetString()));
            Assert.Equal("What have you done today?", Assert.Single(log.Of("session.input_transcript.delta")).Delta);
            Assert.Single(log.Of("session.delegation.created"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 10_000)]
    public async Task Rolling_preview_recognizes_only_the_audio_after_a_usable_quiet_prefix()
    {
        var calls = new FakeCalls { SttDefaultText = "First phrase" };
        var speech = new SpeechCapabilities(calls, new FakeAuthorization(),
            new VoicePipelineSettings { SttProvider = "stt-local" }, "tts-test", "voice");
        var detector = new TurnDetector();
        var tone = Enumerable.Repeat((short)6000, TurnDetector.FrameSamples).ToArray();
        for (int i = 0; i < 30; i++) detector.Feed(tone);
        for (int i = 0; i < 16; i++) detector.Feed(new short[TurnDetector.FrameSamples]);
        var prefix = Assert.IsType<SttPrefix>(speech.StartQuietPrefix(detector, null, default));
        Assert.True((await prefix.Recognition).Ok);

        calls.SttDefaultText = "Second phrase";
        for (int i = 0; i < 40; i++) detector.Feed(tone);
        var preview = Assert.IsType<SttPreview>(speech.StartPreview(detector, prefix, default));
        var outcome = await preview.Recognition;
        Assert.True(outcome.Ok);
        Assert.Equal("First phrase Second phrase", SpeechCapabilities.PreviewText(preview.Prefix, outcome.Segments));
        var wav = Convert.FromBase64String((string)calls.SttCalls[1].Parameters["audio_base64"]!);
        Assert.Equal((preview.EndSample - prefix.EndSample) * sizeof(short) + 44, wav.Length);
        // Only the provisional text takes the recognizer's fast pass: the prefix is part of the final transcript.
        Assert.False(calls.SttCalls[0].Parameters.ContainsKey("preview"));
        Assert.Equal(true, calls.SttCalls[1].Parameters["preview"]);
    }

    [Fact(Timeout = 10_000)]
    public async Task Final_transcription_can_show_an_inflight_prefix_before_its_tail_finishes()
    {
        var prefixResult = new TaskCompletionSource<SttOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = new TaskCompletionSource<(int Samples, string Text)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tailGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls { SttDefaultText = "Second phrase", BeforeStt = (_, ct) => tailGate.Task.WaitAsync(ct) };
        var speech = new SpeechCapabilities(calls, new FakeAuthorization(),
            new VoicePipelineSettings { SttProvider = "stt-local" }, "tts-test", "voice");
        var prefix = new SttPrefix(1600, prefixResult.Task, null);
        var final = speech.TranscribeAsync(new short[3200], prefix, default, (samples, text) => shown.TrySetResult((samples, text)));

        prefixResult.SetResult(new SttOutcome([("First phrase", 0.05)], null));
        try
        {
            Assert.Equal((1600, "First phrase"), await shown.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(final.IsCompleted);
        }
        finally { tailGate.TrySetResult(); }

        var outcome = await final;
        Assert.Equal("First phrase Second phrase", GhostFilter.Filter(outcome.Segments!).Text);
        Assert.Single(calls.SttCalls);
    }

    [Fact]
    public async Task A_short_open_turn_gets_a_preview_before_silence_and_commits_once()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var recognitionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecognition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previewSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls
        {
            SttDefaultText = "Good morning",
            BeforeStt = (_, ct) =>
            {
                recognitionStarted.TrySetResult();
                return releaseRecognition.Task.WaitAsync(ct);
            },
        };
        using var peer = new FakePeer();
        peer.OnTextSent = json =>
        {
            if (JsonSerializer.Deserialize<JsonElement>(json).GetProperty("type").GetString() == "session.input_transcript.preview")
                previewSent.TrySetResult();
        };
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["sttProvider"] = "stt-local", ct: deadline.Token);
        JsonElement[] Events(string type) => peer.Sent.Select(json => JsonSerializer.Deserialize<JsonElement>(json))
            .Where(evt => evt.GetProperty("type").GetString() == type).ToArray();
        try
        {
            peer.Voice(680);
            await recognitionStarted.Task.WaitAsync(deadline.Token);
            releaseRecognition.TrySetResult();
            // Recognition may finish between frames. Keep the turn open until the browser actually sees it.
            while (!previewSent.Task.IsCompleted)
            {
                deadline.Token.ThrowIfCancellationRequested();
                peer.Voice(20);
                await Task.WhenAny(previewSent.Task, Task.Delay(20, deadline.Token));
            }
            Assert.Single(Events("session.input_transcript.preview"));
            Assert.Empty(Events("session.input_transcript.committed"));
            Assert.Empty(log.Of("session.input_transcript.preview"));
            Assert.Empty(log.Of("session.delegation.created"));

            calls.SttDefaultText = "Good morning, Nova.";
            peer.Silence(500);
            var delegated = await log.WaitAsync(e => e.Type == "session.delegation.created", deadline.Token);
            var preview = Assert.Single(Events("session.input_transcript.preview"));
            var final = Assert.Single(Events("session.input_transcript.committed"));
            Assert.Equal(delegated.UtteranceId, preview.GetProperty("utterance_id").GetString());
            Assert.Equal(delegated.UtteranceId, final.GetProperty("utterance_id").GetString());
            Assert.Equal("Good morning, Nova.", final.GetProperty("delta").GetString());
            Assert.Single(log.Of("session.input_transcript.delta"));
            Assert.Single(log.Of("session.delegation.created"));
        }
        finally
        {
            releaseRecognition.TrySetResult();
            await provider.CloseVoiceSessionAsync(id, default);
        }
    }

    // ---- barge-in and half-duplex ----

    [Fact(Timeout = 30_000)]
    public async Task Half_duplex_keeps_listening_while_an_answer_is_preparing()
    {
        var calls = new FakeCalls();
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        try
        {
            peer.Say();
            var first = (await log.WaitForType("session.delegation.created")).DelegationId!;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            calls.TtsGate = gate.Task;
            const string answer = "A held answer.";
            await provider.SendDelegationUpdateAsync(id, first, Update("held", "commentary", answer), default);
            Assert.True(await UntilAsync(() => calls.SpokenTexts.Contains(answer)));
            Assert.Equal(0, peer.Playback.PlayedSamples);

            peer.Say();
            await log.WaitAsync(e => e.Type == "session.delegation.created" && e.DelegationId != first);
            gate.SetResult();
            Assert.Empty(log.Of("session.output_transcript.delta"));
            Assert.Equal(0, peer.Playback.PlayedSamples);
        }
        finally
        {
            await provider.CloseVoiceSessionAsync(id, default);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task Voice_over_the_voice_cuts_it_in_full_duplex_and_the_cut_sentence_is_not_reported_as_said()
    {
        var calls = new FakeCalls { TtsDurationMs = 3000 }; var peer = new FakePeer(TimeSpan.FromMilliseconds(20)); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["fullDuplex"] = true);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Une réponse assez longue à dire."), default);
        Assert.True(await UntilAsync(() => peer.FramesPlayed >= 5 && peer.Playback.QueuedSamples > 0));

        peer.Voice(400);
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.Interrupts == 1), "the voice was cut");
        Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples == 0));
        Assert.Equal(d, (await log.WaitForType("session.delegation.cancelled")).DelegationId);
        var cut = Assert.Single(peer.Sent.Select(json => JsonSerializer.Deserialize<JsonElement>(json)),
            e => e.GetProperty("type").GetString() == "session.output_transcript.ended"
                && e.GetProperty("caption_reason").GetString() == "barge_in");
        Assert.Equal(d, cut.GetProperty("delegation_id").GetString());
        Assert.StartsWith("output_", cut.GetProperty("caption_id").GetString());
        const string late = "Cette réponse est arrivée trop tard.";
        await provider.SendDelegationUpdateAsync(id, d, Update("late", "commentary", late), default);
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.StaleUpdatesIgnored == 1));
        Assert.DoesNotContain(late, calls.SpokenTexts);
        peer.Voice(600);   // the user goes on talking: still one cut, not one per frame
        peer.Silence(400); // what the user said becomes the next turn
        await log.WaitAsync(e => e.Type == "session.delegation.created" && e.DelegationId != d);

        Assert.Equal(1, provider.MetricsOf(id)!.Interrupts);
        Assert.Empty(log.Of("session.output_transcript.delta"));
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task Half_duplex_the_default_does_not_listen_while_it_speaks()
    {
        var calls = new FakeCalls { TtsDurationMs = 3000 }; var peer = new FakePeer(TimeSpan.FromMilliseconds(20)); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Une réponse assez longue à dire."), default);
        Assert.True(await UntilAsync(() => peer.FramesPlayed >= 5 && peer.Playback.QueuedSamples > 0));

        peer.Voice(400);   // echo of the speaker, or the user: ignored either way
        peer.Silence(400);
        await Task.Delay(200);

        Assert.Equal(0, provider.MetricsOf(id)!.Interrupts);
        Assert.Single(calls.SttCalls);
        Assert.Single(log.Of("session.delegation.created"));
        Assert.True(peer.Playback.QueuedSamples > 0 || peer.FramesPlayed > 5);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_spoken_backend_update_waits_for_the_voice_to_be_quiet_and_a_context_one_is_not_spoken()
    {
        var calls = new FakeCalls { TtsDurationMs = 1200 }; var peer = new FakePeer(TimeSpan.FromMilliseconds(20)); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        Assert.True(provider.SupportsBackendUpdates);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Première réponse du fil."), default);
        Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0));

        await provider.SendBackendUpdateAsync(id, new VoiceBackendUpdate("b1", "u1", VoiceBackendUpdateModes.Speak, "Un message arrivé entre-temps."), default);
        await provider.SendBackendUpdateAsync(id, new VoiceBackendUpdate("b2", "u2", VoiceBackendUpdateModes.Context, "Une note de contexte."), default);
        await Task.Delay(300);
        Assert.DoesNotContain(calls.SpokenTexts, t => t.Contains("entre-temps")); // held while the voice speaks

        await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("entre-temps"), 8000);
        Assert.DoesNotContain(calls.SpokenTexts, t => t.Contains("contexte"));
        Assert.Equal(["c1", "b1", "b2"], log.Of("session.delegation.update.accepted").Select(e => e.ClientEventId));
        await provider.CloseVoiceSessionAsync(id, default);
    }

    // ---- closing ----

    [Fact(Timeout = 30_000)]
    public async Task Closing_twice_or_at_the_same_time_closes_once()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        int before = provider.LiveSessions;

        await Task.WhenAll(provider.CloseVoiceSessionAsync(id, default), provider.CloseVoiceSessionAsync(id, default));
        await provider.CloseVoiceSessionAsync(id, default);
        await provider.CloseVoiceSessionAsync("unknown", default); // not an error

        Assert.Single(log.Of("session.closed"));
        Assert.Equal(1, peer.DisposeCount);
        Assert.Contains(peer.Sent, s => s.Contains("\"type\":\"session.closed\"")); // the browser is told too
        Assert.True(await UntilAsync(() => provider.LiveSessions == before - 1));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => provider.SendDelegationUpdateAsync(id, "d", Update("x", "commentary", "Salut."), default));
    }

    [Fact(Timeout = 30_000)]
    public async Task A_lost_connection_ends_the_session_with_an_error_event_then_session_closed()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.OnFailed!("peer_failed");

        await log.WaitForType("session.closed");
        Assert.Equal(["session.started", "error", "session.closed"], log.Types);
        Assert.Equal("peer_failed", log.Of("error")[0].ErrorCode);
        Assert.True(await UntilAsync(() => peer.DisposeCount == 1));
        await provider.CloseVoiceSessionAsync(id, default); // still fine
        Assert.Equal(1, peer.DisposeCount);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_browser_that_never_opens_the_data_channel_is_given_up_on()
    {
        var calls = new FakeCalls(); var peer = new FakePeer { OpenOnNegotiate = false }; var log = new EventLog();
        var provider = VoicePipelineTestKit.NewProvider(Config(c => c["connectTimeoutMs"] = 300), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        await provider.CreateVoiceSessionAsync(Request(), log.Sink, default);

        await log.WaitForType("session.closed");
        Assert.Equal("connect_timeout", log.Of("error")[0].ErrorCode);
        Assert.DoesNotContain("session.started", log.Types);
    }

    [Fact(Timeout = 30_000)]
    public async Task An_open_call_is_not_ended_by_the_connect_timeout_or_an_old_duration_setting()
    {
        var peer = new FakePeer(); var log = new EventLog();
        var provider = VoicePipelineTestKit.NewProvider(Config(c =>
        {
            c["connectTimeoutMs"] = 200;
            c["maxSessionMinutes"] = 1; // a removed setting: a stored config may still carry it
        }), _ => { }, new FakeCalls(), _ => peer);
        await provider.StartAsync();
        var id = (await provider.CreateVoiceSessionAsync(Request(), log.Sink, default)).ProviderSessionId;
        await log.WaitForType("session.started");

        await Task.Delay(600);

        Assert.Equal(["session.started"], log.Types);
        Assert.Equal(0, peer.DisposeCount);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    // ---- the speech capabilities fail ----

    [Theory(Timeout = 30_000)]
    [InlineData("provider_not_found")]       // STT absent or misnamed
    [InlineData("session_not_authorized")]   // the session's token refused
    public async Task A_stt_that_can_never_work_ends_the_session_with_an_error(string code)
    {
        var calls = new FakeCalls { SttError = code }; var peer = new FakePeer(); var log = new EventLog();
        var (provider, _) = await OpenAsync(calls, peer, log);
        peer.Say();

        await log.WaitForType("session.closed");
        var error = log.Of("error").Single();
        Assert.Equal("stt_unavailable", error.ErrorCode);
        Assert.Contains(code, error.ErrorMessage);
        Assert.DoesNotContain("session.delegation.created", log.Types);
        Assert.True(log.Types.ToList().IndexOf("error") < log.Types.ToList().IndexOf("session.closed"));
        Assert.True(await UntilAsync(() => peer.DisposeCount == 1));
    }

    [Fact(Timeout = 30_000)]
    public async Task A_transient_stt_failure_is_visible_and_the_next_turn_works()
    {
        var calls = new FakeCalls { SttError = "backend_error" }; var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log);
        peer.Say();
        Assert.Equal("stt_failed", (await log.WaitForType("session.notice")).ErrorCode);
        Assert.Empty(calls.TtsCalls);
        Assert.DoesNotContain("error", log.Types);

        calls.SttError = null;
        await UntilAsync(() => peer.Playback.QueuedSamples == 0);
        peer.Say();
        await log.WaitForType("session.delegation.created");
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_tts_that_keeps_failing_ends_the_session_but_one_failure_does_not()
    {
        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["fatalFailureStreak"] = 2);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        calls.TtsError = "backend_unavailable";

        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Première réponse."), default);
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.SpeechFailures == 1));
        Assert.DoesNotContain("error", log.Types); // one failure: logged, the answer is still in the chat

        await provider.SendDelegationUpdateAsync(id, d, Update("c2", "commentary", "Seconde réponse."), default);
        await log.WaitForType("session.closed");
        Assert.Equal("tts_unavailable", log.Of("error").Single().ErrorCode);
        Assert.Empty(log.Of("session.output_transcript.delta"));
    }

    [Fact(Timeout = 30_000)]
    public async Task Exceptions_of_the_speech_calls_stay_inside_the_provider()
    {
        var calls = new FakeCalls { SttThrows = true }; var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, c => c["fatalFailureStreak"] = 10);
        peer.Say();
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.TranscriptionFailures == 1));
        calls.SttThrows = false;
        calls.TtsThrows = true;
        await UntilAsync(() => peer.Playback.QueuedSamples == 0);
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("c1", "commentary", "Une réponse."), default);
        Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.SpeechFailures >= 1));
        Assert.DoesNotContain("session.closed", log.Types);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    // ---- creating a session ----

    [Fact(Timeout = 30_000)]
    public async Task An_unusable_offer_fails_the_creation_and_releases_the_slot()
    {
        var calls = new FakeCalls(); var peer = new FakePeer { Negotiate = _ => throw new ArgumentException("the SDP offer was refused") };
        var provider = VoicePipelineTestKit.NewProvider(Config(), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        int before = provider.LiveSessions;

        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default));
        Assert.Equal(before, provider.LiveSessions);
        Assert.Equal(1, peer.DisposeCount);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateVoiceSessionAsync(Request(offer: " "), new EventLog().Sink, default));
    }

    [Fact(Timeout = 30_000)]
    public async Task The_creation_needs_the_providers_authorization_and_a_host_with_speech()
    {
        var provider = VoicePipelineTestKit.NewProvider(Config(), _ => { }, new FakeCalls(), _ => new FakePeer());
        await provider.StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CreateVoiceSessionAsync(
            Request() with { CallAuthorization = null }, new EventLog().Sink, default));

        var noHost = VoicePipelineTestKit.NewProvider(Config(), _ => { }, null, _ => new FakePeer());
        await noHost.StartAsync();
        Assert.Equal(BackendStatus.Error, await noHost.GetStatusAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => noHost.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default));
    }

    [Fact(Timeout = 30_000)]
    public async Task The_speech_providers_have_no_default_and_the_voice_key_may_not_pick_another_tts_provider()
    {
        var bare = VoicePipelineTestKit.NewProvider(new() { Type = "VoicePipeline" }, _ => { }, new FakeCalls(), _ => new FakePeer());
        await bare.StartAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => bare.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default));
        Assert.Contains("sttProvider", ex.Message);
        Assert.Equal(BackendStatus.Error, await bare.GetStatusAsync());
        Assert.Contains("sttProvider", bare.StatusDetail);

        var configured = VoicePipelineSettings.From(Config());
        Assert.Equal(("tts-test", "Ryan"), VoicePipelineProvider.ParseVoice("tts-test/Ryan", configured));
        Assert.Equal(("tts-test", "Ryan"), VoicePipelineProvider.ParseVoice("Ryan", configured));
        Assert.Equal(("tts-test", "Serena"), VoicePipelineProvider.ParseVoice("", configured));
        // The voice key is the client's data: it can not choose a provider that is not configured.
        Assert.Throws<ArgumentException>(() => VoicePipelineProvider.ParseVoice("tts-other/Ryan", configured));
        Assert.Throws<ArgumentException>(() => VoicePipelineProvider.ParseVoice("elevenlabs/Rachel", configured));
        var listed = VoicePipelineSettings.From(Config(c => c["ttsProviders"] = "tts-b, tts-c"));
        Assert.Equal(("tts-c", "Ryan"), VoicePipelineProvider.ParseVoice("tts-c/Ryan", listed));
        Assert.Throws<ArgumentException>(() => VoicePipelineProvider.ParseVoice("tts-d/Ryan", listed));

        var refused = new EventLog();
        var provider0 = VoicePipelineTestKit.NewProvider(Config(), _ => { }, new FakeCalls(), _ => new FakePeer());
        await provider0.StartAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => provider0.CreateVoiceSessionAsync(Request(voice: "tts-other/Ryan"), refused.Sink, default));
        Assert.Equal(0, provider0.LiveSessions);

        var calls = new FakeCalls(); var peer = new FakePeer(); var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, voice: "tts-test/Ryan");
        peer.Say();
        var d = (await log.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(id, d, Update("voice", "commentary", "The selected voice."), default);
        await log.WaitForType("session.output_transcript.delta");
        Assert.Equal("tts-test", calls.TtsCalls[0].ProviderName);
        Assert.Equal("Ryan", calls.TtsCalls[0].Parameters["voice"]);
        await provider.CloseVoiceSessionAsync(id, default);
    }

    [Fact(Timeout = 30_000)]
    public async Task The_number_of_sessions_is_capped()
    {
        var calls = new FakeCalls();
        var peers = new Queue<FakePeer>(new[] { new FakePeer(), new FakePeer(), new FakePeer() });
        var provider = VoicePipelineTestKit.NewProvider(Config(c => c["maxSessions"] = 2), _ => { }, calls, _ => peers.Dequeue());
        await provider.StartAsync();
        int before = provider.LiveSessions;
        var a = await provider.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default);
        var b = await provider.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default);

        // The cap counts the whole process: another test's session must not make this one flaky.
        if (before == 0)
        {
            await Assert.ThrowsAsync<VoicePipelineBusyException>(() => provider.CreateVoiceSessionAsync(Request(), new EventLog().Sink, default));
            Assert.Equal(2, provider.LiveSessions);
        }
        await provider.CloseVoiceSessionAsync(a.ProviderSessionId, default);
        await provider.CloseVoiceSessionAsync(b.ProviderSessionId, default);
        Assert.True(await UntilAsync(() => provider.LiveSessions == before));
    }

    // ---- two sessions at once ----

    [Fact(Timeout = 30_000)]
    public async Task One_session_closes_while_the_other_is_speaking_and_the_other_is_not_disturbed()
    {
        var authA = new FakeAuthorization(); var authB = new FakeAuthorization();
        var calls = new FakeCalls();
        // A's synthesis never finishes (it is in flight when A closes); B's lasts 1.5 s of real-time playback.
        calls.TtsBody = inv => ReferenceEquals(inv.Authorization, authA) ? new BlockedStream() : new MemoryStream(FakeCalls.ToneWav(1500, 24000));
        var peerA = new FakePeer(TimeSpan.FromMilliseconds(20)); var peerB = new FakePeer(TimeSpan.FromMilliseconds(20));
        var peers = new Queue<FakePeer>(new[] { peerA, peerB });
        var problems = new List<string>();
        var provider = VoicePipelineTestKit.NewProvider(Config(), m => { lock (problems) problems.Add(m); }, calls, _ => peers.Dequeue());
        await provider.StartAsync();
        var logA = new EventLog(); var logB = new EventLog();
        var a = await provider.CreateVoiceSessionAsync(Request() with { CallAuthorization = authA }, logA.Sink, default);
        var b = await provider.CreateVoiceSessionAsync(Request() with { CallAuthorization = authB }, logB.Sink, default);
        await logA.WaitForType("session.started"); await logB.WaitForType("session.started");

        peerA.Say(); peerB.Say();
        var dA = (await logA.WaitForType("session.delegation.created")).DelegationId!;
        var dB = (await logB.WaitForType("session.delegation.created")).DelegationId!;
        await provider.SendDelegationUpdateAsync(a.ProviderSessionId, dA, Update("a1", "commentary", "Réponse pour la session A."), default);
        await provider.SendDelegationUpdateAsync(b.ProviderSessionId, dB, Update("b1", "commentary", "Réponse pour la session B."), default);
        Assert.True(await UntilAsync(() => peerB.Playback.QueuedSamples > 0), "B is speaking");
        long playedBefore = peerB.FramesPlayed;

        await provider.CloseVoiceSessionAsync(a.ProviderSessionId, default); // A closes while B talks

        Assert.Single(logA.Of("session.closed"));
        Assert.Equal(1, peerA.DisposeCount);
        Assert.True(await UntilAsync(() => calls.TtsCancelled >= 1), "A's synthesis in flight was cut");
        Assert.DoesNotContain("session.closed", logB.Types);
        Assert.Equal(0, peerB.DisposeCount);

        await logB.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.Contains("session B"), 8000);
        Assert.True(peerB.FramesPlayed > playedBefore + 10, "B kept playing after A closed");
        Assert.Empty(logA.Of("session.output_transcript.delta"));
        Assert.DoesNotContain(logB.Types, t => t == "error");
        lock (problems) Assert.DoesNotContain(problems, m => m.Contains("caught") || m.Contains("failed"));

        await provider.CloseVoiceSessionAsync(b.ProviderSessionId, default);
        Assert.Single(logB.Of("session.closed"));
    }

    private sealed class BlockedStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
