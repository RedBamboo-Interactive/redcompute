using System.Net;
using System.Text.Json;
using RedCompute.App.Services;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

// 2026-12-19, worker 022c10e23848 delegated by e8a6dd0b: a restart continuation ended with a background
// `gpu_lock.py --wait` still running behind a lock whose holder the restart had killed. RedCompute reported
// that turn (backgroundTasksRunning=1) and re-armed. The task never ended, so the quiescence report never
// fired; Laurent typed into the worker three times and its answers ("I'm blocked") reached him only. The
// supervisor learned nothing for 90 minutes. These tests replay that sequence through the real durable
// registration, queue store and turn ledger.
public sealed class DelegationStallReportTests
{
    private const string CompleteUrl = "http://localhost/complete";

    // ===== Person turns ===================================================================================

    [Fact]
    public async Task A_person_turn_on_a_session_armed_for_its_background_wake_is_reported_with_its_answer()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await DelegatedTurnEndedInBackground(f);

        // Laurent types into the worker from Code. Nothing registered this input.
        await PersonTurn(f, callbacks, "person-1", "I'm blocked on the GPU lock; I need your OK to break it.");

        Assert.Equal(2, payloads.Count);
        var person = payloads[1];
        Assert.Equal("person", person.GetProperty("trigger").GetString());
        Assert.Equal("prompt", person.GetProperty("callbackId").GetString());
        Assert.Equal("person-1", person.GetProperty("turnId").GetString());
        Assert.Equal("Idle", person.GetProperty("status").GetString());
        Assert.Equal("background", person.GetProperty("workState").GetString());
        Assert.Equal(1, person.GetProperty("backgroundTasksRunning").GetInt32());
        Assert.Equal(2, person.GetProperty("deliverySequence").GetInt32());
        Assert.Equal("I'm blocked on the GPU lock; I need your OK to break it.", person.GetProperty("finalText").GetString());
        Assert.Equal("answer:person-1", person.GetProperty("finalMessageUid").GetString());
        Assert.False(person.TryGetProperty("finalTextTruncated", out _));

        // Two more person turns, minutes apart (16:48, 16:49): each is reported, none absorbed by the
        // background-report window, each under its own turn and sequence.
        await PersonTurn(f, callbacks, "person-2", "Still waiting.");
        await PersonTurn(f, callbacks, "person-3", "Breaking it now.");
        Assert.Equal(4, payloads.Count);
        Assert.Equal(["person-2", "person-3"], payloads.Skip(2).Select(p => p.GetProperty("turnId").GetString()));
        Assert.All(payloads.Skip(2), p => Assert.Equal("person", p.GetProperty("trigger").GetString()));
        Assert.Equal([3, 4], payloads.Skip(2).Select(p => p.GetProperty("deliverySequence").GetInt32()));

