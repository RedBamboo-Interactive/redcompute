using System.Text.Json;
using RedCompute.App.Services;
using RedCompute.Plugin.VoicePipeline.Audio;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

[Collection("VoicePipeline")]
public sealed class VoicePipelineConversationTests
{
    private static void Enable(Dictionary<string, object?> options)
    {
        options["conversationEnabled"] = true;
        options["conversationProvider"] = "fixture";
        options["conversationModel"] = "fixture-model";
        options["conversationTimeoutMs"] = 150;
        options["fullDuplex"] = true;
    }

    [Theory(Timeout = 30_000)]
    [InlineData("__LEAF_DELEGATE__\nI’ll check those two calendars.", true, true)]
    [InlineData("__LEAF_DELEGATE__\nI’ll check. Give me a moment.", true, false)]
    [InlineData("__LEAF_DELEGATE__", true, false)]
    [InlineData(null, false, false)]
    public async Task Handoff_diagnostics_trace_the_parsed_model_decision_and_queue_without_content(
        string? modelOutput, bool hasDecision, bool hasUsableCue)
    {
        const string acknowledgment = "I’ll check those two calendars.";
        const string answer = "The first calendar is clearer.";
        var calls = new FakeCalls
        {
            SttDefaultText = "Compare those two calendars.",
            Decide = (_, _) => Task.FromResult(CapabilityInvoker.ReadCodexVoiceDecision(modelOutput)),
        };
        var stages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var provider = NewProvider(Config(Enable), stages.Enqueue, calls, _ => peer);
        await provider.StartAsync();
        var response = await provider.CreateVoiceSessionAsync(Request(), log.Sink, default);
        var id = response.ProviderSessionId;
        await log.WaitForType("session.started");
        try
        {
            peer.Say();
            var delegation = await log.WaitForType("session.delegation.created");
            string cueStage = hasUsableCue ? "acknowledgment_usable" : "acknowledgment_unavailable";
            Assert.True(await UntilAsync(() => stages.Any(line => line.Contains($"stage={cueStage} "))));
            string cue = Assert.Single(stages, line => line.Contains($"stage={cueStage} "));
            Assert.Contains($"utteranceId={delegation.UtteranceId} ", cue);
            Assert.EndsWith($"delegationId={delegation.DelegationId}", cue);
            string model = Assert.Single(stages, line => line.Contains("stage=model_delegate "));
            Assert.Contains($"utteranceId={delegation.UtteranceId} ", model);
            Assert.Equal(!hasDecision, stages.Any(line => line.Contains("stage=model_decision_unavailable ")));

            if (hasUsableCue)
            {
                await DrainItemAsync(peer, log, acknowledgment);
                var caption = Assert.Single(log.Of("session.output_transcript.delta"));
                string admission = Assert.Single(stages, line => line.Contains("stage=acknowledgment_queue_admitted "));
                Assert.Contains($"utteranceId={delegation.UtteranceId} speechId={caption.SpeechId} ", admission);
                Assert.EndsWith($"delegationId={delegation.DelegationId}", admission);
                Assert.DoesNotContain(stages, line => line.Contains("stage=result_ready "));
            }
            else
            {
                Assert.DoesNotContain(stages, line => line.Contains("stage=acknowledgment_queue_admitted "));
                Assert.True(await UntilAsync(() =>
                    stages.Any(line => line.Contains("stage=acknowledgment_queue_skipped "))));
                string skipped = Assert.Single(stages, line => line.Contains("stage=acknowledgment_queue_skipped "));
                Assert.Contains($"utteranceId={delegation.UtteranceId} ", skipped);
                Assert.EndsWith($"delegationId={delegation.DelegationId}", skipped);
                Assert.Empty(calls.SpokenTexts);
            }

            await provider.SendDelegationUpdateAsync(id, delegation.DelegationId!,
                Update("result", "commentary", answer), default);
            await DrainItemAsync(peer, log, answer);
            Assert.Single(log.Of("session.output_transcript.delta"), part => part.TranscriptReason is null);
            Assert.DoesNotContain(stages, line => line.Contains(calls.SttDefaultText)
                || line.Contains(acknowledgment) || line.Contains(answer) || line.Contains("__LEAF_DELEGATE__"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Work_classification_can_outlast_the_spoken_reply_budget()
    {
        var calls = new FakeCalls { SttDefaultText = "Check the current build." };
        calls.Compose = async (system, _, ct) =>
        {
            if (!system.StartsWith("Classify only", StringComparison.Ordinal))
                return new("I’ll check the current build.");
            await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
            return new("start 1");
        };
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable, parallelConversation: true);
        try
        {
            peer.Say();
            var work = await log.WaitForType("session.delegation.created");
            Assert.Equal("Check the current build.", work.Delta);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Parallel_work_starts_before_Luna_and_receives_scoped_updates_while_she_keeps_talking(bool accepted)
    {
        const string task = "Find the storage option.";
        const string first = "What's the main tradeoff?";
        const string second = "That makes sense.";
        const string scope = "Only check the VPS.";
        const string final = "The VPS has the smallest setup.";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls { SttDefaultText = task };
        calls.Decide = async (history, ct) =>
        {
            if (history[^1].Content == task) await release.Task.WaitAsync(ct);
            return new(history[^1].Content switch
            {
                task => "Storage is the thing to pin down.",
                first => "Setup time versus control.",
                second => "Exactly.",
                scope => "VPS only.",
                _ => "I hear you.",
            });
        };
        calls.Compose = (system, history, ct) =>
        {
            if (system.StartsWith("Speak as yourself using", StringComparison.Ordinal)) return calls.Decide(history, ct);
            var speech = system.StartsWith("Classify only", StringComparison.Ordinal)
                ? history[^1].Content switch { "1. " + task => "start 1", "1. " + scope => "steer 1", _ => "none" }
                : final;
            return Task.FromResult<VoiceConversationDecision?>(new(speech));
        };
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        // Luna's first decision is held until the test has seen the work start, and no response budget is what this test
        // is about: they run on a clock that never moves, so a loaded machine cannot end her decision (conversation_timeout)
        // or her first sentence's audio (direct_audio_fallback) before the test releases them, which left nothing to play.
        var (provider, id) = await OpenAsync(calls, peer, log, Enable, parallelConversation: true, time: new ManualClock());
        try
        {
            peer.Say();
            var work = await log.WaitForType("session.delegation.created", Ceiling);
            Assert.Empty(log.Of("session.output_transcript.delta"));
            Assert.Equal(task, work.Delta);
            var user = Assert.Single(log.Of("session.input_transcript.delta"));
            Assert.Equal(work.UtteranceId, user.UtteranceId);
            Assert.Null(user.DelegationId);
            release.SetResult();
            await DrainItemAsync(peer, log, "Storage is the thing to pin down.");

            calls.SttDefaultText = first;
            peer.Say();
            await DrainItemAsync(peer, log, "Setup time versus control.");
            calls.SttDefaultText = second;
            peer.Say();
            await DrainItemAsync(peer, log, "Exactly.");
            calls.SttDefaultText = scope;
            peer.Say();
            var steer = await log.WaitForType("session.delegation.steer", Ceiling);
            Assert.Equal(work.DelegationId, steer.DelegationId);
            Assert.Equal(scope, steer.Delta);
            await DrainItemAsync(peer, log, "VPS only.");
            Assert.Equal(4, log.Of("session.input_transcript.delta").Length);
            Assert.Single(log.Of("session.delegation.created"));

            await provider.SendDelegationUpdateAsync(id, work.DelegationId!,
                Update("scope", accepted ? "steered" : "steer_unavailable", steer.UtteranceId!), default);
            await provider.SendDelegationUpdateAsync(id, work.DelegationId!, Update("final", "commentary", final), default);
            if (accepted) await DrainItemAsync(peer, log, final);
            else
            {
                await log.WaitAsync(e => e.Type == "session.notice" && e.ErrorCode == "answer_in_chat", Ceiling);
                Assert.DoesNotContain(final, calls.SpokenTexts);
            }
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Confirming_audibility_plays_without_starting_either_model_path()
    {
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var calls = new FakeCalls
        {
            SttDefaultText = "Hello, can you hear me?",
            Compose = (_, _, _) => throw new InvalidOperationException("This input needs neither model call."),
        };
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            options["language"] = "en";
        }, parallelConversation: true);
        try
        {
            peer.Say();
            await DrainItemAsync(peer, log, "Yes, I hear you.");
            Assert.Single(log.Of("session.input_transcript.delta"));
            Assert.Empty(log.Of("session.delegation.created"));
            Assert.Empty(calls.Systems);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("Hello Nova, how are you?")]
    [InlineData("Hello Noval, how are you?")]
    public async Task Parallel_greeting_still_plays_when_the_speaking_model_returns_no_decision(string transcript)
    {
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var calls = new FakeCalls { SttDefaultText = transcript };
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            options["language"] = "en";
        }, parallelConversation: true);
        try
        {
            peer.Say();
            await DrainItemAsync(peer, log, "Hey, I'm here.");
            Assert.Single(log.Of("session.input_transcript.delta"));
            Assert.Empty(log.Of("session.delegation.created"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Direct_turn_has_its_own_identity_and_the_exact_result_waits_for_the_floor()
    {
        const string question = "Check my calendar.";
        const string greeting = "Hello there.";
        const string direct = "Hello, good to hear you.";
        const string answer = "Your calendar is clear.";
        var calls = new FakeCalls { SttDefaultText = question, TtsDurationMs = 200 };
        IReadOnlyList<VoiceHistoryMessage>? greetingContext = null;
        var decisionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDecision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        calls.Decide = async (history, ct) =>
        {
            if (history[^1].Content != greeting) return new(null);
            greetingContext = history;
            decisionStarted.SetResult();
            await releaseDecision.Task.WaitAsync(ct);
            return new(direct);
        };
        var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            options["conversationTimeoutMs"] = 3_000;
        });
        try
        {
            peer.Say();
            var task = await log.WaitForType("session.delegation.created");
            var first = Assert.Single(log.Of("session.input_transcript.delta"));
            Assert.Equal(task.UtteranceId, first.UtteranceId);
            Assert.Equal(task.DelegationId, first.DelegationId);

            await provider.SendBackendUpdateAsync(id, new("typed", "typed-1", VoiceBackendUpdateModes.Context, "A typed fixture note."), default);
            calls.SttDefaultText = greeting;
            peer.Say();
            await decisionStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Contains(greetingContext!, m => m.Content.Contains("A typed fixture note."));
            Assert.Contains(greetingContext!, m => m.Content == question);
            await provider.SendDelegationUpdateAsync(id, task.DelegationId!, Update("exact", "commentary", answer), default);
            Assert.True(await UntilAsync(() => log.Of("session.delegation.update.accepted").Any(e => e.ClientEventId == "exact")));
            Assert.DoesNotContain(answer, calls.SpokenTexts);
            releaseDecision.SetResult();

            var second = await log.WaitAsync(e => e.Type == "session.input_transcript.delta" && e.Delta == greeting);
            Assert.Null(second.DelegationId);
            Assert.NotEqual(first.UtteranceId, second.UtteranceId);
            await DrainItemAsync(peer, log, direct);
            await DrainItemAsync(peer, log, answer);

            var captions = log.Of("session.output_transcript.delta");
            Assert.Equal([direct + " ", answer + " "], captions.Select(c => c.Delta));
            Assert.Equal(second.UtteranceId, captions[0].UtteranceId);
            Assert.Null(captions[0].DelegationId);
            Assert.Equal(first.UtteranceId, captions[1].UtteranceId);
            Assert.Equal(task.DelegationId, captions[1].DelegationId);
            Assert.Empty(log.Of("session.delegation.cancelled"));
            Assert.Single(log.Of("session.delegation.created"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Warm_lane_speaks_directly_and_is_disposed_with_the_call()
    {
        var warm = new WarmFixture();
        var calls = new FakeCalls { SttDefaultText = "Hello Nova.", WarmModel = warm };
        var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable);
        try
        {
            peer.Say();
            await DrainItemAsync(peer, log, "Hi, good to hear you.");
            Assert.Equal(1, warm.Turns);
            Assert.Empty(log.Of("session.delegation.created"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }

        Assert.True(warm.Disposed);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direct_reply_plays_before_the_tts_tail_arrives(bool closeEarly)
    {
        const string direct = "Hello, good to hear you.";
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tailWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls
        {
            Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new(direct) { Emotion = VoiceEmotion.Happy }),
            TtsBody = invocation => (string)invocation.Parameters["text"]! == direct
                ? new DelayedTtsTail(FakeCalls.ToneWav(700, 24000), releaseTail.Task, tailWaiting) : null,
        };
        var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable);
        try
        {
            peer.Say();
            await tailWaiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples >= PlaybackBuffer.SampleRate / 4, 750));
            string[] Previews() => peer.Sent.Select(json => JsonSerializer.Deserialize<JsonElement>(json))
                .Where(evt => evt.GetProperty("type").GetString() == "session.output_transcript.preview")
                .Select(evt => evt.GetProperty("delta").GetString()!).ToArray();
            JsonElement[] FaceCues() => peer.Sent.Select(json => JsonSerializer.Deserialize<JsonElement>(json))
                .Where(evt => evt.GetProperty("type").GetString() == "session.avatar.cue").ToArray();
            Assert.Empty(Previews());
            Assert.Empty(FaceCues());
            var frame = new short[PlaybackBuffer.FrameSamples];
            Assert.True(peer.TakeFrame(frame));
            Assert.True(await UntilAsync(() => Previews().Length == 1));
            Assert.Equal("happy", Assert.Single(FaceCues()).GetProperty("emotion").GetString());
            Assert.Empty(log.Of("session.avatar.cue"));
            Assert.Equal("H", Assert.Single(Previews()));
            while (peer.TakeFrame(frame)) { }
            Assert.True(await UntilAsync(() => Previews().Length > 1));
            var inProgress = Previews();
            Assert.All(inProgress, preview => Assert.StartsWith(preview, direct));
            Assert.True(inProgress[^1].Length < direct.Length);
            Assert.Empty(log.Of("session.output_transcript.preview"));
            Assert.Empty(log.Of("session.output_transcript.delta"));
            Assert.Empty(log.Of("session.delegation.created"));

            if (closeEarly)
            {
                int cancelled = Volatile.Read(ref calls.TtsCancelled);
                await provider.CloseVoiceSessionAsync(id, default);
                Assert.True(await UntilAsync(() => Volatile.Read(ref calls.TtsCancelled) > cancelled));
                Assert.Empty(log.Of("session.output_transcript.delta"));
                Assert.Empty(log.Of("session.delegation.created"));
                return;
            }

            releaseTail.SetResult();
            await DrainItemAsync(peer, log, direct);
            var input = Assert.Single(log.Of("session.input_transcript.delta"));
            var caption = Assert.Single(log.Of("session.output_transcript.delta"));
            Assert.Equal(input.UtteranceId, caption.UtteranceId);
            Assert.Empty(log.Of("session.delegation.created"));
            Assert.Single(calls.SpokenTexts, text => text == direct);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    private sealed class DelayedTtsTail(byte[] body, Task release, TaskCompletionSource waiting) : MemoryStream(body)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            const int prefixBytes = 16_000;
            if (Position >= prefixBytes)
            {
                waiting.TrySetResult();
                await release.WaitAsync(cancellationToken);
                return await base.ReadAsync(buffer, cancellationToken);
            }
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, prefixBytes - (int)Position)], cancellationToken);
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("same", "First thought.", 1)]
    [InlineData("continued", "First thought. First thought.", 2)]
    [InlineData("retry", "The complete thought.", 2)]
    public async Task Local_recognition_starts_before_commit_and_finalizes_once(string test, string expected, int expectedRequests)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls();
        calls.BeforeStt = async (_, ct) =>
        {
            if (calls.SttCalls.Count == 1)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        };
        calls.SttText = _ => test == "retry"
            ? calls.SttCalls.Count == 1 ? "" : "The complete thought."
            : "First thought.";
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            options["sttProvider"] = "stt-local";
            options["silenceMs"] = 700;
        });
        try
        {
            // Exercise pause-triggered recognition below the rolling preview threshold.
            peer.Voice(400);
            peer.Silence(300);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(log.Of("session.input_transcript.delta"));
            Assert.Empty(log.Of("session.delegation.created"));

            release.SetResult();
            if (test == "continued") peer.Voice(600);
            peer.Silence(820);

            var delegated = await log.WaitForType("session.delegation.created");
            var transcript = Assert.Single(log.Of("session.input_transcript.delta"));
            Assert.Equal(expected, transcript.Delta);
            Assert.Equal(transcript.UtteranceId, delegated.UtteranceId);
            Assert.Equal(expectedRequests, calls.SttCalls.Count);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Starts_Sol_while_Luna_acknowledges_and_gives_the_answer_one_playback_owner(bool acknowledgmentAlreadyAudible)
    {
        const string request = "Compare the two calendars.";
        const string acknowledgment = "Let me compare those.";
        const string answer = "The first calendar is clearer.";
        const string fallbackCue = "Please wait for the example.";
        var ttsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marks = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var calls = new FakeCalls
        {
            SttDefaultText = request,
            Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new(null) { Acknowledgment = acknowledgment }),
            TtsBody = invocation => (string)invocation.Parameters["text"]! == acknowledgment
                ? new BlockBeforeFirstAudio(FakeCalls.ToneWav(400, 24000), ttsStarted, releaseTts.Task) : null,
        };
        var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var provider = NewProvider(Config(options =>
        {
            Enable(options);
            options["waitPhraseDelayMs"] = 50;
            options["waitPhrase"] = fallbackCue;
        }), _ => { }, calls, _ => peer);
        provider.Trace = (_, stage, _) => marks.Enqueue(stage);
        await provider.StartAsync();
        var created = await provider.CreateVoiceSessionAsync(Request(), log.Sink, default);
        var id = created.ProviderSessionId;
        await log.WaitForType("session.started");
        try
        {
            peer.Say();
            var delegation = await log.WaitForType("session.delegation.created");
            await ttsStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(request, Assert.Single(log.Of("session.input_transcript.delta")).Delta);
            Assert.DoesNotContain("acknowledgment_first_tx_frame", marks);
            Assert.Equal(0, peer.Playback.QueuedSamples);

            if (acknowledgmentAlreadyAudible)
            {
                releaseTts.SetResult();
                Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0));
                Assert.True(peer.TakeFrame(new short[PlaybackBuffer.FrameSamples]));
                Assert.Contains("acknowledgment_first_tx_frame", marks);
            }

            await provider.SendDelegationUpdateAsync(id, delegation.DelegationId!, Update("thinking", "thinking", ""), default);
            await Task.Delay(120);
            await provider.SendDelegationUpdateAsync(id, delegation.DelegationId!, Update("result", "commentary", answer), default);
            await DrainItemAsync(peer, log, answer);

            var stages = marks.ToArray();
            var captions = log.Of("session.output_transcript.delta");
            var caption = Assert.Single(captions, part => part.TranscriptReason is null);
            if (acknowledgmentAlreadyAudible)
            {
                var ack = Assert.Single(captions, part => part.TranscriptReason == "acknowledgment");
                Assert.True(ack.TranscriptFinal);
                Assert.Equal(acknowledgment + " ", ack.Delta);
                Assert.Equal(delegation.DelegationId, ack.DelegationId);
                Assert.NotEqual(caption.SpeechId, ack.SpeechId);
            }
            else Assert.Single(captions);
            Assert.Equal(answer + " ", caption.Delta);
            Assert.Equal(delegation.DelegationId, caption.DelegationId);
            Assert.Single(log.Of("session.delegation.created"));
            Assert.Empty(log.Of("session.delegation.cancelled"));
            Assert.DoesNotContain("cue_first_tx_frame", stages);
            Assert.DoesNotContain(fallbackCue, calls.SpokenTexts);
            var acknowledgmentEnd = Array.IndexOf(stages, "acknowledgment_playback_complete");
            var answerStart = Array.IndexOf(stages, "speech_first_tx_frame");
            Assert.True(answerStart >= 0);
            if (acknowledgmentAlreadyAudible)
                Assert.InRange(acknowledgmentEnd, 0, answerStart - 1);
            else
                Assert.DoesNotContain("acknowledgment_first_tx_frame", stages);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Final_answer_stays_unique_if_progress_is_audible_or_still_synthesizing(bool progressAudible, bool twoSentenceCheckpoint)
    {
        const string opening = "I'll check the Zürich cinema listings.";
        var finding = twoSentenceCheckpoint
            ? "The German-speaking Swiss release is December 17, and I found Zürich previews listed for the day before."
            : "Blue Cinema lists a Wednesday preview.";
        var checkpoint = twoSentenceCheckpoint
            ? "The German-speaking Swiss release is December 17, and I found Zürich previews listed for the day before. I’m checking which one starts first."
            : finding;
        const string progress = "Oh, Blue Cinema has a Wednesday preview listed.";
        const string result = "The regular release starts on Thursday.";
        var preparingProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowProgressAudio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls
        {
            SttDefaultText = "When can I see Dune Part Three in Zürich?",
            Decide = (messages, _) => Task.FromResult<VoiceConversationDecision?>(messages[^1].Content == finding
                ? new(progress) : new(null) { Acknowledgment = opening }),
            TtsBody = invocation => (string)invocation.Parameters["text"]! == progress
                ? new BlockBeforeFirstAudio(FakeCalls.ToneWav(400, 24000), preparingProgress, allowProgressAudio.Task) : null,
        };
        var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var provider = NewProvider(Config(Enable), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        var call = await provider.CreateVoiceSessionAsync(Request(), log.Sink, default);
        await log.WaitForType("session.started");
        try
        {
            peer.Say();
            var delegation = await log.WaitForType("session.delegation.created");
            var id = call.ProviderSessionId;
            var owner = delegation.DelegationId!;
            await DrainItemAsync(peer, log, opening);
            await provider.SendDelegationUpdateAsync(id, owner, Update("milestone", "progress", checkpoint), default);
            await preparingProgress.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (progressAudible)
            {
                allowProgressAudio.SetResult();
                Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0));
                Assert.True(peer.TakeFrame(new short[PlaybackBuffer.FrameSamples]));
            }
            await provider.SendDelegationUpdateAsync(id, owner, Update("result", "commentary", result), default);
            await provider.SendDelegationUpdateAsync(id, owner, Update("duplicate-result", "commentary", result), default);
            await DrainItemAsync(peer, log, result);

            var captions = log.Of("session.output_transcript.delta");
            Assert.Equal(progressAudible ? new[] { opening, progress, result } : new[] { opening, result },
                captions.Select(x => x.Delta!.Trim()).ToArray());
            Assert.Equal(captions.Length, captions.Select(x => x.SpeechId).Distinct().Count());
            Assert.All(captions, caption => Assert.Equal(owner, caption.DelegationId));
            Assert.Equal("acknowledgment", captions[0].TranscriptReason);
            if (progressAudible) Assert.Equal("progress", captions[1].TranscriptReason);
        }
        finally { await provider.CloseVoiceSessionAsync(call.ProviderSessionId, default); }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("Good timing,", true)]
    [InlineData("And for that,", true)]
    [InlineData("Tickets cost 20 francs.", false)]
    [InlineData("Tickets are free.", false)]
    [InlineData(null, false)]
    public async Task Luna_composes_delivery_without_changing_or_duplicating_the_verified_answer(string? framing, bool accepted)
    {
        const string first = "Dune: Part Three has a Zürich preview on December 16.";
        const string second = "The regular release starts at Arena Sihlcity on December 17.";
        var deliveryInput = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls
        {
            SttDefaultText = "Look up Dune: Part Three in Zürich.",
            Decide = async (messages, ct) =>
            {
                var input = messages[^1].Content;
                if (!input.StartsWith("Speech projection:", StringComparison.Ordinal)) return new(null);
                deliveryInput.TrySetResult(input);
                if (framing is null) await Task.Delay(Timeout.Infinite, ct);
                return new($"{first} {framing} {second}");
            },
        };
        var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            options["replyLanguage"] = "en";
        });
        try
        {
            peer.Say();
            var delegation = await log.WaitForType("session.delegation.created");
            var owner = delegation.DelegationId!;
            var markdown = first + " [Preview source](https://example.org/preview)\n\n"
                + second + " [Release source](https://example.org/release)";
            await provider.SendDelegationUpdateAsync(id, owner, Update("result", "commentary", markdown), default);
            var input = await deliveryInput.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Contains(markdown, input);
            Assert.Contains($"Speech projection: {first} {second}", input);
            var ending = accepted ? $"{framing} {second}" : second;
            await DrainItemAsync(peer, log, ending);
            var captions = log.Of("session.output_transcript.delta");
            Assert.Equal(new[] { first, ending }, captions.Select(item => item.Delta!.Trim()).ToArray());
            Assert.Single(captions, item => item.TranscriptFinal);
            Assert.Single(captions.Select(item => item.SpeechId).Distinct());
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Luna_prepares_complete_draft_paragraphs_before_the_receipt_and_delivers_them_once()
    {
        const string first = "The Voice settings and compact call controls are live today.";
        const string second = "The isolated migration rehearsal passed with all the records preserved.";
        const string last = "The live migration is still awaiting its production checks.";
        var prepared = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var calls = new FakeCalls
        {
            SttDefaultText = "What did we do today?",
            Decide = (messages, _) =>
            {
                var input = messages[^1].Content;
                if (input.StartsWith("Speech projection:", StringComparison.Ordinal)) prepared.Enqueue(input);
                return Task.FromResult<VoiceConversationDecision?>(new(null));
            },
        };
        using var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable);
        try
        {
            peer.Say();
            var delegation = await log.WaitForType("session.delegation.created");
            var owner = delegation.DelegationId!;
            await provider.SendDelegationUpdateAsync(id, owner, Update("draft-one", "draft", first), default);
            Assert.True(await UntilAsync(() => prepared.Count == 1));
            await provider.SendDelegationUpdateAsync(id, owner, Update("draft-two", "draft", first + "\n\n" + second), default);
            Assert.True(await UntilAsync(() => prepared.Count == 2));
            Assert.Empty(calls.SpokenTexts);
            Assert.Contains(first, prepared.ToArray()[0]);
            Assert.Contains(second, prepared.ToArray()[1]);
            Assert.DoesNotContain(first, prepared.ToArray()[1]);

            var final = first + "\n\n" + second + "\n\n" + last;
            await provider.SendDelegationUpdateAsync(id, owner, Update("final", "commentary", final), default);
            await DrainItemAsync(peer, log, last);
            Assert.Equal(new[] { first, second, last }, log.Of("session.output_transcript.delta")
                .Select(item => item.Delta!.Trim()).ToArray());
            Assert.Single(log.Of("session.output_transcript.delta"), item => item.TranscriptFinal);
            Assert.Equal(2, prepared.Count);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Unsupported_full_day_recap_and_its_challenge_are_both_delegated()
    {
        var calls = new FakeCalls
        {
            SttDefaultText = "Cool. So what have you done today?",
            Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new("Pretty much, I don't have a day outside our conversations.")),
        };
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable);
        try
        {
            peer.Say();
            var first = await log.WaitForType("session.delegation.created");
            calls.SttDefaultText = "And that's it, nothing more the entire day.";
            peer.Say();
            await log.WaitAsync(evt => evt.Type == "session.delegation.created" && evt.DelegationId != first.DelegationId);
            Assert.Equal(2, log.Of("session.input_transcript.delta").Length);
            Assert.Empty(calls.SpokenTexts);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    private sealed class BlockBeforeFirstAudio(byte[] body, TaskCompletionSource started, Task release) : MemoryStream(body)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class WarmFixture : IVoiceConversationModel
    {
        public int Turns { get; private set; }
        public bool Disposed { get; private set; }

        public Task<VoiceConversationDecision?> DecideAsync(string system, IReadOnlyList<VoiceHistoryMessage> messages,
            CancellationToken ct)
        {
            Turns++;
            Assert.Equal("Hello Nova.", messages[^1].Content);
            return Task.FromResult<VoiceConversationDecision?>(new("Hi, good to hear you."));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("Sorry, I was talking to the cat.", false)]
    [InlineData("Sorry, I was talking to the cat.", true)]
    public async Task A_sound_without_words_does_not_retire_the_requested_answer(string interruption, bool listen)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        const string question = "What is playing in the bathroom?";
        const string cue = "I will check the bathroom speaker.";
        const string final = "Ravel’s Boléro is playing in the bathroom.";
        var recognition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls { SttDefaultText = question };
        calls.Compose = (system, history, ct) =>
        {
            if (system.StartsWith("Classify only", StringComparison.Ordinal))
                return Task.FromResult<VoiceConversationDecision?>(new(history[^1].Content == "1. " + question ? "start 1" : "none"));
            if (history[^1].Content.StartsWith("Speech projection:", StringComparison.Ordinal))
                return Task.FromResult<VoiceConversationDecision?>(listen ? new(null) { Listen = true } : null);
            return Task.FromResult<VoiceConversationDecision?>(history[^1].Content == question
                ? new(cue) : new(null) { Listen = true });
        };
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable, parallelConversation: true,
            ct: deadline.Token, time: new ManualClock());
        try
        {
            peer.Say();
            var work = await log.WaitAsync(e => e.Type == "session.delegation.created", deadline.Token);
            await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == cue + " ", deadline.Token);
            // The result arrives while a later sound is being recognized. It must wait.
            calls.SttDefaultText = interruption;
            calls.BeforeStt = async (_, ct) =>
            {
                recognition.TrySetResult();
                await resume.Task.WaitAsync(ct);
            };
            peer.Say();
            await recognition.Task.WaitAsync(deadline.Token);
            await provider.SendDelegationUpdateAsync(id, work.DelegationId!, Update("final", "commentary", final), deadline.Token);
            resume.SetResult();
            var outcome = await log.WaitAsync(e => e.DelegationId == work.DelegationId &&
                e.Type is "session.notice" or "session.output_transcript.delta", deadline.Token);
            if (interruption.Length == 0)
            {
                Assert.Equal("session.output_transcript.delta", outcome.Type);
                Assert.Equal(final + " ", outcome.Delta);
                Assert.Equal(work.UtteranceId, outcome.UtteranceId);
                Assert.Single(log.Of("session.input_transcript.delta"));
                Assert.Single(calls.SpokenTexts, text => text == final);
            }
            else
            {
                Assert.Equal("answer_in_chat", outcome.ErrorCode);
                Assert.DoesNotContain(final, calls.SpokenTexts);
            }
        }
        finally
        {
            resume.TrySetResult();
            await provider.CloseVoiceSessionAsync(id, default);
        }
    }

    /// <summary>How long a test waits for the pipeline to get somewhere: a ceiling for a loaded machine, never a bound under test.</summary>
    private const int Ceiling = 30_000;

    private static async Task DrainItemAsync(FakePeer peer, EventLog log, string text)
    {
        Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0, Ceiling));
        var caption = log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == text + " ", Ceiling);
        var frame = new short[PlaybackBuffer.FrameSamples];
        while (!caption.IsCompleted)
        {
            peer.TakeFrame(frame);
            await Task.Delay(1);
        }
        await caption;
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_following_turn_never_waits_behind_or_discards_an_earlier_request(bool cancelInFlightRoute)
    {
        const string task = "Book the appointment for Tuesday.";
        const string greeting = "Hello again.";
        const string direct = "Hello, it is good to hear you.";
        const string acknowledgment = "I'll book Tuesday.";
        var firstSttStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDecisionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var greetingCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new System.Collections.Concurrent.ConcurrentDictionary<EphemeralInvocation, int>();
        int sttStarts = 0;
        var calls = new FakeCalls();
        calls.SttText = invocation => order[invocation] == 1 ? task : greeting;
        calls.BeforeStt = async (invocation, ct) =>
        {
            if (order.GetOrAdd(invocation, _ => Interlocked.Increment(ref sttStarts)) != 1) return;
            firstSttStarted.TrySetResult();
            if (!cancelInFlightRoute) await releaseStt.Task.WaitAsync(ct);
        };
        calls.Decide = (history, ct) =>
        {
            var last = history[^1].Content;
            if (last == greeting && history.Any(m => m.Role == "user" && m.Content == task))
                return Task.FromResult<VoiceConversationDecision?>(new(null) { Acknowledgment = acknowledgment });
            if (last == greeting) return Task.FromResult<VoiceConversationDecision?>(new(direct));
            if (last == task && cancelInFlightRoute && !firstDecisionStarted.Task.IsCompleted)
            {
                firstDecisionStarted.TrySetResult();
                var obsolete = new TaskCompletionSource<VoiceConversationDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() => obsolete.TrySetCanceled(ct));
                return obsolete.Task;
            }
            return Task.FromResult<VoiceConversationDecision?>(new(null) { Acknowledgment = acknowledgment });
        };

