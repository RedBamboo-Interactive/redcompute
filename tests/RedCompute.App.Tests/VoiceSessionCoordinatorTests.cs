using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedCompute.App.Tests.VoicePipeline;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.App.Services.SessionBindings;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class VoiceSessionCoordinatorTests
{
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Only_mutual_exact_result_support_authorizes_hybrid_inference(
        bool voiceSupports, bool boundSessionSupports, bool clientAccepts)
    {
        var coordinator = NewCoordinator(new RecordingHandler());
        var provider = new FakeVoiceProvider
        {
            SupportsExactTurnResults = voiceSupports,
            InferenceTarget = new("fixture", "fixture-model", null),
        };
        var created = await coordinator.CreateAsync(provider, Start("offer") with
        {
            AcceptsExactTurnResults = clientAccepts,
        }, default, boundSessionSupports);
        bool serverSupports = voiceSupports && boundSessionSupports;
        Assert.Equal(serverSupports, created.SupportsExactTurnResults);
        var request = Assert.IsType<VoiceSessionCreateRequest>(provider.Request);
        var grant = Assert.IsType<VoiceCallGrant>(coordinator.Authorize(request.CallAuthorization));
        Assert.Equal(serverSupports && clientAccepts, request.AcceptsExactTurnResults);
        Assert.Equal(serverSupports && clientAccepts ? provider.InferenceTarget : null, grant.InferenceTarget);
        await coordinator.CloseAsync(created.Session.Id, "user-1", false, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Selected_talk_target_is_pinned_only_for_exact_result_calls(bool supportsExactResults)
    {
        var provider = new FakeVoiceProvider
        {
            SupportsExactTurnResults = true,
            InferenceTarget = new("fixture", "fast-model", "low"),
        };
        var coordinator = NewCoordinator(new RecordingHandler());
        var selected = new VoiceInferenceTarget("fixture", "deep-model", "high");
        var created = await coordinator.CreateAsync(provider, Start("offer") with
        {
            AcceptsExactTurnResults = true,
            TalkInferenceTarget = selected,
        }, default, supportsExactResults);

        var grant = Assert.IsType<VoiceCallGrant>(coordinator.Authorize(provider.Request!.CallAuthorization));
        Assert.Equal(supportsExactResults ? selected : null, grant.InferenceTarget);
        Assert.Equal("fast-model", provider.InferenceTarget.Model);
        await coordinator.CloseAsync(created.Session.Id, "user-1", false, default);
    }

    [Theory]
    [InlineData("codex", true, null, "owner", true)]
    [InlineData("codex", false, null, "owner", false)]
    [InlineData("codex", true, "paired-node", "owner", false)]
    [InlineData("codex", true, null, "someone-else", false)]
    [InlineData("claude-code", false, null, "owner", false)]
    [InlineData("opencode", false, null, "owner", false)]
    public async Task Exact_result_admission_uses_the_authorized_canonical_binding(
        string canonicalProvider, bool canStamp, string? node, string actor, bool expected)
    {
        using var runtime = new SessionRecoveryTests.Fixture("completed");
        runtime.Runtime.Info = new()
        {
            Id = "session", Provider = canonicalProvider, UserId = "owner", NodeId = node,
            ProjectName = "Test", ProjectPath = ".", Status = SessionStatus.Idle,
        };
        runtime.Runtime.ExtraCapabilities = canStamp ? SessionCapabilities.ExactTurnResults : SessionCapabilities.None;
        var bindings = new SessionBindingCommands(runtime.Registry, new SessionBindingTranscriptRoutes(runtime.Store));
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", actor)], "signed")),
        };
        bool supports = VoiceSessionEndpoints.BoundSessionSupportsExactTurnResults(context, "session", bindings, null, null);
        Assert.Equal(expected, supports);
        Assert.False(VoiceSessionEndpoints.BoundSessionSupportsExactTurnResults(context, "unknown", bindings, null, null));

        var coordinator = NewCoordinator(new RecordingHandler());
        var voice = new FakeVoiceProvider
        {
            SupportsExactTurnResults = true,
            InferenceTarget = new("ollama-local", "fixture", null),
        };
        var call = await coordinator.CreateAsync(voice,
            Start("offer") with { AiSessionId = "session", AcceptsExactTurnResults = true }, default, supports);
        Assert.Equal(expected, call.SupportsExactTurnResults);
        Assert.Equal(expected, voice.Request!.AcceptsExactTurnResults);
        Assert.Equal(expected ? voice.InferenceTarget : null, coordinator.Authorize(voice.Request.CallAuthorization)!.InferenceTarget);
        await coordinator.CloseAsync(call.Session.Id, "user-1", false, default);
    }

    [Fact]
    public async Task Speaker_change_finalizes_one_stable_user_utterance()
    {
        var callbacks = new RecordingHandler();
        var provider = new FakeVoiceProvider();
        var coordinator = NewCoordinator(callbacks);

        var created = await coordinator.CreateAsync(provider,
            Start("offer"), CancellationToken.None);
        await provider.Emit(new("session.input_transcript.delta", "in-1", "Hello ", 10, 30));
        await provider.Emit(new("session.input_transcript.delta", "in-2", "Nova", 30, 50));
        await provider.Emit(new("session.output_transcript.delta", "out-1", "Hi", 60, 80));

        var utterance = callbacks.Bodies.Single(body => body.GetProperty("type").GetString() == "voice.utterance.finalized");
        var data = utterance.GetProperty("data");
        Assert.Equal("user", data.GetProperty("role").GetString());
        Assert.Equal("Hello Nova", data.GetProperty("content").GetString());
        Assert.Equal($"voice:{created.Session.Id}:1:user", data.GetProperty("messageUid").GetString());
        Assert.Equal(10, data.GetProperty("startMs").GetInt64());
        Assert.Equal(50, data.GetProperty("endMs").GetInt64());
    }

    [Fact]
    public async Task Delegation_finalizes_user_text_and_duplicate_provider_event_is_idempotent()
    {
        var callbacks = new RecordingHandler();
        var provider = new FakeVoiceProvider();
        var coordinator = NewCoordinator(callbacks);
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        await provider.Emit(new("session.input_transcript.delta", "in-1", "Turn on the lights", 10, 90));
        var delegated = new VoiceProviderEvent("session.delegation.created", "delegate-event",
            DelegationId: "item_123", OffsetMs: 100);
        await provider.Emit(delegated);
        await provider.Emit(delegated);

        var utterances = callbacks.Bodies.Where(body => body.GetProperty("type").GetString() == "voice.utterance.finalized").ToList();
        var delegations = callbacks.Bodies.Where(body => body.GetProperty("type").GetString() == "voice.delegation.created").ToList();
        Assert.Single(utterances);
        Assert.Single(delegations);
        Assert.Equal($"voice:{created.Session.Id}:item_123:user",
            utterances[0].GetProperty("data").GetProperty("messageUid").GetString());
        Assert.Equal("item_123", delegations[0].GetProperty("data").GetProperty("delegationId").GetString());
    }

    [Fact]
    public async Task Delegation_update_and_close_are_idempotent()
    {
        var provider = new FakeVoiceProvider();
        var coordinator = NewCoordinator(new RecordingHandler());
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        var update = new VoiceDelegationUpdate("result-1", "commentary", "Done.");
        Assert.True(await coordinator.UpdateDelegationAsync(created.Session.Id, "item_1", update,
            "user-1", false, CancellationToken.None));
        Assert.True(await coordinator.UpdateDelegationAsync(created.Session.Id, "item_1", update,
            "user-1", false, CancellationToken.None));
        Assert.Single(provider.Updates);

        Assert.True(await coordinator.CloseAsync(created.Session.Id, "user-1", false, CancellationToken.None));
        Assert.True(await coordinator.CloseAsync(created.Session.Id, "user-1", false, CancellationToken.None));
        Assert.Equal(1, provider.CloseCount);
        Assert.Equal("closed", coordinator.Get(created.Session.Id, "user-1")!.State);
        Assert.Null(coordinator.Get(created.Session.Id, "someone-else"));
    }

    [Fact]
    public async Task Concurrent_close_calls_share_one_provider_drain()
    {
        var provider = new FakeVoiceProvider { HoldClose = true };
        var coordinator = NewCoordinator(new RecordingHandler());
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        var first = coordinator.CloseAsync(created.Session.Id, "user-1", false, CancellationToken.None);
        await provider.CloseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = coordinator.CloseAsync(created.Session.Id, "user-1", false, CancellationToken.None);

        Assert.Equal(1, provider.CloseCount);
        Assert.False(second.IsCompleted);
        provider.ReleaseClose.TrySetResult();

        Assert.True(await first);
        Assert.True(await second);
        Assert.Equal(1, provider.CloseCount);
        Assert.Equal("closed", coordinator.Get(created.Session.Id, "user-1")!.State);
    }

    [Fact]
    public async Task Spoken_delegation_result_is_correlated_as_delivery_not_a_second_answer()
    {
        var callbacks = new RecordingHandler();
        var provider = new FakeVoiceProvider();
        var coordinator = NewCoordinator(callbacks);
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        Assert.True(await coordinator.UpdateDelegationAsync(created.Session.Id, "item_1",
            new("result-1", "commentary", "Verified result"), "user-1", false, CancellationToken.None));
        await provider.Emit(new("session.output_transcript.delta", "out-1", "It's done.", 100, 200));
        await provider.Emit(new("session.input_transcript.delta", "in-1", "Thanks", 220, 300));

        var delivery = callbacks.Bodies.Single(body => body.GetProperty("type").GetString() == "voice.utterance.finalized");
        Assert.Equal("assistant", delivery.GetProperty("data").GetProperty("role").GetString());
        Assert.Equal("item_1", delivery.GetProperty("data").GetProperty("delegationId").GetString());
    }

    [Fact]
    public async Task Explicit_speech_ownership_survives_interleaved_deliveries_and_retries()
    {
        var callbacks = new RecordingHandler();
        var provider = new FakeVoiceProvider();
        var coordinator = NewCoordinator(callbacks);
        var call = await coordinator.CreateAsync(provider, Start("offer"), default);
        await provider.Emit(new("session.input_transcript.delta", "in-deep", "Check it.", DelegationId: "task-1")
            { UtteranceId = "deep", TranscriptFinal = true });
        await provider.Emit(new("session.delegation.created", "delegate", DelegationId: "task-1") { UtteranceId = "deep" });
        await provider.Emit(new("session.input_transcript.delta", "in-direct", "Hello again.")
            { UtteranceId = "direct", TranscriptFinal = true });
        await provider.Emit(new("session.output_transcript.delta", "part-1", "Hi, good to hear you. ")
            { UtteranceId = "direct", SpeechId = "speech-direct" });
        await coordinator.UpdateDelegationAsync(call.Session.Id, "task-1",
            new("result", "commentary", "The task is done."), "user-1", false, default);
        await provider.Emit(new("session.output_transcript.ended", "cut")
            { UtteranceId = "direct", SpeechId = "speech-direct", TranscriptReason = "barge_in" });
        var delivery = new VoiceProviderEvent("session.output_transcript.delta", "result-delivered", "The task is done.",
            DelegationId: "task-1") { UtteranceId = "deep", SpeechId = "speech-deep", TranscriptFinal = true };
        await provider.Emit(delivery);
        await provider.Emit(delivery);
        await coordinator.CloseAsync(call.Session.Id, "user-1", false, default);

        var transcripts = callbacks.Bodies.Where(b => b.GetProperty("type").GetString() == "voice.utterance.finalized")
            .Select(b => b.GetProperty("data")).ToArray();
        Assert.Equal(4, transcripts.Length);
        Assert.Equal($"voice:{call.Session.Id}:task-1:user", transcripts[0].GetProperty("messageUid").GetString());
        Assert.Equal($"voice:{call.Session.Id}:direct:user", transcripts[1].GetProperty("messageUid").GetString());
        Assert.Equal($"voice:{call.Session.Id}:direct:assistant", transcripts[2].GetProperty("messageUid").GetString());
        Assert.Equal("barge_in", transcripts[2].GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, transcripts[2].GetProperty("delegationId").ValueKind);
        Assert.Equal("task-1", transcripts[3].GetProperty("delegationId").GetString());
        Assert.Equal("deep", transcripts[3].GetProperty("utteranceId").GetString());
    }

    [Fact]
    public async Task Delegation_result_marks_an_assistant_utterance_that_was_already_open()
    {
        var callbacks = new RecordingHandler();
        var provider = new FakeVoiceProvider();
        var coordinator = NewCoordinator(callbacks);
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        await provider.Emit(new("session.output_transcript.delta", "out-1", "Let me check. ", 100, 180));
        Assert.True(await coordinator.UpdateDelegationAsync(created.Session.Id, "item_1",
            new("result-1", "commentary", "Verified result"), "user-1", false, CancellationToken.None));
        await provider.Emit(new("session.output_transcript.delta", "out-2", "It's Wednesday.", 180, 260));
        await provider.Emit(new("session.input_transcript.delta", "in-1", "Thanks", 280, 340));

        var delivery = callbacks.Bodies.Single(body =>
            body.GetProperty("type").GetString() == "voice.utterance.finalized"
            && body.GetProperty("data").GetProperty("role").GetString() == "assistant");
        Assert.Equal("Let me check. It's Wednesday.", delivery.GetProperty("data").GetProperty("content").GetString());
        Assert.Equal("item_1", delivery.GetProperty("data").GetProperty("delegationId").GetString());
    }

    [Fact]
    public async Task Failed_delegation_update_rolls_back_spoken_delivery_correlation()
    {
        var callbacks = new RecordingHandler();
        var provider = new FakeVoiceProvider { FailUpdates = true };
        var coordinator = NewCoordinator(callbacks);
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.UpdateDelegationAsync(
            created.Session.Id, "item_1", new("result-1", "commentary", "Verified result"),
            "user-1", false, CancellationToken.None));
        await provider.Emit(new("session.output_transcript.delta", "out-1", "A casual answer.", 100, 200));
        await provider.Emit(new("session.input_transcript.delta", "in-1", "Thanks", 220, 300));

        var assistant = callbacks.Bodies.Single(body =>
            body.GetProperty("type").GetString() == "voice.utterance.finalized"
            && body.GetProperty("data").GetProperty("role").GetString() == "assistant");
        Assert.Equal(JsonValueKind.Null, assistant.GetProperty("data").GetProperty("delegationId").ValueKind);
    }

    [Fact]
    public async Task Rejected_delegation_update_rolls_back_spoken_delivery_correlation()
    {
        var callbacks = new RecordingHandler();
        var provider = new FakeVoiceProvider();
        var coordinator = NewCoordinator(callbacks);
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        Assert.True(await coordinator.UpdateDelegationAsync(created.Session.Id, "item_1",
            new("result-1", "commentary", "Verified result"), "user-1", false, CancellationToken.None));
        await provider.Emit(new("error", "provider-error", ErrorCode: "invalid_request_error",
            ErrorMessage: "Rejected", ClientEventId: "result-1"));
        await provider.Emit(new("session.output_transcript.delta", "out-1", "A casual answer.", 100, 200));
        await provider.Emit(new("session.input_transcript.delta", "in-1", "Thanks", 220, 300));

        var assistant = callbacks.Bodies.Single(body =>
            body.GetProperty("type").GetString() == "voice.utterance.finalized"
            && body.GetProperty("data").GetProperty("role").GetString() == "assistant");
        Assert.Equal(JsonValueKind.Null, assistant.GetProperty("data").GetProperty("delegationId").ValueKind);
    }

    [Fact]
    public async Task Idle_watchdog_closes_the_exact_provider_session_once()
    {
        var now = new DateTimeOffset(2026, 10, 12, 16, 0, 0, TimeSpan.Zero);
        var provider = new FakeVoiceProvider();
        var coordinator = new VoiceSessionCoordinator(
            new HttpClient(new RecordingHandler()), (_, _) => { }, "http://127.0.0.1:18804",
            idleTimeout: TimeSpan.FromMinutes(1),
            watchdogInterval: TimeSpan.FromHours(1), utcNow: () => now);
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        Assert.False(await coordinator.ExpireIfInactiveAsync(created.Session.Id, now.AddSeconds(59)));
        Assert.True(await coordinator.ExpireIfInactiveAsync(created.Session.Id, now.AddSeconds(61)));
        Assert.True(await coordinator.ExpireIfInactiveAsync(created.Session.Id, now.AddSeconds(62)));

        Assert.Equal(1, provider.CloseCount);
        var snapshot = coordinator.Get(created.Session.Id, "user-1");
        Assert.Equal("closed", snapshot!.State);
        Assert.Equal("idle_timeout", snapshot.ErrorCode);
    }

    [Fact(Timeout = 30_000)]
    public async Task Exact_Sol_result_after_idle_budget_reaches_the_pipeline_once()
    {
        const string answer = "The first calendar is clearer.";
        var now = new DateTimeOffset(2026, 12, 11, 18, 48, 41, TimeSpan.Zero);
        var callbacks = new RecordingHandler();
        var coordinator = new VoiceSessionCoordinator(
            new HttpClient(callbacks), (_, _) => { }, "http://127.0.0.1:18804",
            watchdogInterval: TimeSpan.FromHours(1), utcNow: () => now);
        var calls = new FakeCalls { SttDefaultText = "Compare the two calendars." };
        using var peer = new FakePeer();
        var provider = VoicePipelineTestKit.NewProvider(VoicePipelineTestKit.Config(), _ => { }, calls, _ => peer);
        await provider.StartAsync();
        var call = await coordinator.CreateAsync(provider, Start("offer") with
        {
            Model = provider.DefaultModel,
            Voice = "tts-test/Serena",
            AcceptsExactTurnResults = true,
        }, default, boundSessionSupportsExactTurnResults: true);
        try
        {
            Assert.True(await VoicePipelineTestKit.UntilAsync(
                () => coordinator.Get(call.Session.Id, "user-1")?.State == "connected"));
            peer.Say();
            string? delegationId = null;
            Assert.True(await VoicePipelineTestKit.UntilAsync(() =>
            {
                lock (callbacks.Bodies)
                {
                    foreach (var body in callbacks.Bodies.Where(
                        body => body.GetProperty("type").GetString() == "voice.delegation.created"))
                        delegationId = body.GetProperty("data").GetProperty("delegationId").GetString();
                    return delegationId is not null;
                }
            }));

            now = now.AddSeconds(64);
            Assert.False(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now));

            var update = new VoiceDelegationUpdate("result-1", "commentary", answer);
            Assert.True(await coordinator.UpdateDelegationAsync(call.Session.Id, delegationId!, update,
                "user-1", false, default));
            Assert.True(await coordinator.UpdateDelegationAsync(call.Session.Id, delegationId!, update,
                "user-1", false, default));
            Assert.True(await VoicePipelineTestKit.UntilAsync(() =>
                peer.Sent.Any(message => message.Contains(answer, StringComparison.Ordinal))));
            Assert.Single(peer.Sent, message => message.Contains(answer, StringComparison.Ordinal));
            Assert.Equal([answer], calls.SpokenTexts);

            Assert.False(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now.AddSeconds(59)));
            Assert.True(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now.AddSeconds(61)));
            Assert.Equal("idle_timeout", coordinator.Get(call.Session.Id, "user-1")!.ErrorCode);
        }
        finally { await coordinator.CloseAsync(call.Session.Id, "user-1", false, default); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a Claude session: a silent lookup of more than a minute must not hang up on the person
    public async Task Remaining_Sol_handoffs_protect_the_call_until_the_last_one_settles(bool exactTurns)
    {
        var now = new DateTimeOffset(2026, 12, 11, 18, 48, 41, TimeSpan.Zero);
        var provider = new FakeVoiceProvider { SupportsExactTurnResults = true };
        var coordinator = new VoiceSessionCoordinator(
            new HttpClient(new RecordingHandler()), (_, _) => { }, "http://127.0.0.1:18804",
            watchdogInterval: TimeSpan.FromHours(1), utcNow: () => now);
        var call = await coordinator.CreateAsync(provider, Start("offer") with { AcceptsExactTurnResults = true },
            default, boundSessionSupportsExactTurnResults: exactTurns);
        await provider.Emit(new("session.delegation.created", "first", DelegationId: "task-1"));
        await provider.Emit(new("session.delegation.created", "second", DelegationId: "task-2"));

        Assert.True(await coordinator.UpdateDelegationAsync(call.Session.Id, "task-1",
            new("failure", "failed", "Unavailable"), "user-1", false, default));
        Assert.True(await coordinator.UpdateDelegationAsync(call.Session.Id, "task-2",
            new("progress", "progress", "Checking"), "user-1", false, default));
        now = now.AddSeconds(64);
        Assert.False(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now));

        await provider.Emit(new("session.delegation.cancelled", "cancelled", DelegationId: "task-2"));
        Assert.False(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now.AddSeconds(59)));
        Assert.True(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now.AddSeconds(61)));
        Assert.Equal(1, provider.CloseCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_silent_Sol_handoff_cannot_extend_explicit_close_or_keep_a_forgotten_call_open(bool explicitClose)
    {
        var now = new DateTimeOffset(2026, 12, 11, 18, 48, 41, TimeSpan.Zero);
        var provider = new FakeVoiceProvider { SupportsExactTurnResults = true };
        var coordinator = new VoiceSessionCoordinator(
            new HttpClient(new RecordingHandler()), (_, _) => { }, "http://127.0.0.1:18804",
            watchdogInterval: TimeSpan.FromHours(1), utcNow: () => now);
        var call = await coordinator.CreateAsync(provider, Start("offer") with { AcceptsExactTurnResults = true },
            default, boundSessionSupportsExactTurnResults: true);
        await provider.Emit(new("session.delegation.created", "handoff", DelegationId: "task"));

        if (explicitClose)
            Assert.True(await coordinator.CloseAsync(call.Session.Id, "user-1", false, default));
        else
        {
            Assert.False(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now.AddMinutes(15).AddSeconds(-1)));
            Assert.True(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now.AddMinutes(15)));
            Assert.Equal("idle_timeout", coordinator.Get(call.Session.Id, "user-1")!.ErrorCode);
        }

        Assert.Equal(1, provider.CloseCount);
        Assert.False(await coordinator.UpdateDelegationAsync(call.Session.Id, "task",
            new("late", "commentary", "Late result"), "user-1", false, default));
        Assert.Empty(provider.Updates);
    }

    [Fact]
    public async Task An_active_call_has_no_maximum_duration_and_closes_only_once_idle()
    {
        var start = new DateTimeOffset(2026, 12, 30, 0, 45, 0, TimeSpan.Zero);
        var now = start;
        var provider = new FakeVoiceProvider();
        var coordinator = new VoiceSessionCoordinator(
            new HttpClient(new RecordingHandler()), (_, _) => { }, "http://127.0.0.1:18804",
            watchdogInterval: TimeSpan.FromHours(1), utcNow: () => now);
        var created = await coordinator.CreateAsync(provider, Start("offer"), CancellationToken.None);

        // Three hours of talking, one exchange every 50 seconds: far past the old 15 and 20 minute limits.
        for (var turn = 1; now < start.AddHours(3); turn++)
        {
            now = now.AddSeconds(50);
            Assert.False(await coordinator.ExpireIfInactiveAsync(created.Session.Id, now));
            await provider.Emit(new("session.input_transcript.delta", $"active-{turn}", "Still here", 1, 2));
        }
        Assert.Equal(0, provider.CloseCount);

        Assert.False(await coordinator.ExpireIfInactiveAsync(created.Session.Id, now.AddSeconds(59)));
        Assert.True(await coordinator.ExpireIfInactiveAsync(created.Session.Id, now.AddSeconds(60)));
        Assert.Equal(1, provider.CloseCount);
        Assert.Equal("idle_timeout", coordinator.Get(created.Session.Id, "user-1")!.ErrorCode);
    }

    [Fact]
    public async Task A_Sol_handoff_that_keeps_reporting_is_never_cut()
    {
        var now = new DateTimeOffset(2026, 12, 30, 0, 45, 0, TimeSpan.Zero);
        var provider = new FakeVoiceProvider { SupportsExactTurnResults = true };
        var coordinator = new VoiceSessionCoordinator(
            new HttpClient(new RecordingHandler()), (_, _) => { }, "http://127.0.0.1:18804",
            watchdogInterval: TimeSpan.FromHours(1), utcNow: () => now);
        var call = await coordinator.CreateAsync(provider, Start("offer") with { AcceptsExactTurnResults = true },
            default, boundSessionSupportsExactTurnResults: true);
        await provider.Emit(new("session.delegation.created", "handoff", DelegationId: "task"));

        for (var step = 1; step <= 6; step++)
        {
            now = now.AddMinutes(9);
            Assert.False(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now));
            Assert.True(await coordinator.UpdateDelegationAsync(call.Session.Id, "task",
                new($"progress-{step}", "progress", "Checking"), "user-1", false, default));
        }

        Assert.Equal(0, provider.CloseCount);
    }

    [Fact]
    public async Task A_spoken_interim_counts_as_activity_and_reaches_the_provider_once()
    {
        var now = new DateTimeOffset(2026, 12, 30, 0, 45, 0, TimeSpan.Zero);
        var provider = new FakeVoiceProvider();
        var coordinator = new VoiceSessionCoordinator(
            new HttpClient(new RecordingHandler()), (_, _) => { }, "http://127.0.0.1:18804",
            watchdogInterval: TimeSpan.FromHours(1), utcNow: () => now);
        var call = await coordinator.CreateAsync(provider, Start("offer"), default);
        await provider.Emit(new("session.delegation.created", "work", DelegationId: "task"));

        now = now.AddSeconds(50);
        var interim = new VoiceDelegationUpdate("spoken:vs:task:row-1", "spoken", "Hang on, let me look.");
        Assert.True(await coordinator.UpdateDelegationAsync(call.Session.Id, "task", interim, "user-1", false, default));
        Assert.True(await coordinator.UpdateDelegationAsync(call.Session.Id, "task", interim, "user-1", false, default));
        Assert.Single(provider.Updates);

        Assert.False(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now.AddSeconds(59)));
        Assert.True(await coordinator.ExpireIfInactiveAsync(call.Session.Id, now.AddSeconds(60)));
    }

    [Fact]
    public async Task Every_callback_asks_for_a_current_access_token()
    {
        var callbacks = new RecordingHandler();
        var provider = new FakeVoiceProvider();
        var token = "first";
        await NewCoordinator(callbacks).CreateAsync(provider,
            Start("offer") with { CallbackAccessToken = () => token }, CancellationToken.None);

        await provider.Emit(new("session.started", "started-1"));
        token = "renewed";
        await provider.Emit(new("session.delegation.created", "handoff", DelegationId: "task"));

        Assert.Equal(["Bearer first", "Bearer renewed"], callbacks.Authorization);
    }

    [Fact]
    public async Task Callback_retries_keep_the_voice_sessions_admission_identity()
    {
        var callbacks = new RecordingHandler();
        var client = new HttpClient(callbacks);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer unrelated-before");
        var provider = new FakeVoiceProvider();
        var coordinator = new VoiceSessionCoordinator(
            client, (_, _) => { }, "http://127.0.0.1:18804");
        await coordinator.CreateAsync(provider, Start("offer") with
        {
            CallbackAccessToken = () => "voice-session-token",
        }, CancellationToken.None);

        client.DefaultRequestHeaders.Remove("Authorization");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer unrelated-after");
        await provider.Emit(new("session.input_transcript.delta", "in-1", "Hello", 10, 20));
        await provider.Emit(new("session.output_transcript.delta", "out-1", "Hi", 30, 40));

        Assert.NotEmpty(callbacks.Authorization);
        Assert.All(callbacks.Authorization, value => Assert.Equal("Bearer voice-session-token", value));
    }

    private static VoiceSessionCoordinator NewCoordinator(RecordingHandler handler)
        => new(new HttpClient(handler), (_, _) => { }, "http://127.0.0.1:18804");

    private static VoiceSessionStart Start(string offer) => new(
        offer, "gpt-live-1", "marin", "Be Nova.", "discussion-1", "ai-session-1",
        new JobProvenance(
            JobProvenance.CurrentSchemaVersion,
            new JobOrigin("redleaf", new JobAppReference("app", "nova", null, "Nova"),
                new JobEntrypoint("http", "/voice", "POST")),
            new JobActor("agent", "Nova", EntityId: "agent-1"),
            new JobBeneficiary("user", "user-1", "Laurent"),
            [new JobContextReference("discussion", "discussion-1")],
            new JobTrace(), JobProvenanceAssurance.Verified, DateTimeOffset.UtcNow));

    private sealed class FakeVoiceProvider : IVoiceSessionProvider
    {
        private Func<VoiceProviderEvent, Task>? _events;
        public string VoiceProviderId => "fake-live";
        public string DefaultModel => "fake-model";
        public string DefaultVoice => "fake-voice";
        public bool SupportsExactTurnResults { get; init; }
        public VoiceInferenceTarget? InferenceTarget { get; init; }
        public VoiceSessionCreateRequest? Request { get; private set; }
        public List<VoiceDelegationUpdate> Updates { get; } = [];
        public int CloseCount { get; private set; }
        public bool HoldClose { get; init; }
        public bool FailUpdates { get; init; }
        public TaskCompletionSource CloseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseClose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<VoiceSessionCreateResult> CreateVoiceSessionAsync(VoiceSessionCreateRequest request,
            Func<VoiceProviderEvent, Task> onEvent, CancellationToken ct)
        {
            _events = onEvent;
            Request = request;
            return Task.FromResult(new VoiceSessionCreateResult("provider-1", "answer"));
        }

        public Task SendDelegationUpdateAsync(string providerSessionId, string delegationId,
            VoiceDelegationUpdate update, CancellationToken ct)
        {
            if (FailUpdates) throw new InvalidOperationException("simulated provider update failure");
            Updates.Add(update);
            return Task.CompletedTask;
        }

        public async Task CloseVoiceSessionAsync(string providerSessionId, CancellationToken ct)
        {
            CloseCount++;
            CloseStarted.TrySetResult();
            if (HoldClose) await ReleaseClose.Task.WaitAsync(ct);
        }

        public Task Emit(VoiceProviderEvent evt) => _events!(evt);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<JsonElement> Bodies { get; } = [];
        public List<string?> Authorization { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies)
            {
                Bodies.Add(JsonDocument.Parse(json).RootElement.Clone());
                Authorization.Add(request.Headers.Authorization?.ToString());
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