        // The registration is still armed: the turn the background work finally wakes reports normally.
        f.Runtime.Info.BackgroundTasks = [Background("b1", "completed")];
        await WokenTurn(f, callbacks, "answer:woken", "The render finished.");
        Assert.Equal(5, payloads.Count);
        var woken = payloads[4];
        Assert.False(woken.TryGetProperty("trigger", out _));
        Assert.Equal("idle", woken.GetProperty("workState").GetString());
        Assert.Equal("The render finished.", woken.GetProperty("finalText").GetString());
        Assert.Empty(new SessionCallbackStore(f.Attachments.DatabasePath).Load());
    }

    [Fact]
    public async Task An_agent_input_without_a_registration_is_not_reported_as_a_person_turn()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await DelegatedTurnEndedInBackground(f);

        // The same sequence, but the input is an Agent's note (no person-present stamp).
        await InputTurn(f, callbacks, f.Submission("note-1"), "note-1", "Noted.");
        Assert.Single(payloads);
    }

    [Fact]
    public void Only_a_persons_own_browser_input_reads_as_typed_by_them()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var browser = BrowserProvenance(f.Submission().Provenance);
        Assert.True(SessionPersonInput.IsPersonTyped(browser, "owner"));
        Assert.True(SessionPersonInput.IsPersonTyped(browser with { Context = [new("browser", Route: "/apps/codered")] }, "owner"));
        Assert.True(SessionPersonInput.IsPersonTyped(SessionPersonInput.Stamp(f.Submission().Provenance with
            { Actor = new("app", "Code", Id: "codered") }, personPresent: true), "owner"));
        Assert.True(SessionPersonInput.IsPersonTyped(f.Submission().Provenance with
            { Actor = new("app", "Voice", Id: "voice"), Cause = JobCauses.Beneficiary }, "owner"));

        // Someone else's page, an unverified claim, an Agent (the delegating supervisor), an app's own
        // background work, a script holding the token (no browser step) or a longer chain: never.
        Assert.False(SessionPersonInput.IsPersonTyped(browser, "someone-else"));
        Assert.False(SessionPersonInput.IsPersonTyped(browser with { Assurance = JobProvenanceAssurance.Asserted }, "owner"));
        Assert.False(SessionPersonInput.IsPersonTyped(f.Submission().Provenance, "owner"));
        Assert.False(SessionPersonInput.IsPersonTyped(f.Submission().Provenance with { Cause = JobCauses.Beneficiary }, "owner"));
        Assert.False(SessionPersonInput.IsPersonTyped(browser with { Cause = JobCauses.App }, "owner"));
        Assert.False(SessionPersonInput.IsPersonTyped(browser with { Context = [new("execution", "e")] }, "owner"));
        Assert.False(SessionPersonInput.IsPersonTyped(browser with { Context = [new("browser", Route: "/apps/codered"),
            new("automation", "a"), new("execution", "e"), new("parent-execution", "p")] }, "owner"));
        Assert.False(SessionPersonInput.IsPersonTyped(browser with { Actor = new("app", "Nova", Id: "nova") }, "owner"));
    }

    [Fact]
    public async Task A_person_input_with_its_own_registration_reports_only_through_that_registration()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await DelegatedTurnEndedInBackground(f);

        await f.Store.EnqueueAsync(PersonSubmission(f, "person-own"));
        await callbacks.RegisterAsync("session", "person-own", CompleteUrl, "owner", "person-own");
        await RunClaimedTurn(f, callbacks, "person-own", "Mine.");

        Assert.Equal(2, payloads.Count);
        var own = payloads[1];
        Assert.Equal("person-own", own.GetProperty("callbackId").GetString());
        Assert.False(own.TryGetProperty("trigger", out _));
    }

    // The incident itself: 15:16 the restart continuation RedCompute admitted took the registration over,
    // 15:17 its turn ended with the GPU-lock wait in the background, then Laurent typed.
    [Fact]
    public async Task Incident_replay_restart_continuation_then_background_wait_then_person_turn()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await Registered(f);
        await ClaimAndStart(f, callbacks, "prompt");
        // The restart stops the delegated turn mid-work: the supervisor hears the pause.
        f.Runtime.Info.Status = SessionStatus.Stopped; f.Runtime.Info.StopReason = "maintenance_restart";
        f.Runtime.Info.StoppedAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await callbacks.ObserveAsync("session"); await callbacks.DrainAsync();
        Assert.Equal("Stopped", Assert.Single(payloads).GetProperty("status").GetString());
        // RestartContinuations admits the continuation and moves the registration onto it.
        await f.Store.EnqueueAsync(f.Submission("continuation"));
        await callbacks.HandOverAsync("session", ["prompt"], "continuation", "restart-continuation");
        f.Runtime.Info.Status = SessionStatus.Idle; f.Runtime.Info.StopReason = null;

        await ClaimAndStart(f, callbacks, "continuation");
        f.Store.RecordTranscriptText("session", "answer:continuation", 1, "final_answer", null, "Waiting on the GPU lock.");
        f.Runtime.Info.BackgroundTasks = [Background("b1", "running", "python tools/gpu_lock.py --wait")];
        await EndTurn(f, callbacks);
        Assert.Equal(2, payloads.Count);
        var background = payloads[1];
        Assert.Equal("restart-continuation", background.GetProperty("trigger").GetString());
        Assert.Equal(1, background.GetProperty("backgroundTasksRunning").GetInt32());
        Assert.Equal("Waiting on the GPU lock.", background.GetProperty("finalText").GetString());

        await PersonTurn(f, callbacks, "person-1550", "I'm blocked, I need your OK.");
        Assert.Equal(3, payloads.Count);
        Assert.Equal("person", payloads[2].GetProperty("trigger").GetString());
        Assert.Equal("continuation", payloads[2].GetProperty("callbackId").GetString());
        Assert.Equal("I'm blocked, I need your OK.", payloads[2].GetProperty("finalText").GetString());
    }

    // ===== Background stalled ==============================================================================

    [Fact]
    public async Task A_stalled_background_stretch_is_reported_once_without_touching_the_registration()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var clock = DateTimeOffset.Parse("2026-12-19T15:17:30Z");
        var (callbacks, payloads) = await DelegatedTurnEndedInBackground(f, () => clock);
        var command = "python tools/gpu_lock.py --wait " + new string('x', 400);
        f.Runtime.Info.BackgroundTasks = [Background("b1", "running", command), Background("b0", "completed")];
        var armed = Assert.Single(new SessionCallbackStore(f.Attachments.DatabasePath).Load()).Json;

        clock = clock.AddMinutes(20);
        await callbacks.BackgroundStalledAsync("session", clock.AddMinutes(-20)); await callbacks.DrainAsync();
        Assert.Equal(2, payloads.Count);
        var stalled = payloads[1];
        Assert.Equal("background-stalled", stalled.GetProperty("trigger").GetString());
        Assert.Equal("prompt", stalled.GetProperty("callbackId").GetString());
        Assert.Equal("prompt", stalled.GetProperty("promptMessageUid").GetString());
        Assert.Equal("prompt", stalled.GetProperty("turnId").GetString());
        Assert.Equal("Idle", stalled.GetProperty("status").GetString());
        Assert.Equal("background", stalled.GetProperty("workState").GetString());
        Assert.Equal(1200, stalled.GetProperty("stalledForSeconds").GetInt64());
        Assert.Equal(1, stalled.GetProperty("backgroundTasksRunning").GetInt32());
        Assert.False(stalled.TryGetProperty("deliverySequence", out _));
        var task = Assert.Single(stalled.GetProperty("backgroundTasks").EnumerateArray());
        Assert.Equal("b1", task.GetProperty("id").GetString());
        Assert.Equal("task b1", task.GetProperty("description").GetString());
        Assert.Equal(command[..300], task.GetProperty("command").GetString());
        Assert.Equal(DateTimeOffset.Parse("2026-12-19T15:17:00Z"), task.GetProperty("startedAt").GetDateTimeOffset());

        // Once per stretch: asking again, even much later or after a restart, adds nothing.
        clock = clock.AddMinutes(40);
        await callbacks.BackgroundStalledAsync("session", clock.AddMinutes(-60)); await callbacks.DrainAsync();
        callbacks = new(f.Attachments.DatabasePath, f.Store, _ => f.Runtime.Info, Http(payloads), now: () => clock);
        await callbacks.BackgroundStalledAsync("session", clock.AddMinutes(-60)); await callbacks.DrainAsync();
        Assert.Equal(2, payloads.Count);

        // The registration is exactly as armed before, apart from remembering the reported stretch.
        var after = JsonSerializer.Deserialize<JsonElement>(Assert.Single(new SessionCallbackStore(f.Attachments.DatabasePath).Load()).Json);
        var before = JsonSerializer.Deserialize<JsonElement>(armed);
        foreach (var property in before.EnumerateObject().Where(p => p.Name != "StalledTurnId"))
            Assert.Equal(property.Value.GetRawText(), after.GetProperty(property.Name).GetRawText());
        Assert.Equal("prompt", after.GetProperty("StalledTurnId").GetString());

        // The work finally ends and wakes a turn: its completion arrives as it always did.
        f.Runtime.Info.BackgroundTasks = [Background("b1", "completed")];
        await WokenTurn(f, callbacks, "answer:woken", "Done at last.");
        Assert.Equal(3, payloads.Count);
        var done = payloads[2];
        Assert.False(done.TryGetProperty("trigger", out _));
        Assert.Equal(2, done.GetProperty("deliverySequence").GetInt32());
        Assert.Equal("Done at last.", done.GetProperty("finalText").GetString());
        Assert.Empty(new SessionCallbackStore(f.Attachments.DatabasePath).Load());
    }

    [Fact]
    public async Task A_turn_starts_a_new_stretch_that_can_stall_again_and_coalescing_is_unchanged()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var clock = DateTimeOffset.Parse("2026-12-19T15:17:30Z");
        var (callbacks, payloads) = await DelegatedTurnEndedInBackground(f, () => clock);
        clock = clock.AddMinutes(20);
        await callbacks.BackgroundStalledAsync("session", clock.AddMinutes(-20)); await callbacks.DrainAsync();
        Assert.Equal(2, payloads.Count);

        // A woken turn ends with the work still running, inside the 30-minute window: absorbed, as before.
        clock = clock.AddMinutes(1);
        f.Runtime.Info.Status = SessionStatus.Active;
        f.Store.MarkTurnActive("session");
        await callbacks.ObserveAsync("session", observedActive: true); await callbacks.DrainAsync();
        var woken = f.Store.GetOpenWorkspaceWriterTurn("session")!.TurnId;
        await EndTurn(f, callbacks);
        Assert.Equal(2, payloads.Count);

        // That turn began a new stretch, which is reported once more when it stalls in turn.
        clock = clock.AddMinutes(20);
        await callbacks.BackgroundStalledAsync("session", clock.AddMinutes(-20)); await callbacks.DrainAsync();
        await callbacks.BackgroundStalledAsync("session", clock.AddMinutes(-20)); await callbacks.DrainAsync();
        Assert.Equal(3, payloads.Count);
        Assert.Equal("background-stalled", payloads[2].GetProperty("trigger").GetString());
        Assert.Equal(woken, payloads[2].GetProperty("turnId").GetString());

        // The window's trailing report for the absorbed turn still goes out when the window ends.
        clock = clock.AddMinutes(15);
        await callbacks.SweepAsync(default); await callbacks.DrainAsync();
        Assert.Equal(4, payloads.Count);
        Assert.Equal(1, payloads[3].GetProperty("coalescedTurns").GetInt32());
        Assert.False(payloads[3].TryGetProperty("trigger", out _));
    }

    [Fact]
    public async Task No_stall_report_without_an_armed_registration_or_outside_the_background()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await Registered(f);
        await ClaimAndStart(f, callbacks, "prompt");
        f.Runtime.Info.BackgroundTasks = [Background("b1", "running")];
        // Still in its own turn (Active): nothing.
        await callbacks.BackgroundStalledAsync("session", DateTimeOffset.UtcNow.AddHours(-1)); await callbacks.DrainAsync();
        Assert.Empty(payloads);

        // The turn ended in the background but its report is not acknowledged yet: that report comes first.
        var failing = true;
        var http = new HttpClient(new Handler(async r => {
            var body = JsonSerializer.Deserialize<JsonElement>(await r.Content!.ReadAsStringAsync());
            lock (payloads) payloads.Add(body);
            return new(failing ? HttpStatusCode.BadGateway : HttpStatusCode.OK);
        }));
        callbacks = new(f.Attachments.DatabasePath, f.Store, _ => f.Runtime.Info, http);
        f.Runtime.Info.Status = SessionStatus.Idle;
        await callbacks.ObserveAsync("session"); await callbacks.DrainAsync();
        Assert.Single(payloads);
        await callbacks.BackgroundStalledAsync("session", DateTimeOffset.UtcNow.AddHours(-1)); await callbacks.DrainAsync();
        Assert.Single(payloads);

        // Every task ended (settled territory) or a question is parked: not the background, nothing.
        failing = false;
        await callbacks.SweepAsync(default); await callbacks.DrainAsync();
        await Task.Delay(50);
        var count = payloads.Count;
        f.Runtime.Info.BackgroundTasks = [Background("b1", "completed")];
        await callbacks.BackgroundStalledAsync("session", DateTimeOffset.UtcNow.AddHours(-1)); await callbacks.DrainAsync();
        Assert.Equal(count, payloads.Count);
    }

    [Fact]
    public async Task An_undelivered_stall_report_is_dropped_once_a_turn_runs()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await DelegatedTurnEndedInBackground(f);
        var http = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))));
        callbacks = new(f.Attachments.DatabasePath, f.Store, _ => f.Runtime.Info, http);
        await callbacks.BackgroundStalledAsync("session", DateTimeOffset.UtcNow.AddMinutes(-25)); await callbacks.DrainAsync();
        Assert.Equal(2, new SessionCallbackStore(f.Attachments.DatabasePath).Load().Count());

        f.Runtime.Info.Status = SessionStatus.Active;
        f.Store.MarkTurnActive("session");
        await callbacks.ObserveAsync("session", observedActive: true); await callbacks.DrainAsync();
        Assert.Single(new SessionCallbackStore(f.Attachments.DatabasePath).Load());
    }

    // ===== Final text ======================================================================================

    [Fact]
    public async Task A_completion_carries_the_turns_final_answer_assembled_by_message_and_sequence()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await Registered(f);
        await ClaimAndStart(f, callbacks, "prompt");
        // Commentary, a subagent's text and an earlier (superseded) answer are never the final answer;
        // parts arrive out of order and one is a retried duplicate.
        f.Store.RecordTranscriptText("session", "answer:prompt", 3, "commentary", null, "Looking...");
        f.Store.RecordTranscriptText("session", "answer:prompt", 4, "final_answer", "toolu_sub", "subagent words");
        f.Store.RecordTranscriptText("session", "answer:old", 5, "final_answer", null, "superseded");
        f.Store.RecordTranscriptText("session", "answer:prompt", 9, "final_answer", null, " world");
        f.Store.RecordTranscriptText("session", "answer:prompt", 7, "final_answer", null, "Hello");
        f.Store.RecordTranscriptText("session", "answer:prompt", 9, "final_answer", null, " world");
        f.Store.RecordTranscriptText("session", "answer:prompt", 8, "final_answer", null, ",");
        await EndTurn(f, callbacks);

        var payload = Assert.Single(payloads);
        Assert.Equal("Hello, world", payload.GetProperty("finalText").GetString());
        Assert.Equal("answer:prompt", payload.GetProperty("finalMessageUid").GetString());
        Assert.False(payload.TryGetProperty("finalTextTruncated", out _));
        Assert.Equal("prompt", payload.GetProperty("turnId").GetString());
    }

    [Fact]
    public async Task A_long_final_answer_is_bounded_and_flagged()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await Registered(f);
        await ClaimAndStart(f, callbacks, "prompt");
        f.Store.RecordTranscriptText("session", "answer:prompt", 1, "final_answer", null, new string('a', 5000));
        f.Store.RecordTranscriptText("session", "answer:prompt", 2, "final_answer", null, new string('b', 5000));
        await EndTurn(f, callbacks);

        var payload = Assert.Single(payloads);
        var text = payload.GetProperty("finalText").GetString()!;
        Assert.Equal(SessionTurnFinalAnswer.MaxChars, text.Length);
        Assert.Equal(new string('a', 5000) + new string('b', 1000), text);
        Assert.True(payload.GetProperty("finalTextTruncated").GetBoolean());
    }

    [Fact]
    public async Task A_turn_without_a_final_answer_omits_the_fields_and_never_borrows_an_earlier_one()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await DelegatedTurnEndedInBackground(f, answer: "First answer.");
        Assert.Equal("First answer.", payloads[0].GetProperty("finalText").GetString());

        // The woken turn only ran tools and gave no final answer.
        f.Runtime.Info.BackgroundTasks = [Background("b1", "completed")];
        await WokenTurn(f, callbacks, answerUid: null, answer: null);
        var woken = payloads[1];
        Assert.False(woken.TryGetProperty("finalText", out _));
        Assert.False(woken.TryGetProperty("finalMessageUid", out _));
        Assert.False(woken.TryGetProperty("finalTextTruncated", out _));
    }

    [Fact]
    public async Task An_interrupted_turn_reports_the_final_answer_it_settled()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await Registered(f);
        await ClaimAndStart(f, callbacks, "prompt");
        f.Store.MarkInterruptRequested("session", SessionInterruptSources.Interrupt, null);
        f.Store.RecordTranscriptText("session", "answer:prompt", 1, "final_answer", null, "Partial answer");
        await EndTurn(f, callbacks);

        var payload = Assert.Single(payloads);
        Assert.Equal("interrupted", payload.GetProperty("turnOutcome").GetString());
        Assert.Equal("Partial answer", payload.GetProperty("finalText").GetString());
    }

    [Fact]
    public async Task An_unprompted_turn_report_carries_its_final_answer()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        f.Runtime.Info.Status = SessionStatus.Idle; f.Runtime.Info.StopReason = null;
        var payloads = new List<JsonElement>();
        var callbacks = new SessionPromptCallbacks(f.Attachments.DatabasePath, f.Store, _ => f.Runtime.Info, Http(payloads));
        await callbacks.SubscribeSessionAsync("session", CompleteUrl, "owner", "http://localhost/question");

        f.Runtime.Info.Status = SessionStatus.Active;
        f.Store.MarkTurnActive("session");
        await callbacks.ObserveAsync("session", observedActive: true);
        f.Store.RecordTranscriptText("session", "answer:self", 1, "final_answer", null, "I woke up on my own.");
        f.Runtime.Info.Status = SessionStatus.Idle;
        await callbacks.ObserveAsync("session"); await callbacks.DrainAsync();

        var payload = Assert.Single(payloads);
        Assert.Equal("unprompted", payload.GetProperty("trigger").GetString());
        Assert.Equal("I woke up on my own.", payload.GetProperty("finalText").GetString());
        Assert.Equal("answer:self", payload.GetProperty("finalMessageUid").GetString());
    }

    [Fact]
    public async Task The_final_answer_survives_a_restart_between_the_turn_and_its_report()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await Registered(f);
        await ClaimAndStart(f, callbacks, "prompt");
        f.Store.RecordTranscriptText("session", "answer:prompt", 1, "final_answer", null, "Kept.");
        f.Runtime.Info.Status = SessionStatus.Idle;
        f.Store.CloseTurn("session", SessionTurnEnd.From(f.Runtime.Info));

        // A new process: queue store and registrations reload from disk.
        f.Store = new(f.Config, f.Attachments);
        callbacks = new(f.Attachments.DatabasePath, f.Store, _ => f.Runtime.Info, Http(payloads));
        await callbacks.SweepAsync(default); await callbacks.DrainAsync();
        Assert.Equal("Kept.", Assert.Single(payloads).GetProperty("finalText").GetString());
    }

    [Fact]
    public async Task The_transcript_pipeline_feeds_its_canonical_records_to_the_turn_ledger()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var (callbacks, payloads) = await Registered(f);
        await ClaimAndStart(f, callbacks, "prompt");
        await using var client = new RedBamboo.AppHost.Streams.RedLeafStreamClient("http://127.0.0.1:9", "RedComputeTests",
            new RedBamboo.AppHost.Auth.JwtService(new RedBamboo.AppHost.Auth.JwtOptions { SigningKey = new string('a', 64) }));
        var pipeline = new SessionTranscriptPipeline(client, new RedBamboo.AppHost.WebSockets.WebSocketBroadcaster(), (_, _) => { },
            null, new TranscriptSequenceStore(Path.Combine(f.Root, "sequences.db")));
        pipeline.TranscriptTextRecorded = f.Store.RecordTranscriptText;
        Assert.Null(pipeline.LastActivity("session"));

        pipeline.HandleLiveEvent("test", "session", new UnifiedStreamEvent { Type = "text", IsPartial = true, Content = "Hel" });
        Assert.NotNull(pipeline.LastActivity("session"));
        AiMessageSnapshot Text(string content, string? phase, string? parent = null) => new()
        {
            Provider = "test", SessionId = "session", Role = "assistant", EventType = "text", Content = content,
            Phase = phase, MessageUid = "turn-uid", ParentToolUseId = parent, Timestamp = DateTimeOffset.UtcNow,
        };
        pipeline.MirrorMessages([Text("Checking.", "commentary"), Text("sub", "final_answer", "toolu_1"),
            Text("Hello", "final_answer"), Text(" there", "final_answer")]);
        await EndTurn(f, callbacks);

        var payload = Assert.Single(payloads);
        Assert.Equal("Hello there", payload.GetProperty("finalText").GetString());
        Assert.Equal("turn-uid", payload.GetProperty("finalMessageUid").GetString());
    }

    // ===== Harness =========================================================================================

    private static async Task<(SessionPromptCallbacks, List<JsonElement>)> Registered(SessionRecoveryTests.Fixture f,
        Func<DateTimeOffset>? now = null)
    {
        f.Runtime.Info.Status = SessionStatus.Idle; f.Runtime.Info.StopReason = null;
        await f.Store.EnqueueAsync(f.Submission());
        var payloads = new List<JsonElement>();
        var callbacks = new SessionPromptCallbacks(f.Attachments.DatabasePath, f.Store, _ => f.Runtime.Info, Http(payloads), now: now);
        await callbacks.RegisterAsync("session", "prompt", CompleteUrl, "owner", "prompt"); await callbacks.DrainAsync();
        return (callbacks, payloads);
    }

    // The delegated prompt's turn runs and ends Idle with a background shell still running; its report
    // is acknowledged and the registration re-arms for the turn that work would wake.
    internal static async Task<(SessionPromptCallbacks, List<JsonElement>)> DelegatedTurnEndedInBackground(
        SessionRecoveryTests.Fixture f, Func<DateTimeOffset>? now = null, string answer = "Waiting for the GPU lock.")
    {
        var (callbacks, payloads) = await Registered(f, now);
        await ClaimAndStart(f, callbacks, "prompt");
        f.Store.RecordTranscriptText("session", "answer:prompt", 1, "final_answer", null, answer);
        f.Runtime.Info.BackgroundTasks = [Background("b1", "running")];
        await EndTurn(f, callbacks);
        var first = Assert.Single(payloads);
        Assert.Equal(1, first.GetProperty("backgroundTasksRunning").GetInt32());
        return (callbacks, payloads);
    }

    // Production order: the queue claims (opening the turn), the provider goes Active (the queue service
    // marks the turn active and the registrations observe it), then the delivery is recorded.
    private static async Task ClaimAndStart(SessionRecoveryTests.Fixture f, SessionPromptCallbacks callbacks, string uid)
    {
        var batch = await f.Store.ClaimBatchAsync("session", "provider", TimeSpan.FromMinutes(1));
        Assert.Equal(uid, batch[0].MessageUid);
        f.Runtime.Info.Status = SessionStatus.Active;
        f.Store.MarkTurnActive("session");
        await callbacks.ObserveAsync("session", observedActive: true); await callbacks.DrainAsync();
        await f.Store.MarkDeliveredAsync(batch, uid);
        await callbacks.ObserveAsync("session", observedActive: true); await callbacks.DrainAsync();
    }

    private static async Task EndTurn(SessionRecoveryTests.Fixture f, SessionPromptCallbacks callbacks)
    {
        f.Runtime.Info.Status = SessionStatus.Idle;
        f.Runtime.Info.LastTurnOutcome = null;
        await callbacks.ObserveAsync("session"); await callbacks.DrainAsync();
        await callbacks.SweepAsync(default); await callbacks.DrainAsync();
    }

    private static Task PersonTurn(SessionRecoveryTests.Fixture f, SessionPromptCallbacks callbacks, string uid, string answer)
        => InputTurn(f, callbacks, PersonSubmission(f, uid), uid, answer);

    private static async Task InputTurn(SessionRecoveryTests.Fixture f, SessionPromptCallbacks callbacks,
        SessionInputQueueSubmission submission, string uid, string answer)
    {
        await f.Store.EnqueueAsync(submission);
        await RunClaimedTurn(f, callbacks, uid, answer);
    }

    private static async Task RunClaimedTurn(SessionRecoveryTests.Fixture f, SessionPromptCallbacks callbacks, string uid, string answer)
    {
        await ClaimAndStart(f, callbacks, uid);
        f.Store.RecordTranscriptText("session", $"answer:{uid}", 1, "final_answer", null, answer);
        await EndTurn(f, callbacks);
    }

    // A turn the provider starts itself when background work ends (no queued input).
    private static async Task WokenTurn(SessionRecoveryTests.Fixture f, SessionPromptCallbacks callbacks, string? answerUid, string? answer)
    {
        f.Runtime.Info.Status = SessionStatus.Active;
        f.Store.MarkTurnActive("session");
        await callbacks.ObserveAsync("session", observedActive: true); await callbacks.DrainAsync();
        if (answerUid is not null) f.Store.RecordTranscriptText("session", answerUid, 1, "final_answer", null, answer!);
        await EndTurn(f, callbacks);
        // The wake was never observed as this prompt's own delivery: the settle signal reports it.
        await callbacks.ObserveAsync("session", settled: true); await callbacks.DrainAsync();
    }

    // What Code sends when a signed-in person types: the identity their browser page minted for Code,
    // after the kernel's one hop to RedCompute, as ExecutionJobProvenance stores it (no stamp, no cause).
    internal static SessionInputQueueSubmission PersonSubmission(SessionRecoveryTests.Fixture f, string uid)
    {
        var submission = f.Submission(uid);
        return submission with { Provenance = BrowserProvenance(submission.Provenance) };
    }

    private static JobProvenance BrowserProvenance(JobProvenance provenance) => provenance with
    {
        Origin = new("redcompute", new("app", "codered", null, "Code"), new("http", "/ai-session/sessions/{id}/message", "POST")),
        Actor = new("app", "Code", Id: "codered"),
        Context = [new("browser", Route: "/apps/codered/sessions"), new("redcompute-call"),
            new("execution", Guid.NewGuid().ToString()), new("parent-execution", Guid.NewGuid().ToString())],
    };

    internal static BackgroundTaskInfo Background(string id, string status, string? command = null) => new()
    {
        TaskId = id, Kind = "shell", Status = status, Description = $"task {id}", Command = command,
        StartedAt = DateTimeOffset.Parse("2026-12-19T15:17:00Z"),
    };

    internal static HttpClient Http(List<JsonElement> payloads) => new(new Handler(async r => {
        var body = JsonSerializer.Deserialize<JsonElement>(await r.Content!.ReadAsStringAsync());
        lock (payloads) payloads.Add(body);
        return new(HttpStatusCode.OK);
    }));

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }
}
