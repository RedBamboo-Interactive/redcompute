using System.Collections.Concurrent;
using System.Text.Json;
using RedCompute.App.Services;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>Trial 2: a direct remark on a call is never answered by silence (diagnostics, retry, holding line, prompt rules).</summary>
[Collection("VoicePipeline")]
public sealed class VoiceNeverSilentTests
{
    private static void Enable(Dictionary<string, object?> options)
    {
        options["conversationEnabled"] = true;
        options["conversationProvider"] = "fixture";
        options["conversationModel"] = "fixture-model";
        options["conversationTimeoutMs"] = 3_000;
        options["fullDuplex"] = true;
    }

    private const string First = "And in the meantime, you were working on some video games.";
    private const string Second = "And you were also working with Workspace and now you're making a video.";

    /// <summary>Decisions are scripted per attempt of the batch that ends with <see cref="Second"/> (or the single turn).</summary>
    private static FakeCalls Script(ConcurrentQueue<VoiceConversationDecision?> answers, TaskCompletionSource? firstStarted = null,
        ConcurrentBag<string>? lastTexts = null)
    {
        var calls = new FakeCalls();
        Task<VoiceConversationDecision?> Decide(IReadOnlyList<VoiceHistoryMessage> history, CancellationToken ct)
        {
            var last = history[^1].Content;
            lastTexts?.Add(last);
            if (firstStarted is not null && last == First && !firstStarted.Task.IsCompleted)
            {
                firstStarted.TrySetResult();
                var obsolete = new TaskCompletionSource<VoiceConversationDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() => obsolete.TrySetCanceled(ct));
                return obsolete.Task;
            }
            return Task.FromResult(answers.TryDequeue(out var next) ? next : null);
        }
        calls.Decide = Decide;
        calls.Compose = (system, history, ct) => system.StartsWith("Classify only", StringComparison.Ordinal)
            ? Task.FromResult<VoiceConversationDecision?>(new("none")) : Decide(history, ct);
        return calls;
    }

    private static async Task<(ConcurrentQueue<string> Lines, EventLog Log, FakeCalls Calls)> RunOneToOneAsync(
        ConcurrentQueue<VoiceConversationDecision?> answers, bool requeue, string language = "en")
    {
        var lines = new ConcurrentQueue<string>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentDictionary<EphemeralInvocation, int>();
        int stt = 0;
        var calls = Script(answers, requeue ? firstStarted : null);
        calls.SttText = invocation => requeue && order[invocation] == 1 ? First : requeue ? Second : Second;
        calls.BeforeStt = (invocation, ct) =>
        {
            order.GetOrAdd(invocation, _ => Interlocked.Increment(ref stt));
            return Task.CompletedTask;
        };
        var peer = new FakePeer();
        var log = new EventLog();
        var provider = NewProvider(Config(options => { Enable(options); options["language"] = language; }), lines.Enqueue, calls, _ => peer);
        await provider.StartAsync();
        var request = Request(parallelConversation: true);
        var created = await provider.CreateVoiceSessionAsync(request, log.Sink, default);
        await log.WaitForType("session.started");
        try
        {
            peer.Say();
            if (requeue)
            {
                await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                peer.Say();
            }
            await UntilAsync(() => lines.Any(line => line.Contains("stage=model_no_speech ") || line.Contains("stage=model_speak ")
                || line.Contains("stage=model_holding_line ")), 8_000);
            await UntilAsync(() => false, 400); // let the holding line or the speech reach the log
        }
        finally { await provider.CloseVoiceSessionAsync(created.ProviderSessionId, default); }
        return (lines, log, calls);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_decision_lost_after_a_requeue_is_asked_again_and_the_reply_is_spoken()
    {
        var answers = new ConcurrentQueue<VoiceConversationDecision?>();
        answers.Enqueue(VoiceConversationDecision.NoDecision("empty"));
        answers.Enqueue(new("That sounds like a busy few hours."));
        var (lines, _, calls) = await RunOneToOneAsync(answers, requeue: true);

        Assert.Contains(lines, line => line.Contains("stage=turn_requeued "));
        Assert.Contains(lines, line => line.Contains("stage=model_decision_unavailable reason=empty len=0 "));
        Assert.Contains(lines, line => line.Contains("stage=model_decision_retry "));
        Assert.Contains(lines, line => line.Contains("stage=model_speak "));
        Assert.DoesNotContain(lines, line => line.Contains("stage=model_holding_line "));
        Assert.Contains("That sounds like a busy few hours.", calls.SpokenTexts);
        Assert.DoesNotContain(lines, line => line.Contains("video games") || line.Contains("busy few hours"));
    }

    [Theory(Timeout = 60_000)]
    [InlineData("en", "Mmh, go on.")]
    [InlineData("fr", "Mmh, je t'écoute.")]
    public async Task When_the_retry_also_has_no_decision_a_one_to_one_call_gets_a_short_holding_line(string language, string holding)
    {
        var answers = new ConcurrentQueue<VoiceConversationDecision?>();
        answers.Enqueue(VoiceConversationDecision.NoDecision("empty"));
        answers.Enqueue(VoiceConversationDecision.NoDecision("unparseable", 27));
        var (lines, log, calls) = await RunOneToOneAsync(answers, requeue: false, language);

        Assert.Contains(lines, l => l.Contains("stage=model_decision_unavailable reason=empty len=0 "));
        Assert.Contains(lines, l => l.Contains("stage=model_decision_retry "));
        Assert.Contains(lines, line => line.Contains("stage=model_decision_unavailable reason=unparseable len=27 attempt=2 "));
        Assert.Contains(lines, line => line.Contains("stage=model_holding_line "));
        Assert.Equal([holding], calls.SpokenTexts);
        Assert.Single(log.Of("session.output_transcript.delta"));
    }

    [Fact(Timeout = 60_000)]
    public async Task A_room_retries_but_keeps_its_silence_without_a_decision()
    {
        var answers = new ConcurrentQueue<VoiceConversationDecision?>();
        answers.Enqueue(VoiceConversationDecision.NoDecision("empty"));
        answers.Enqueue(VoiceConversationDecision.NoDecision("empty"));
        var lines = new ConcurrentQueue<string>();
        var calls = Script(answers);
        calls.SttDefaultText = Second;
        var events = new EventLog();
        var provider = NewProvider(Config(Enable), lines.Enqueue, calls, _ => throw new InvalidOperationException("Room requested a device peer."));
        await provider.StartAsync();
        var session = await provider.CreateVoiceSessionAsync(
            Request(parallelConversation: true) with { OfferSdp = "", RoomAgentName = "Nova" }, events.Sink, default);
        using var socket = new RoomVoiceMediaTests.MediaSocket();
        var media = provider.RunRoomMediaAsync(session.ProviderSessionId, socket, default);
        try
        {
            await events.WaitForType("session.started");
            socket.Send(new { type = "roster", participants = new[] { new { key = "caller", name = "Caller" } } });
            await RoomVoiceMediaTests.FeedTurnAsync(socket);
            Assert.True(await UntilAsync(() => lines.Any(line => line.Contains("stage=model_no_speech ")), 10_000),
                string.Join(Environment.NewLine, lines));
            Assert.Contains(lines, line => line.Contains("stage=model_decision_retry "));
            Assert.DoesNotContain(lines, line => line.Contains("stage=model_holding_line "));
            Assert.Empty(calls.SpokenTexts);
        }
        finally
        {
            await provider.CloseVoiceSessionAsync(session.ProviderSessionId, default);
            await media;
        }
    }

    [Theory(Timeout = 60_000)]
    [InlineData("empty", 0, "reason=empty len=0 ")]
    [InlineData("unparseable", 31, "reason=unparseable len=31 ")]
    [InlineData("cancelled", 0, "reason=cancelled len=0 ")]
    [InlineData("timeout", 0, "reason=timeout len=0 ")]
    public async Task The_reason_a_decision_is_unavailable_is_traced_without_content(string reason, int length, string expected)
    {
        var answers = new ConcurrentQueue<VoiceConversationDecision?>();
        answers.Enqueue(VoiceConversationDecision.NoDecision(reason, length));
        answers.Enqueue(new("I hear you."));
        var (lines, _, _) = await RunOneToOneAsync(answers, requeue: false);

        Assert.Contains(lines, line => line.Contains("stage=model_decision_unavailable " + expected));
        Assert.DoesNotContain(lines, line => line.Contains("Workspace") || line.Contains("I hear you"));
    }

    [Theory]
    [InlineData("That sounds like a lot of work. __LEAF_LISTEN__", "That sounds like a lot of work.", false)]
    [InlineData("That sounds like a lot of work.\n__LEAF_LISTEN__\n__LEAF_EMOTION__: neutral", "That sounds like a lot of work.", false)]
    [InlineData("__LEAF_LISTEN__", null, true)]
    [InlineData("__LEAF_LISTEN__\n__LEAF_EMOTION__: neutral", null, true)]
    public void A_reply_with_a_stray_trailing_listen_token_is_still_the_reply(string raw, string? speech, bool listen)
    {
        var decision = CapabilityInvoker.ReadCodexVoiceDecision(raw);
        Assert.NotNull(decision);
        Assert.Equal(speech, decision.Speech);
        Assert.Equal(listen, decision.Listen);
        var delivery = CapabilityInvoker.ReadVoiceDecision(new("codex", "m", null), raw, CapabilityInvoker.VoiceInferenceKind.SpokenDelivery);
        Assert.Equal(speech, delivery!.Speech);
        Assert.Equal(listen, delivery.Listen);
    }

    [Theory]
    [InlineData("__LEAF_LISTEN__ That sounds like a lot.")]
    [InlineData("That __LEAF_LISTEN__ sounds like a lot.")]
    [InlineData("__LEAF_LISTEN__ __LEAF_LISTEN__")]
    public void The_listen_token_anywhere_but_the_end_still_makes_no_decision(string raw)
        => Assert.Null(CapabilityInvoker.ReadCodexVoiceDecision(raw));

    [Fact]
    public void An_emotion_only_output_is_no_decision_with_the_reason_no_speech()
    {
        var codex = new VoiceInferenceTarget("codex", "m", null);
        Assert.Null(CapabilityInvoker.ReadCodexVoiceDecision("__LEAF_EMOTION__: neutral"));
        Assert.Equal("no_speech", CapabilityInvoker.DiagnoseVoiceFailure(codex, "__LEAF_EMOTION__: neutral",
            CapabilityInvoker.VoiceInferenceKind.Conversation));
        Assert.Equal("invalid_format", CapabilityInvoker.DiagnoseVoiceFailure(codex, "Look at https://example.test",
            CapabilityInvoker.VoiceInferenceKind.Conversation));
    }

    [Fact(Timeout = 60_000)]
    public async Task A_one_to_one_listen_is_asked_again_and_the_second_answer_is_spoken()
    {
        var answers = new ConcurrentQueue<VoiceConversationDecision?>();
        answers.Enqueue(new(null) { Listen = true });
        answers.Enqueue(new("That sounds like a busy few hours."));
        var (lines, _, calls) = await RunOneToOneAsync(answers, requeue: false);

        Assert.Contains(lines, l => l.Contains("stage=model_listen_retry "));
        Assert.DoesNotContain(lines, l => l.Contains("stage=model_listen "));
        Assert.Contains("That sounds like a busy few hours.", calls.SpokenTexts);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_one_to_one_listen_confirmed_by_the_second_look_is_honoured()
    {
        var answers = new ConcurrentQueue<VoiceConversationDecision?>();
        answers.Enqueue(new(null) { Listen = true });
        answers.Enqueue(new(null) { Listen = true });
        var (lines, _, calls) = await RunOneToOneAsync(answers, requeue: false);
        await UntilAsync(() => lines.Any(l => l.Contains("stage=model_listen ")), 3_000);

        Assert.Single(lines, l => l.Contains("stage=model_listen_retry "));
        Assert.Contains(lines, l => l.Contains("stage=model_listen "));
        Assert.DoesNotContain(lines, l => l.Contains("stage=model_holding_line "));
        Assert.Empty(calls.SpokenTexts);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_room_listen_is_honoured_at_once()
    {
        var answers = new ConcurrentQueue<VoiceConversationDecision?>();
        answers.Enqueue(new(null) { Listen = true });
        answers.Enqueue(new("I should not be asked twice."));
        var lines = new ConcurrentQueue<string>();
        var calls = Script(answers);
        calls.SttDefaultText = Second;
        var events = new EventLog();
        var provider = NewProvider(Config(Enable), lines.Enqueue, calls, _ => throw new InvalidOperationException("Room requested a device peer."));
        await provider.StartAsync();
        var session = await provider.CreateVoiceSessionAsync(
            Request(parallelConversation: true) with { OfferSdp = "", RoomAgentName = "Nova" }, events.Sink, default);
        using var socket = new RoomVoiceMediaTests.MediaSocket();
        var media = provider.RunRoomMediaAsync(session.ProviderSessionId, socket, default);
        try
        {
            await events.WaitForType("session.started");
            socket.Send(new { type = "roster", participants = new[] { new { key = "caller", name = "Caller" } } });
            await RoomVoiceMediaTests.FeedTurnAsync(socket);
            Assert.True(await UntilAsync(() => lines.Any(l => l.Contains("stage=model_listen ")), 10_000), string.Join(Environment.NewLine, lines));
            Assert.DoesNotContain(lines, l => l.Contains("stage=model_listen_retry "));
            Assert.Empty(calls.SpokenTexts);
        }
        finally
        {
            await provider.CloseVoiceSessionAsync(session.ProviderSessionId, default);
            await media;
        }
    }

    [Fact]
    public void A_model_output_without_a_decision_is_diagnosed_by_kind_never_by_content()
    {
        var gpt = new VoiceInferenceTarget("codex", "m", null);
        var json = new VoiceInferenceTarget("claude-code", "m", null);
        const CapabilityInvoker.VoiceInferenceKind turn = CapabilityInvoker.VoiceInferenceKind.Conversation;
        Assert.Equal("empty", CapabilityInvoker.DiagnoseVoiceFailure(gpt, "  ", turn));
        Assert.Equal("empty", CapabilityInvoker.DiagnoseVoiceFailure(json, null, turn));
        Assert.Equal("invalid_format", CapabilityInvoker.DiagnoseVoiceFailure(gpt, "{\"x\":1}", turn));
        Assert.Equal("unparseable", CapabilityInvoker.DiagnoseVoiceFailure(json, "Sure, here you go.", turn));
        Assert.Equal("schema_invalid", CapabilityInvoker.DiagnoseVoiceFailure(json, "{\"route\":\"nope\",\"text\":\"x\"}", turn));
    }

    [Fact]
    public void The_listening_rule_is_narrowed_for_one_to_one_calls_and_unchanged_for_rooms()
    {
        var target = new VoiceInferenceTarget("codex", "m", null);
        VoiceHistoryMessage[] messages = [new("user", "Hi.")];

        foreach (var parallel in new[] { true, false })
        {
            var oneToOne = PromptFor(room: false, parallel);
            Assert.Contains("a statement, news, a story or a correction addressed to you gets a short reply", oneToOne);
            Assert.DoesNotContain("need no reply", oneToOne);
            Assert.DoesNotContain(VoiceCallPrompts.RoomCallMarker, oneToOne);

            var room = PromptFor(room: true, parallel);
            Assert.Contains(VoiceCallPrompts.RoomCallMarker, room);
            Assert.DoesNotContain("gets a short reply, even when it asks nothing", room);
        }
        Assert.Contains("Stay quiet for speech addressed elsewhere", PromptFor(room: true, parallel: true));
        Assert.Contains("or need no reply, choose to listen", PromptFor(room: true, parallel: false));

        var oneToOneOutput = CapabilityInvoker.VoiceGenerateRequest(target, PromptFor(false, true), messages,
            CapabilityInvoker.VoiceInferenceKind.Conversation).System!;
        Assert.Contains("addressed to you gets a short spoken reply", oneToOneOutput);
        Assert.DoesNotContain("need no reply at all", oneToOneOutput);
        var roomOutput = CapabilityInvoker.VoiceGenerateRequest(target, PromptFor(true, true), messages,
            CapabilityInvoker.VoiceInferenceKind.Conversation).System!;
        Assert.Contains("need no reply at all", roomOutput);
        Assert.DoesNotContain("addressed to you gets a short spoken reply", roomOutput);
    }

    private static string PromptFor(bool room, bool parallel)
    {
        var calls = new FakeCalls { Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(null) };
        var conversation = Make(calls, room, parallel);
        conversation.ChooseAsync("Hello there.", 0, CancellationToken.None).GetAwaiter().GetResult();
        return calls.SystemPrompts[^1];
    }

    private static PipelineConversation Make(FakeCalls calls, bool room, bool parallel,
        IReadOnlyList<VoiceHistoryMessage>? history = null)
        => new(calls, new VoiceSessionCreateRequest("vs_test", "offer", "pipeline", "tts-test/Serena", "Be Nova.", null!, history)
        {
            CallAuthorization = new FakeAuthorization(),
            ParallelConversation = parallel,
            RoomAgentName = room ? "Nova" : null,
        }, VoicePipelineSettings.From(Config()), null, new ManualClock());

    [Fact]
    public async Task Earlier_unanswered_turns_are_answered_together_with_the_newest_one()
    {
        var calls = new FakeCalls { Decide = (_, _) => Task.FromResult<VoiceConversationDecision?>(null) };
        await using var conversation = Make(calls, room: false, parallel: true);
        await conversation.ChooseAsync("It's your turn to speak.", 0, CancellationToken.None, earlierTurns: ["Hello."]);
        var withEarlier = calls.SystemPrompts[^1];
        Assert.Contains("some are still unanswered. Respond to the unanswered remarks together with the newest one", withEarlier);
        Assert.Contains("\"hello\", \"are you there\" or \"your turn\"", withEarlier);
        Assert.Contains("waiting for an answer to what they said before", withEarlier);
        Assert.Contains("A clear correction or change of subject takes precedence.", withEarlier);

        await conversation.ChooseAsync("How are you?", 0, CancellationToken.None);
        Assert.DoesNotContain("several things since you last spoke", calls.SystemPrompts[^1]);
    }

    // The 22 Dec 2026 call, seeded as Nova sees it. Written for the live replay (system + messages, same shape as replay6.json).
    private static readonly (string Role, string Content)[] History =
    [
        ("assistant", "Of course, Laurent. 💜"),
        ("user", "I like you a bit. :)"),
        ("assistant", "I like you a bit too, Laurent. Maybe a smidge. :)"),
        ("user", "[Earlier conversation above, last message at 21:25. This voice call started at 21:47, 22 min later.]"),
        ("user", "Just for the pleasure to talk with you."),
        ("assistant", "I’m glad you’re here, Laurent. I like talking with you too."),
        ("user", "It was a fun evening."),
        ("assistant", "I’m glad it was, Laurent."),
        ("user", "Ah, why don't you know? Why don't you search?"),
        ("assistant", "Verified result (source text): You put a brass star on your first real tree. I played with the lights while you took pictures, and Tinder and Titan ended up together in the blanket fort. Then we put on Beegie Adair, set the lights to mauve and warm gold, and talked about your mom."),
    ];

    private const string TwoSentences = "And in the meantime, you were working on some video games, improving the water, improving the biomes.\n"
        + "And you were also working with Workspace and now you're making a video.";

    [Fact]
    public async Task Fast_reply_fixtures_for_the_live_replay_are_written()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "voice-fixtures");
        Directory.CreateDirectory(directory);
        var target = new VoiceInferenceTarget("codex", "gpt-6-luna", "medium");

        async Task WriteAsync(string name, Func<PipelineConversation, Task> turn)
        {
            var calls = new FakeCalls();
            IReadOnlyList<VoiceHistoryMessage>? seen = null;
            calls.Decide = (messages, _) => { seen = messages; return Task.FromResult<VoiceConversationDecision?>(null); };
            await using var conversation = Make(calls, room: false, parallel: true,
                [.. History.Select(item => new VoiceHistoryMessage(item.Role, item.Content))]);
            await turn(conversation);
            var system = calls.SystemPrompts[^1];
            var request = CapabilityInvoker.VoiceGenerateRequest(target, system, seen!, CapabilityInvoker.VoiceInferenceKind.Conversation);
            var fixture = new
            {
                note = "system = the pipeline's fast-reply system prompt; systemWithOutputRules = what the codex model receives (system + output rules). "
                    + "The clock line is the test's fixed clock. maxTokens as sent by RedCompute.",
                model = target.Model, effort = target.Effort, maxTokens = request.MaxTokens,
                system, systemWithOutputRules = request.System,
                messages = seen!.Select(message => new { role = message.Role, content = message.Content }),
            };
            File.WriteAllText(Path.Combine(directory, name),
                JsonSerializer.Serialize(fixture, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }

        await WriteAsync("fast-reply-two-sentences.json",
            conversation => conversation.ChooseAsync(TwoSentences, 0, CancellationToken.None));
        await WriteAsync("fast-reply-hello-your-turn.json", async conversation =>
        {
            conversation.Remember("user", TwoSentences); // the two sentences were committed and remembered unanswered
            await conversation.ChooseAsync("It's your turn to speak.", 0, CancellationToken.None, earlierTurns: ["Hello."]);
        });

        var two = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "fast-reply-two-sentences.json")));
        Assert.Equal(TwoSentences, two.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
        var hello = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "fast-reply-hello-your-turn.json")));
        var tail = hello.RootElement.GetProperty("messages").EnumerateArray().TakeLast(3)
            .Select(message => message.GetProperty("content").GetString()).ToArray();
        Assert.Equal([TwoSentences, "Hello.", "It's your turn to speak."], tail);
        Assert.Contains("still unanswered", hello.RootElement.GetProperty("system").GetString());
    }
}