        var log = new EventLog();
        var peer = new FakePeer();
        var provider = NewProvider(Config(options =>
        {
            Enable(options);
            options["conversationTimeoutMs"] = 3_000;
        }), _ => { }, calls, _ => peer);
        int committed = 0;
        provider.Trace = (_, stage, _) =>
        {
            if (stage == "turn_detected" && Interlocked.Increment(ref committed) == 2)
                greetingCommitted.TrySetResult();
        };
        await provider.StartAsync();
        var created = await provider.CreateVoiceSessionAsync(Request(), log.Sink, default);
        string id = created.ProviderSessionId;
        try
        {
            await log.WaitForType("session.started");
            peer.Say();
            await firstSttStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (cancelInFlightRoute) await firstDecisionStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            peer.Say();
            await greetingCommitted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            if (cancelInFlightRoute)
            {
                // The request's decision was cut by fresh speech: the speaking session decides once for both, the newest first.
                var delegation = await log.WaitForType("session.delegation.created");
                var inputs = log.Of("session.input_transcript.delta");
                Assert.Equal([task, greeting], inputs.Select(e => e.Delta));
                Assert.Null(inputs[0].DelegationId);
                Assert.Equal(inputs[1].UtteranceId, delegation.UtteranceId);
                Assert.Equal(inputs[1].DelegationId, delegation.DelegationId);
                Assert.Contains(calls.SystemPrompts, system => system.Contains("several things since you last spoke"));
            }
            else
            {
                // The greeting is answered while the request is still being recognized, and the request still reaches the work session.
                var caption = await log.WaitForType("session.output_transcript.delta");
                Assert.Equal(direct + " ", caption.Delta);
                Assert.Empty(log.Of("session.delegation.created"));
                Assert.Contains(calls.SystemPrompts, system => system.Contains("still being recognized"));
                releaseStt.TrySetResult();
                var delegation = await log.WaitForType("session.delegation.created");
                var inputs = log.Of("session.input_transcript.delta");
                Assert.Equal([greeting, task], inputs.Select(e => e.Delta));
                Assert.Equal(inputs[0].UtteranceId, caption.UtteranceId);
                Assert.Null(inputs[0].DelegationId);
                Assert.Equal(inputs[1].UtteranceId, delegation.UtteranceId);
                Assert.Equal(inputs[1].DelegationId, delegation.DelegationId);
            }
            Assert.Single(log.Of("session.delegation.created"));
            Assert.Empty(log.Of("session.delegation.cancelled"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    /// <summary>
    /// The 12 December call: a long question stalls final recognition, then "Did you hear me or not?", an aside and
    /// a correction about who was being addressed. The short check gets a prompt reply while the long one is still
    /// decoding, the aside's stale answer never takes the floor, and the work session still receives the long question once.
    /// </summary>
    [Fact]
    public async Task Replay_of_the_stalled_call_keeps_the_newest_exchange_responsive()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        const string longQuestion = "Why was the avatar setting fixed, and which controls should change live during a call?";
        const string check = "Did you hear me or not?";
        const string aside = "It's a bad idea, it's a bad idea.";
        const string correction = "Oh sorry, I wasn't talking to you Nova, I was talking to Tinder.";
        const string heard = "Yes, I heard you. Your longer question is still coming through.";
        const string staleAnswer = "The settings question was about live controls.";
        string[] script = [longQuestion, check, aside, correction];
        var order = new System.Collections.Concurrent.ConcurrentDictionary<EphemeralInvocation, int>();
        int sttStarts = 0;
        var longStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLong = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var correctionHeard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var calls = new FakeCalls { TtsDurationMs = 120 };
        calls.BeforeStt = async (invocation, ct) =>
        {
            // The first final recognition stalls, like the 29.39 s pass on the real call.
            if (order.GetOrAdd(invocation, _ => Interlocked.Increment(ref sttStarts)) == 1)
            {
                longStarted.TrySetResult();
                await releaseLong.Task.WaitAsync(ct);
            }
        };
        calls.SttText = invocation => script[order[invocation] - 1];
        calls.Decide = (history, ct) =>
        {
            var last = history[^1].Content;
            if (last.StartsWith("Speech projection:", StringComparison.Ordinal))
            {
                deliveries.Enqueue(last);
                return Task.FromResult<VoiceConversationDecision?>(
                    history.Any(m => m.Content == correction) ? new(null) { Listen = true } : new(staleAnswer));
            }
            return Task.FromResult<VoiceConversationDecision?>(last switch
            {
                check => new(heard),
                aside => new(null) { Acknowledgment = "Let me look at that." },
                correction => new(null) { Listen = true },
                _ => new(null) { Acknowledgment = "Let me check why." },
            });
        };
        var peer = new FakePeer();
        var log = new EventLog();
        var provider = NewProvider(Config(options =>
        {
            Enable(options);
            options["conversationTimeoutMs"] = 3_000;
        }), stage =>
        {
            if (stage.Contains("stage=model_listen ", StringComparison.Ordinal)) correctionHeard.TrySetResult();
        }, calls, _ => peer);
        await provider.StartAsync();
        var created = await provider.CreateVoiceSessionAsync(Request(), log.Sink, deadline.Token);
        string id = created.ProviderSessionId;
        try
        {
            await log.WaitAsync(e => e.Type == "session.started", deadline.Token);
            peer.Say(voiceMs: 900);
            await longStarted.Task.WaitAsync(deadline.Token);

            peer.Say();
            // The reply is two sentences: the first one heard is the reaction.
            var reply = await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == "Yes, I heard you. ",
                deadline.Token);
            Assert.False(releaseLong.Task.IsCompleted);
            Assert.Contains(calls.SystemPrompts, system => system.Contains("still being recognized"));

            peer.Say(voiceMs: 500);
            var asideTask = await log.WaitAsync(e => e.Type == "session.delegation.created", deadline.Token);
            peer.Say(voiceMs: 600);
            await log.WaitAsync(e => e.Type == "session.input_transcript.delta" && e.Delta == correction, deadline.Token);
            await correctionHeard.Task.WaitAsync(deadline.Token);

            // The answer to the aside arrives after the correction and stays in the discussion.
            await provider.SendDelegationUpdateAsync(id, asideTask.DelegationId!, Update("aside-result", "commentary", staleAnswer), deadline.Token);
            var notice = await log.WaitAsync(e => e.Type == "session.notice" && e.DelegationId == asideTask.DelegationId, deadline.Token);
            Assert.Equal("answer_in_chat", notice.ErrorCode);
            Assert.DoesNotContain(staleAnswer, calls.SpokenTexts);
            Assert.Single(deliveries);

            releaseLong.TrySetResult();
            var longTask = await log.WaitAsync(e => e.Type == "session.delegation.created" && e.DelegationId != asideTask.DelegationId,
                deadline.Token);
            var inputs = log.Of("session.input_transcript.delta");
            Assert.Equal([check, aside, correction, longQuestion], inputs.Select(e => e.Delta));
            Assert.Equal(inputs[3].UtteranceId, longTask.UtteranceId);
            Assert.Null(inputs[2].DelegationId);
            Assert.Equal(2, log.Of("session.delegation.created").Length);
            Assert.Equal(reply.UtteranceId, inputs[0].UtteranceId);
        }
        finally
        {
            releaseLong.TrySetResult();
            await provider.CloseVoiceSessionAsync(id, default);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task A_delivery_that_holds_the_model_never_turns_fresh_speech_into_a_handoff()
    {
        const string answer = "Your calendar is clear on Friday.";
        const string direct = "Sure, go ahead.";
        var deliveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdDelivery = new TaskCompletionSource<VoiceConversationDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls { SttDefaultText = "Check Friday." };
        calls.Decide = (history, _) =>
        {
            var last = history[^1].Content;
            if (last.StartsWith("Speech projection:", StringComparison.Ordinal))
            {
                deliveryStarted.TrySetResult();
                return holdDelivery.Task; // a provider that does not release its slot on cancellation
            }
            return Task.FromResult<VoiceConversationDecision?>(last == "Check Friday."
                ? new(null) { Acknowledgment = "I'll check Friday." } : new(direct));
        };
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            options["conversationTimeoutMs"] = 3_000;
        });
        try
        {
            peer.Say();
            var task = await log.WaitForType("session.delegation.created");
            await provider.SendDelegationUpdateAsync(id, task.DelegationId!, Update("result", "commentary", answer), default);
            await deliveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            calls.SttDefaultText = "One more thing.";
            peer.Say();
            await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == direct + " ");
            Assert.Single(log.Of("session.delegation.created"));
            holdDelivery.TrySetResult(null);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task The_speaking_session_can_react_to_work_activity_when_the_person_is_waiting()
    {
        const string remark = "I'm pulling up your calendar now.";
        var reactions = new System.Collections.Concurrent.ConcurrentQueue<string>();
        bool speak = true;
        var calls = new FakeCalls { SttDefaultText = "What's on Friday?" };
        calls.Decide = (history, _) =>
        {
            var last = history[^1].Content;
            if (last.StartsWith("Latest work steps", StringComparison.Ordinal))
            {
                reactions.Enqueue(last);
                Assert.DoesNotContain(history, m => m.Content.Contains("Reading calendar", StringComparison.Ordinal)
                    && !m.Content.StartsWith("Latest work steps", StringComparison.Ordinal));
                return Task.FromResult<VoiceConversationDecision?>(Volatile.Read(ref speak)
                    ? new(remark) : new(null) { Listen = true });
            }
            return Task.FromResult<VoiceConversationDecision?>(new(null));
        };
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            options["conversationTimeoutMs"] = 3_000;
        });
        try
        {
            peer.Say();
            var task = await log.WaitForType("session.delegation.created");
            await provider.SendBackendUpdateAsync(id,
                new("a1", "activity-1", VoiceBackendUpdateModes.Activity, "Reading calendar for Friday."), default);
            var cue = await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == remark + " ");
            Assert.Equal(task.DelegationId, cue.DelegationId);
            Assert.Equal("progress", cue.TranscriptReason);

            Volatile.Write(ref speak, false);
            await provider.SendBackendUpdateAsync(id,
                new("a2", "activity-2", VoiceBackendUpdateModes.Activity, "Listing events."), default);
            Assert.True(await UntilAsync(() => reactions.Count == 2, 10_000));
            await Task.Delay(300);
            Assert.Single(log.Of("session.output_transcript.delta"));
            Assert.Contains("Listing events.", reactions.Last());
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_heard_signal_reaches_the_host_before_routing_on_parallel_calls_only(bool parallel)
    {
        var calls = new FakeCalls { SttDefaultText = "I'm a bit tired tonight." };
        var log = new EventLog();
        calls.Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new("Long day?"));
        calls.Compose = (system, history, ct) => system.StartsWith("Classify only", StringComparison.Ordinal)
            ? Task.FromResult<VoiceConversationDecision?>(new("none")) : calls.Decide(history, ct);
        using var peer = new FakePeer();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable, parallelConversation: parallel);
        try
        {
            peer.Say();
            await log.WaitForType("session.output_transcript.delta");
            var order = log.All.Select(e => e.Type).ToList();
            var heard = log.Of("session.input_transcript.heard");
            if (parallel)
            {
                var one = Assert.Single(heard);
                Assert.Equal("I'm a bit tired tonight.", one.Delta);
                Assert.NotNull(one.UtteranceId);
                Assert.Equal(Assert.Single(log.Of("session.input_transcript.delta")).UtteranceId, one.UtteranceId);
                Assert.True(order.IndexOf("session.input_transcript.heard") < order.IndexOf("session.input_transcript.delta"));
                Assert.True(order.IndexOf("session.input_transcript.heard") < order.IndexOf("session.output_transcript.delta"));
            }
            else Assert.Empty(heard);
            Assert.DoesNotContain(peer.Sent, json => json.Contains("heard", StringComparison.Ordinal)); // never the browser
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task A_hint_joins_the_context_and_is_spoken_only_when_the_fast_layer_decides_to()
    {
        var wakes = 0;
        var speak = false;
        var calls = new FakeCalls { SttDefaultText = "Hello." };
        calls.Decide = (history, _) =>
        {
            if (!history[^1].Content.StartsWith("(Nobody is speaking", StringComparison.Ordinal))
                return Task.FromResult<VoiceConversationDecision?>(new("Hi."));
            Interlocked.Increment(ref wakes);
            Assert.Contains(history, m => m.Content.StartsWith("Note for this conversation, not said aloud yet", StringComparison.Ordinal)
                && m.Content.Contains("long year"));
            Assert.DoesNotContain(history, m => m.Content.Contains("Verified", StringComparison.Ordinal));
            return Task.FromResult<VoiceConversationDecision?>(speak ? new("Oh, and it may have been a long year.") : new(null) { Listen = true });
        };
        calls.Compose = (system, history, ct) => system.StartsWith("Classify only", StringComparison.Ordinal)
            ? Task.FromResult<VoiceConversationDecision?>(new("none")) : calls.Decide(history, ct);
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable, parallelConversation: true);
        try
        {
            await log.WaitForType("session.started");
            await provider.SendBackendUpdateAsync(id, new("h1", "hint-1", VoiceBackendUpdateModes.Hint, "It may have been a long year."), default);
            Assert.True(await UntilAsync(() => Volatile.Read(ref wakes) == 1, 10_000));
            await Task.Delay(300);
            Assert.Empty(log.Of("session.output_transcript.delta")); // the fast layer chose to listen: nothing said

            speak = true;
            await provider.SendBackendUpdateAsync(id, new("h2", "hint-2", VoiceBackendUpdateModes.Hint, "Also: a long year, maybe."), default);
            var said = await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta!.StartsWith("Oh, and", StringComparison.Ordinal), 20_000);
            Assert.NotNull(said);
            Assert.Equal(2, Volatile.Read(ref wakes));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task A_hint_wake_yields_to_new_speech()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wakeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls { SttDefaultText = "Quick question." };
        calls.Decide = async (history, ct) =>
        {
            if (!history[^1].Content.StartsWith("(Nobody is speaking", StringComparison.Ordinal))
                return new("Go ahead.");
            wakeStarted.TrySetResult();
            await hold.Task.WaitAsync(ct);
            return new("Oh, and the note.");
        };
        calls.Compose = (system, history, ct) => system.StartsWith("Classify only", StringComparison.Ordinal)
            ? Task.FromResult<VoiceConversationDecision?>(new("none")) : calls.Decide(history, ct);
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable, parallelConversation: true);
        try
        {
            await log.WaitForType("session.started");
            await provider.SendBackendUpdateAsync(id, new("h1", "hint-1", VoiceBackendUpdateModes.Hint, "A tentative note."), default);
            await wakeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            peer.Say();
            await log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == "Go ahead. ");
            hold.SetResult();
            await Task.Delay(500);
            Assert.DoesNotContain(log.Of("session.output_transcript.delta"), e => e.Delta!.Contains("the note"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Shadow_activity_with_no_open_task_is_in_the_live_view_but_never_wakes_the_fast_layer()
    {
        var reactions = 0;
        var calls = new FakeCalls { SttDefaultText = "Hello." };
        calls.Decide = (history, _) =>
        {
            if (history[^1].Content.StartsWith("Latest work steps", StringComparison.Ordinal)
                || history[^1].Content.StartsWith("(Nobody is speaking", StringComparison.Ordinal))
                Interlocked.Increment(ref reactions);
            return Task.FromResult<VoiceConversationDecision?>(new("Hi."));
        };
        var seen = new System.Collections.Concurrent.ConcurrentBag<string>();
        calls.Compose = (system, history, ct) => { seen.Add(system); return system.StartsWith("Classify only", StringComparison.Ordinal)
            ? Task.FromResult<VoiceConversationDecision?>(new("none")) : calls.Decide(history, ct); };
        using var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable, parallelConversation: true);
        try
        {
            await log.WaitForType("session.started");
            await provider.SendBackendUpdateAsync(id, new("a1", "act-1", VoiceBackendUpdateModes.Activity, "Reading the calendar."), default);
            await Task.Delay(2_500); // past the quiet window and the reaction spacing
            Assert.Equal(0, Volatile.Read(ref reactions));
            Assert.Empty(log.Of("session.output_transcript.delta"));
            peer.Say();
            await log.WaitForType("session.output_transcript.delta");
            Assert.Contains(seen, system => system.Contains("Reading the calendar.", StringComparison.Ordinal));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory]
    [InlineData("hint", true)]
    [InlineData("speak", true)]
    [InlineData("context", true)]
    [InlineData("activity", true)]
    [InlineData("whisper", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_the_known_backend_update_modes_are_accepted(string? mode, bool known)
        => Assert.Equal(known, VoiceBackendUpdateModes.IsKnown(mode));

    [Fact(Timeout = 30_000)]
    public async Task An_interrupted_reply_reports_exactly_the_words_that_reached_playback()
    {
        const string sentence = "This is a fairly long reply that the person will cut off halfway through.";
        IReadOnlyList<VoiceHistoryMessage>? next = null;
        var calls = new FakeCalls { TtsDurationMs = 2_000 };
        calls.Decide = (history, _) =>
        {
            if (history[^1].Content == "Wait.") next = history;
            return Task.FromResult<VoiceConversationDecision?>(history[^1].Content == "Wait." ? new(null) { Listen = true } : new(sentence));
        };
        var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable);
        try
        {
            peer.Say();
            Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0));
            var frame = new short[PlaybackBuffer.FrameSamples];
            for (int i = 0; i < 50; i++) peer.TakeFrame(frame); // one second of a two-second sentence
            Assert.True(await UntilAsync(() => peer.Sent.Any(json => json.Contains("output_transcript.preview"))));
            calls.SttDefaultText = "Wait.";
            peer.Voice(400);
            var cut = await log.WaitAsync(e => e.Type == "session.output_transcript.delta");
            var ended = await log.WaitForType("session.output_transcript.ended");
            Assert.EndsWith("… ", cut.Delta);
            var spoken = cut.Delta![..^2];
            Assert.StartsWith(spoken, sentence);
            Assert.True(spoken.Length is > 10 and < 70, spoken);
            Assert.Equal("barge_in", ended.TranscriptReason);
            Assert.Equal(cut.SpeechId, ended.SpeechId);
            peer.Silence(400);
            Assert.True(await UntilAsync(() => next is not null));
            Assert.Contains(next!, m => m.Role == "assistant" && m.Content.Contains("cut off here", StringComparison.Ordinal)
                && m.Content.StartsWith(spoken, StringComparison.Ordinal));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory]
    [InlineData("Good: the Zürich preview of Dune: Part Three is on December 16, and the regular release starts December 17 at Arena Sihlcity.", true)]
    [InlineData("So for Dune: Part Three in Zürich, the preview is December 16 and the release December 17 at Arena Sihlcity.", true)]
    [InlineData("So for Dune in Zürich, the preview is December 16 and the release December 17.", false)]
    [InlineData("The Zürich preview of Dune: Part Three is on December 18.", false)]
    [InlineData("The Zürich preview of Dune: Part Three is not on December 16, the release is December 17.", false)]
    [InlineData("Dune: Part Three has a Zürich preview on December 17 and the release on December 16.", false)]
    [InlineData("Dune: Part Three previews December 16 and tickets are cheap, release December 17.", false)]
    public void Luna_may_paraphrase_a_verified_result_but_not_change_its_facts(string speech, bool accepted)
    {
        const string projection = "Dune: Part Three has a Zürich preview on December 16. The regular release starts at Arena Sihlcity on December 17.";
        Assert.Equal(accepted, RedCompute.Plugin.VoicePipeline.PipelineConversation.FaithfulParaphrase(speech, projection, projection));
    }

    [Theory]
    [InlineData("The nightly build failed.", "The nightly build did pass.")]
    [InlineData("The deploy didn't finish.", "The deploy did finish.")]
    [InlineData("The deploy did not finish.", "The deploy finished.")]
    [InlineData("Build 42 failed with 3 errors.", "Build 3 failed with 42 errors.")]
    [InlineData("A is not ready, B is not tested.", "A is not ready, B is tested.")]
    [InlineData("Three tests failed.", "Five tests failed.")]
    public void A_paraphrase_cannot_reverse_or_reorder_a_fact(string result, string speech)
        => Assert.False(RedCompute.Plugin.VoicePipeline.PipelineConversation.FaithfulParaphrase(speech, result, result));

    [Fact(Timeout = 30_000)]
    public async Task The_voice_prompt_fits_the_model_boundary_with_a_full_persona_and_live_view()
    {
        var calls = new FakeCalls
        {
            SttDefaultText = "What are you checking?",
            Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new("I'm still on it.")),
        };
        var peer = new FakePeer();
        var log = new EventLog();
        var provider = NewProvider(Config(Enable), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        var request = Request() with { Instructions = string.Concat(Enumerable.Repeat("Nova is sharp and warm. ", 200)) };
        var created = await provider.CreateVoiceSessionAsync(request, log.Sink, default);
        try
        {
            await log.WaitForType("session.started");
            for (int i = 0; i < 6; i++)
                await provider.SendBackendUpdateAsync(created.ProviderSessionId,
                    new($"a{i}", $"activity-{i}", VoiceBackendUpdateModes.Activity, new string('s', 400)), default);
            peer.Say();
            await log.WaitForType("session.output_transcript.delta");
            Assert.NotEmpty(calls.SystemPrompts);
            Assert.All(calls.SystemPrompts, system =>
                Assert.True(system.Length <= RedCompute.App.Services.CapabilityInvoker.MaxVoiceSystemChars, $"{system.Length}"));
        }
        finally { await provider.CloseVoiceSessionAsync(created.ProviderSessionId, default); }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("portrait", "This call uses a still portrait.")]
    [InlineData("liveportrait", "This call uses LivePortrait.")]
    [InlineData("locavatar", null)]
    public async Task The_voice_prompt_only_describes_supported_avatar_modes(string mode, string? description)
    {
        var calls = new FakeCalls
        {
            SttDefaultText = "What's happening?",
            Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new("I'm checking the delivery.")),
        };
        using var peer = new FakePeer();
        var log = new EventLog();
        var provider = NewProvider(Config(Enable), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        var created = await provider.CreateVoiceSessionAsync(Request() with { AvatarMode = mode }, log.Sink, default);
        try
        {
            await log.WaitForType("session.started");
            peer.Say();
            await log.WaitForType("session.output_transcript.delta");
            Assert.NotEmpty(calls.SystemPrompts);
            if (description is null)
                Assert.DoesNotContain(calls.SystemPrompts, system => system.Contains("This call uses", StringComparison.Ordinal));
            else
                Assert.Contains(calls.SystemPrompts, system => system.Contains(description, StringComparison.Ordinal));
        }
        finally { await provider.CloseVoiceSessionAsync(created.ProviderSessionId, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Older_voice_client_can_open_a_serial_call_with_an_opted_in_provider()
    {
        int inferences = 0;
        var calls = new FakeCalls { Decide = (_, _) =>
        {
            Interlocked.Increment(ref inferences);
            return Task.FromResult<VoiceConversationDecision?>(new("I can help."));
        }};
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable, acceptsExactTurnResults: false);
        try
        {
            Assert.True(provider.SupportsExactTurnResults);
            peer.Say();
            var delegation = await log.WaitForType("session.delegation.created");
            Assert.NotNull(delegation.DelegationId);
            Assert.Equal(0, Volatile.Read(ref inferences));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("unconfigured")]
    [InlineData("unavailable")]
    [InlineData("timeout")]
    [InlineData("invalid")]
    [InlineData("tts")]
    public async Task Failed_direct_path_delegates_once_with_the_same_utterance(string failure)
    {
        var delayed = new TaskCompletionSource<VoiceConversationDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int inferences = 0;
        var calls = new FakeCalls
        {
            SttDefaultText = "Hello.",
            TtsError = failure == "tts" ? "backend_error" : null,
            Decide = (_, _) =>
            {
                Interlocked.Increment(ref inferences);
                return failure switch
                {
                    "timeout" => delayed.Task,
                    "invalid" => Task.FromResult<VoiceConversationDecision?>(new("`invalid`")),
                    "tts" => Task.FromResult<VoiceConversationDecision?>(new("Hello, Laurent.")),
                    _ => Task.FromResult<VoiceConversationDecision?>(null),
                };
            },
        };
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            if (failure == "unconfigured") options.Remove("conversationModel");
        });
        try
        {
            peer.Say();
            var created = await log.WaitForType("session.delegation.created");
            delayed.SetResult(new("A late reply."));
            var input = Assert.Single(log.Of("session.input_transcript.delta"));
            Assert.Equal("Hello.", input.Delta);
            Assert.Equal(input.UtteranceId, created.UtteranceId);
            Assert.Equal(input.DelegationId, created.DelegationId);
            Assert.Equal(failure == "unconfigured" ? 0 : 1, Volatile.Read(ref inferences));
            Assert.Empty(log.Of("session.output_transcript.delta"));
            Assert.Equal(0, peer.Playback.PlayedSamples);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Failure_after_the_first_direct_sentence_keeps_its_caption_and_never_delegates()
    {
        const string first = "I am glad you called.";
        const string second = "You sound cheerful today.";
        var calls = new FakeCalls
        {
            Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new($"{first} {second}")),
            TtsBody = invocation => (string)invocation.Parameters["text"]! == second
                ? throw new InvalidOperationException("fixture synthesis failure") : null,
        };
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, Enable);
        try
        {
            peer.Say();
            var input = await log.WaitForType("session.input_transcript.delta");
            var sentence = await log.WaitForType("session.output_transcript.delta");
            var ended = await log.WaitForType("session.output_transcript.ended");
            Assert.Equal(first + " ", sentence.Delta);
            Assert.Equal("error", ended.TranscriptReason);
            Assert.Equal(sentence.SpeechId, ended.SpeechId);
            Assert.Equal(input.UtteranceId, ended.UtteranceId);
            Assert.Null(ended.DelegationId);
            Assert.Empty(log.Of("session.delegation.created"));
            Assert.Single(log.Of("session.output_transcript.delta"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }

    [Fact(Timeout = 30_000)]
    public async Task Closing_a_call_while_a_decision_is_in_flight_rejects_late_speech()
    {
        var decisionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateDecision = new TaskCompletionSource<VoiceConversationDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls
        {
            Decide = (_, _) =>
            {
                decisionStarted.SetResult();
                return lateDecision.Task;
            },
        };
        var peer = new FakePeer();
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            options["conversationTimeoutMs"] = 5_000;
        });
        peer.Say();
        await decisionStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await provider.CloseVoiceSessionAsync(id, default);
        lateDecision.SetResult(new("This decision belongs to the retired call."));
        Assert.Single(log.Of("session.closed"));
        Assert.Empty(log.Of("session.output_transcript.delta"));
        Assert.Empty(log.Of("session.delegation.created"));
        Assert.DoesNotContain("This decision belongs to the retired call.", calls.SpokenTexts);
        Assert.Equal(0, peer.Playback.PlayedSamples);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("Stop.", false)]
    [InlineData("No, I meant next Tuesday.", true)]
    public async Task Barge_in_preserves_work_until_an_exact_control_utterance(string spokenControl, bool redelegate)
    {
        var calls = new FakeCalls
        {
            SttDefaultText = "Please check Tuesday.",
            TtsDurationMs = 1500,
            Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(new(null) { Acknowledgment = "I’ll check Tuesday." }),
        };
        var peer = new FakePeer(manualPlayback: true);
        var log = new EventLog();
        var (provider, id) = await OpenAsync(calls, peer, log, options =>
        {
            Enable(options);
            options["waitPhraseDelayMs"] = 50;
        });
        try
        {
            peer.Say();
            var task = await log.WaitForType("session.delegation.created");
            Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0));
            Assert.True(peer.TakeFrame(new short[PlaybackBuffer.FrameSamples]));
            calls.SttDefaultText = spokenControl;
            peer.Voice(400);
            Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.Interrupts == 1));
            Assert.Empty(log.Of("session.delegation.cancelled"));
            Assert.Equal(0, peer.Playback.QueuedSamples);
            peer.Silence(400);
            var cancelled = await log.WaitForType("session.delegation.cancelled");
            Assert.Equal(task.DelegationId, cancelled.DelegationId);
            var input = await log.WaitAsync(e => e.Type == "session.input_transcript.delta" && e.Delta == spokenControl);
            if (redelegate)
            {
                var correction = await log.WaitAsync(e => e.Type == "session.delegation.created" && e.DelegationId != task.DelegationId);
                Assert.Equal(input.UtteranceId, correction.UtteranceId);
            }
            else Assert.Null(input.DelegationId);
            await provider.SendDelegationUpdateAsync(id, task.DelegationId!, Update("stale", "commentary", "A stale answer."), default);
            Assert.True(await UntilAsync(() => provider.MetricsOf(id)!.StaleUpdatesIgnored == 1));
            Assert.DoesNotContain("A stale answer.", calls.SpokenTexts);
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
    }
}
