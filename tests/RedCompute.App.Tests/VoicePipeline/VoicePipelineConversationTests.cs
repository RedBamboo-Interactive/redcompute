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

    private static async Task DrainItemAsync(FakePeer peer, EventLog log, string text)
    {
        Assert.True(await UntilAsync(() => peer.Playback.QueuedSamples > 0));
        var caption = log.WaitAsync(e => e.Type == "session.output_transcript.delta" && e.Delta == text + " ");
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
    public async Task A_following_small_talk_turn_cannot_discard_an_already_committed_task(bool cancelInFlightRoute)
    {
        const string task = "Book the appointment for Tuesday.";
        const string greeting = "Hello again.";
        const string direct = "Hello, it is good to hear you.";
        var firstSttStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDecisionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var greetingCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new FakeCalls();
        calls.SttText = _ => calls.SttCalls.Count == 1 ? task : greeting;
        calls.BeforeStt = async (_, ct) =>
        {
            if (calls.SttCalls.Count != 1) return;
            firstSttStarted.TrySetResult();
            if (!cancelInFlightRoute) await releaseStt.Task.WaitAsync(ct);
        };
        calls.Decide = (history, ct) =>
        {
            if (history[^1].Content == greeting)
            {
                Assert.Contains(history, m => m.Role == "user" && m.Content == task);
                return Task.FromResult<VoiceConversationDecision?>(new(direct));
            }
            firstDecisionStarted.TrySetResult();
            var obsolete = new TaskCompletionSource<VoiceConversationDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => obsolete.TrySetCanceled(ct));
            return obsolete.Task;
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
            releaseStt.TrySetResult();

            var caption = await log.WaitForType("session.output_transcript.delta");
            var inputs = log.Of("session.input_transcript.delta");
            Assert.Equal([task, greeting], inputs.Select(e => e.Delta));
            var delegation = Assert.Single(log.Of("session.delegation.created"));
            Assert.Equal(inputs[0].UtteranceId, delegation.UtteranceId);
            Assert.Equal(inputs[0].DelegationId, delegation.DelegationId);
            Assert.Null(inputs[1].DelegationId);
            Assert.Equal(inputs[1].UtteranceId, caption.UtteranceId);
            Assert.Equal(direct + " ", caption.Delta);
            Assert.Empty(log.Of("session.delegation.cancelled"));
        }
        finally { await provider.CloseVoiceSessionAsync(id, default); }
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
