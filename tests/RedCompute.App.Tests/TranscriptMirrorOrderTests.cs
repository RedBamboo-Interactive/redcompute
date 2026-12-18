using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Streams;
using RedBamboo.AppHost.WebSockets;
using RedCompute.App.Services;
using RedCompute.App.Services.Nodes;
using RedCompute.App.Services.SessionBindings;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using RedCompute.NodeLink;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class TranscriptMirrorOrderTests
{
    [Fact]
    public async Task Switch_and_return_write_once_under_the_original_logical_transcript_with_native_origin()
    {
        await using var redLeaf = await FakeRedLeaf.Start();
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var routes = new SessionBindingTranscriptRoutes(f.Store);
        var pipeline = redLeaf.Pipeline(routes);
        var claude = new NativeSessionBinding("session", "native-claude",
            new("claude-code", "default-claude", "local", "claude-x", "low"));
        var codex = new NativeSessionBinding("binding-review", "native-codex",
            new("codex", "default-codex", "local", "codex-x", "low"));

        pipeline.MirrorCompletedMessages([Message(claude, "first")]);
        pipeline.MirrorCompletedMessages([Message(codex, "uncommitted")]);
        await Commit("next", 0, codex);
        Assert.Null(routes.Resolve("claude-code", "session"));
        pipeline.MirrorCompletedMessages([Message(codex, "second")]);
        pipeline.MirrorCompletedMessages([Message(codex, "second")]);

        await Commit("return", 1, claude);
        pipeline.MirrorCompletedMessages([Message(codex, "late")]);
        pipeline.MirrorCompletedMessages([Message(claude, "third")]);

        Assert.Equal(["text:1", "text:2", "text:3"], redLeaf.Arrivals);
        Assert.Equal(["session", "session", "session"], redLeaf.Data.Select(row => row.GetProperty("session_id").GetString()));
        Assert.Equal(["claude-code", "codex", "claude-code"], redLeaf.Data.Select(row => row.GetProperty("provider").GetString()));
        Assert.Equal(["first", "second", "third"], redLeaf.Data.Select(row => row.GetProperty("message_uid").GetString()));
        var restored = new SessionBindingTranscriptRoutes(new(f.Config, f.Attachments));
        Assert.Null(restored.Resolve("codex", "binding-review"));
        Assert.Equal(new LogicalTranscriptAddress("session", "claude-code", "claude-code"),
            restored.Resolve("claude-code", "session"));

        async Task Commit(string key, long generation, NativeSessionBinding to)
        {
            var item = (await f.Store.EnqueueAsync(f.Submission(key) with
            {
                Input = [],
                IdempotencyKey = key,
                BindingChange = new(generation, to.Target),
            })).Item;
            var pending = new SessionBindingMove(item.Id, generation, to.Target, generation + 1, BindingMoveState.Pending);
            var prepared = pending with { State = BindingMoveState.Prepared, Prepared = to };
            Assert.True(await f.Store.TryAdvanceBindingMoveAsync(item, claude, pending, default));
            Assert.True(await f.Store.TryAdvanceBindingMoveAsync(item with { BindingMove = pending }, claude, prepared, default));
            var commit = prepared with { State = BindingMoveState.Committed, CommittedGeneration = generation + 1 };
            Assert.True(await f.Store.TryAdvanceBindingMoveAsync(item with { BindingMove = prepared }, claude, commit, default));
        }

        static AiMessageSnapshot Message(NativeSessionBinding native, string uid) => new()
        {
            Provider = native.Target.ProviderId, SessionId = native.RuntimeSessionId, Role = "assistant",
            EventType = "text", Content = uid, ProviderPartId = "native-part", MessageUid = uid,
            Timestamp = DateTimeOffset.UnixEpoch,
        };
    }

    [Fact]
    public async Task Remote_replay_reserves_the_same_canonical_id_and_waits_for_redleaf_to_ack_after_restart()
    {
        await using var redLeaf = await FakeRedLeaf.Start(loseFirstRecordAcknowledgement: true);
        using var fixture = new SessionRecoveryTests.Fixture("maintenance_restart");
        var path = fixture.Attachments.DatabasePath;
        var binding = new RemoteTranscriptBinding("node-remote", "registered-runtime", 0);
        var first = Record(1, "event-one", "first", "user");
        var second = Record(2, "event-two", "second", "assistant");
        var page = new RemoteSessionEventPage(0, 2, false, [first, second]);
        var sequences = new TranscriptSequenceStore(path);
        var before = redLeaf.Pipeline(sequences: sequences, compactLive: true);

        Assert.Throws<HttpRequestException>(() => before.ImportRemoteReplay("claude-code", "logical", "codex", "native", binding, page));
        Assert.Equal(0, sequences.RemotePersistedThrough("claude-code", "logical", binding));
        Assert.Equal(["text:1"], redLeaf.Arrivals);
        var firstWrite = Assert.Single(redLeaf.RecordPosts).ExternalId;

        var reopened = new TranscriptSequenceStore(path);
        var after = redLeaf.Pipeline(sequences: reopened, compactLive: true);
        Assert.Equal(2, after.ImportRemoteReplay("claude-code", "logical", "codex", "native", binding, page));
        Assert.Equal(2, reopened.RemotePersistedThrough("claude-code", "logical", binding));
        // The retried event keeps its number; the next one is the restarted store's first, above the reserved block.
        Assert.Equal(["text:1", $"text:{TranscriptSequenceStore.BlockSize + 1}"], redLeaf.Arrivals);
        Assert.Equal(["logical", "logical"], redLeaf.Data.Select(row => row.GetProperty("session_id").GetString()));
        Assert.Equal(["codex", "codex"], redLeaf.Data.Select(row => row.GetProperty("provider").GetString()));
        Assert.Equal(3, redLeaf.RecordPosts.Count);
        Assert.Equal(firstWrite, redLeaf.RecordPosts.ToArray()[1].ExternalId);

        Assert.Equal(2, after.ImportRemoteReplay("claude-code", "logical", "codex", "native", binding, page));
        Assert.Equal(3, redLeaf.RecordPosts.Count);
        Assert.Throws<InvalidOperationException>(() =>
            after.ImportRemoteReplay("claude-code", "logical", "codex", "native", binding, new(3, 3, false, [])));
        Assert.Equal(3, redLeaf.RecordPosts.Count);

        static SequencedRemoteSessionEvent Record(long sequence, string eventId, string content, string role) =>
            new(sequence, new(eventId, "input-one", "input-one", JsonSerializer.SerializeToUtf8Bytes(new UnifiedMessageRecord
            {
                Id = sequence, SessionId = "native", Role = role, EventType = "text", Content = content,
                MessageUid = role == "user" ? "input-one" : "response-one", Timestamp = DateTimeOffset.UnixEpoch,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
    }

    [Fact]
    public async Task Controller_sends_no_ack_when_canonical_record_delivery_is_ambiguous()
    {
        await using var redLeaf = await FakeRedLeaf.Start(loseFirstRecordAcknowledgement: true);
        using var fixture = new SessionRecoveryTests.Fixture("maintenance_restart");
        var path = fixture.Attachments.DatabasePath;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "owner")], "test-signed"));
        var starts = new RemoteSessionPlacement("node-one", "runtime", "workspace", "revision", "codex", "probe", null, null);
        var preview = new RemoteSessionPlacementPreview("node-one", "runtime", "workspace", "revision", "codex", "probe", "ask", "ask");
        var native = new RemoteSessionLifecycleThread("native-session", "native-thread", "probe", "revision");
        var row = new UnifiedMessageRecord
        {
            Id = 1, SessionId = native.RuntimeSessionId, Role = "user", EventType = "text", Content = "prompt",
            MessageUid = "input", Timestamp = DateTimeOffset.UnixEpoch,
        };
        var page = new RemoteSessionEventPage(0, 1, false,
            [new(1, new("native:1", "turn", "input", JsonSerializer.SerializeToUtf8Bytes(row, json)))]);
        var acks = new List<long>();

        ControllerRemoteSessions Open() => new(new SessionInputQueueStore(fixture.Config, fixture.Attachments),
            (identity, scope, operation, _, bytes, _) =>
            {
                Assert.Same(caller, identity);
                Assert.Equal("owner", scope.OwnerId);
                var request = JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(bytes, json)!;
                switch (operation)
                {
                    case SessionRuntimeOperation.Inspect: return Reply(HttpStatusCode.OK, preview);
                    case SessionRuntimeOperation.Start: return Reply(HttpStatusCode.Created, native);
                    case SessionRuntimeOperation.ReadEvents:
                        Assert.Equal(native.NativeThreadId, request.NativeThreadId);
                        Assert.Equal(0, request.AfterSeq);
                        return Reply(HttpStatusCode.OK, page);
                    case SessionRuntimeOperation.AcknowledgeEvents:
                        Assert.Equal(native.NativeThreadId, request.NativeThreadId);
                        acks.Add(request.ThroughSeq!.Value);
                        return Reply(HttpStatusCode.OK, new { acknowledgedThrough = request.ThroughSeq });
                    default:
                        throw new InvalidOperationException();
                }
            });

        var controller = Open();
        var started = await controller.StartAsync(caller, "start", starts, default);
        var logicalId = started.Scope.LogicalSessionId;
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.PollTranscriptAsync(caller, logicalId,
            redLeaf.Pipeline(sequences: new TranscriptSequenceStore(path)), default));
        Assert.Empty(acks);
        var first = Assert.Single(redLeaf.RecordPosts);
        Assert.Equal(1, (await Open().PollTranscriptAsync(caller, logicalId,
            redLeaf.Pipeline(sequences: new TranscriptSequenceStore(path)), default)).Through);
        Assert.Equal(1, Assert.Single(acks));
        Assert.Equal(first.ExternalId, redLeaf.RecordPosts.Last().ExternalId);
        Assert.Single(redLeaf.Data);

        Task<(HttpStatusCode Status, byte[] Body)> Reply<T>(HttpStatusCode status, T body)
            => Task.FromResult((status, JsonSerializer.SerializeToUtf8Bytes(body, json)));
    }

    [Fact]
    public async Task Controller_holds_later_input_while_the_previous_native_outcome_is_unknown()
    {
        await using var redLeaf = await FakeRedLeaf.Start();
        using var fixture = new SessionRecoveryTests.Fixture("maintenance_restart");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "owner")], "test-signed"));
        var placement = new RemoteSessionPlacement("node-one", "runtime", "workspace", "revision", "codex", "probe", null, null);
        var preview = new RemoteSessionPlacementPreview("node-one", "runtime", "workspace", "revision", "codex", "probe", "ask", "ask");
        var native = new RemoteSessionLifecycleThread("native-session", "native-thread", "probe", "revision");
        var receipt = new RemoteInputReceipt("q_first_remote", "first", "first");
        const string providerPrompt = "Enriched Nova context followed by first";
        var record = new UnifiedMessageRecord
        {
            Id = 1, SessionId = native.RuntimeSessionId, Role = "user", EventType = "text",
            Content = providerPrompt, MessageUid = "first", Timestamp = DateTimeOffset.UnixEpoch,
        };
        var wire = new SequencedRemoteSessionEvent(1, new("native:1", "first", "first",
            JsonSerializer.SerializeToUtf8Bytes(record, json)));
        var destinationAccepted = false;
        var digest = "";
        var destinationCompleted = false;
        var submits = 0;
        var acknowledged = 0L;

        ControllerRemoteSessions Open(SessionInputQueueStore queue) => new(queue, (_, _, operation, key, bytes, _) =>
        {
            switch (operation)
            {
                case SessionRuntimeOperation.Inspect when key == "start":
                    return Reply(HttpStatusCode.OK, preview);
                case SessionRuntimeOperation.Start:
                    return Reply(HttpStatusCode.Created, native);
                case SessionRuntimeOperation.Inspect:
                    Assert.Equal("first", key);
                    if (!destinationAccepted) return Reply(HttpStatusCode.OK, new { state = "absent" });
                    SessionTurnSummary? turn = destinationCompleted
                        ? new("first", SessionTurnOutcomes.Completed, DateTimeOffset.UnixEpoch.AddSeconds(1), null, null) : null;
                    return Reply(HttpStatusCode.OK, new { state = destinationCompleted ? "delivered" : "unknown",
                        receipt, turn, payloadDigest = digest });
                case SessionRuntimeOperation.SendInput:
                    Assert.Equal("first", key);
                    Assert.Equal(providerPrompt, JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(bytes, json)!.Text);
                    submits++;
                    destinationAccepted = true;
                    digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                    throw new HttpRequestException("Lost destination acceptance after the durable enqueue.");
                case SessionRuntimeOperation.ReadEvents:
                    return Reply(HttpStatusCode.OK, new RemoteSessionEventPage(acknowledged, 1, false,
                        acknowledged == 0 ? [wire] : []));
                case SessionRuntimeOperation.AcknowledgeEvents:
                    acknowledged = JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(bytes, json)!.ThroughSeq!.Value;
                    return Reply(HttpStatusCode.OK, new { acknowledgedThrough = acknowledged });
                default:
                    throw new InvalidOperationException();
            }
        });

        var store = fixture.Store;
        var controller = Open(store);
        var started = await controller.StartAsync(caller, "start", placement, default);
        var logical = started.Scope.LogicalSessionId;
        var first = (await store.EnqueueAsync(fixture.Submission("first") with
        {
            SessionId = logical, Input = [new("text", providerPrompt)], DisplayContent = "first",
        })).Item;
        var second = (await store.EnqueueAsync(fixture.Submission("second") with { SessionId = logical })).Item;
        var transcript = redLeaf.Pipeline(sequences: new TranscriptSequenceStore(fixture.Attachments.DatabasePath));
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.AdvanceInputAsync(caller, started, first.Id, transcript, default));
        Assert.Equal(SessionInputQueueState.Delivering, (await store.GetAsync(logical, first.Id, "owner"))!.State);

        store = new SessionInputQueueStore(fixture.Config, fixture.Attachments);
        controller = Open(store);
        fixture.Store = store;
        var authority = "expired";
        fixture.Authority = (session, item, _) =>
        {
            Assert.Equal(logical, session.Id);
            Assert.Equal(first.Id, item.Id);
            return Task.FromResult(new SessionRecoveryAuthority(authority, null, false));
        };
        var worker = fixture.Service();
        worker.AttachRemoteController(controller, transcript, token => token == "verified" ? caller : null);
        Assert.Equal(0, await store.RecoverExpiredLeasesAsync());
        await worker.ProcessSessionAsync(logical, default);
        Assert.Equal("recovery_identity_invalid", (await store.GetAsync(logical, first.Id, "owner"))!.ErrorCode);
        Assert.Equal(0, acknowledged);
        Assert.Equal(1, submits);

        authority = "verified";
        await worker.ProcessSessionAsync(logical, default);
        Assert.Equal("delivery_outcome_unknown", (await store.GetAsync(logical, first.Id, "owner"))!.ErrorCode);
        Assert.Equal(1, acknowledged);
        Assert.Equal("first", Assert.Single(redLeaf.Data).GetProperty("content").GetString());
        Assert.Equal(1, submits);
        Assert.Equal(SessionInputQueueState.Pending, (await store.GetAsync(logical, second.Id, "owner"))!.State);

        var sameDigest = digest;
        digest = new string('A', 64);
        await worker.ProcessSessionAsync(logical, default);
        var mismatch = await store.GetAsync(logical, first.Id, "owner");
        Assert.Equal("idempotency_conflict", mismatch!.ErrorCode);
        Assert.Equal(SessionInputQueueState.Delivering, mismatch.State);
        digest = sameDigest;

        destinationCompleted = true;
        await worker.ProcessSessionAsync(logical, default);
        var delivered = await store.GetAsync(logical, first.Id, "owner");
        Assert.Equal(SessionInputQueueState.Delivered, delivered!.State);
        Assert.Equal("first", delivered.TurnId);
        Assert.Equal(SessionTurnOutcomes.Completed, store.LastEndedTurn(logical)?.Outcome);
        Assert.Equal(SessionInputQueueState.Pending, (await store.GetAsync(logical, second.Id, "owner"))!.State);
        Assert.Equal(1, submits);

        Task<(HttpStatusCode Status, byte[] Body)> Reply<T>(HttpStatusCode status, T body)
            => Task.FromResult((status, JsonSerializer.SerializeToUtf8Bytes(body, json)));
    }

    [Fact]
    public async Task Scratch_finalization_fences_the_exact_binding_and_retries_without_the_browser_after_restart()
    {
        await using var redLeaf = await FakeRedLeaf.Start();
        using var fixture = new SessionRecoveryTests.Fixture("maintenance_restart");
        var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "owner")], "test-signed"));
        var stranger = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "stranger")], "test-signed"));
        var placement = new RemoteSessionPlacement("node", "runtime", "workspace", "revision", "codex", "probe", null, null);
        var preview = new RemoteSessionPlacementPreview("node", "runtime", "workspace", "revision", "codex", "probe", "ask", "ask");
        var thread = new RemoteSessionLifecycleThread("runtime-session", "native-thread", "probe", "revision");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var clock = new ScratchRetirementClock();
        var requests = new List<ControllerScratchRetirement>();
        var workerParked = true;
        var lost = false;
        var complete = false;
        var acknowledged = 0L;
        var output = new UnifiedMessageRecord
        {
            Id = 1, SessionId = thread.RuntimeSessionId, Role = "assistant", EventType = "text",
            Content = "ordinary completed reply", MessageUid = "reply", Timestamp = clock.Now,
        };
        var events = new SequencedRemoteSessionEvent(1, new("native:1", null, null, JsonSerializer.SerializeToUtf8Bytes(output, json)));

        ControllerRemoteSessions Open(SessionInputQueueStore store) => new(store,
            (_, _, operation, _, bytes, _) => operation switch
            {
                SessionRuntimeOperation.Inspect => Reply(HttpStatusCode.OK, preview),
                SessionRuntimeOperation.Start => Reply(HttpStatusCode.Created, thread),
                SessionRuntimeOperation.ReadEvents => Reply(HttpStatusCode.OK,
                    new RemoteSessionEventPage(acknowledged, 1, false, acknowledged == 0 ? [events] : [])),
                SessionRuntimeOperation.AcknowledgeEvents => Reply(HttpStatusCode.OK, new
                {
                    acknowledgedThrough = acknowledged = JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(bytes, json)!.ThroughSeq!.Value,
                }),
                _ => throw new InvalidOperationException("Unexpected lifecycle request"),
            }, _ => "pinned-node", (request, _) =>
            {
                requests.Add(request);
                Assert.Equal("native-thread", request.NativeThreadId);
                Assert.Equal("pinned-node", request.NodePin);
                Assert.Equal(1, acknowledged);
                if (workerParked) return Reply(HttpStatusCode.Conflict, new { code = "scratch_binding_not_terminal" });
                if (!lost)
                {
                    lost = true;
                    throw new HttpRequestException("Lost the worker's durable acceptance response");
                }
                return Reply(complete ? HttpStatusCode.OK : HttpStatusCode.Accepted, new { expired = complete });
            }, clock);

        var store = fixture.Store;
        var controller = Open(store);
        var binding = await controller.StartAsync(owner, "start", placement, default);
        var id = binding.Scope.LogicalSessionId;
        var transcript = redLeaf.Pipeline(sequences: new TranscriptSequenceStore(fixture.Attachments.DatabasePath));
        Assert.Equal(404, (await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.FinalizeScratchAsync(stranger, id, 0, "foreign", 1, transcript, default))).Status);
        Assert.Equal("binding_changed", (await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.FinalizeScratchAsync(owner, id, 1, "stale", 1, transcript, default))).Code);

        var pending = (await store.EnqueueAsync(fixture.Submission("queued") with { SessionId = id })).Item;
        Assert.Equal("scratch_binding_has_pending_input", (await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.FinalizeScratchAsync(owner, id, 0, "queued", 1, transcript, default))).Code);
        Assert.Empty(requests);
        await store.CancelAsync(id, pending.Id, "owner");
        Assert.Equal("scratch_binding_not_terminal", (await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.FinalizeScratchAsync(owner, id, 0, "parked", 1, transcript, default))).Code);
        Assert.Null(await store.ReadScratchRetirementAsync(id, default));

        workerParked = false;
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.FinalizeScratchAsync(owner, id, 0, "final", 1, transcript, default));
        store = new SessionInputQueueStore(fixture.Config, fixture.Attachments);
        controller = Open(store);
        Assert.Equal("scratch_finalization_started", (await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.ResumeAsync(owner, id, "resume", default))).Code);
        Assert.Equal("scratch_finalization_started", (await Assert.ThrowsAsync<SessionInputQueueStoreException>(() =>
            store.EnqueueAsync(fixture.Submission("later") with { SessionId = id }))).Code);
        Assert.Equal("scratch_finalization_conflict", (await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.FinalizeScratchAsync(owner, id, 0, "different", 1, transcript, default))).Code);
        await controller.RetryScratchRetirementAsync(id, default);
        Assert.Equal(2, requests.Count);

        clock.Now = clock.Now.AddMinutes(5);
        Assert.Equal([id], await store.ReadDueScratchRetirementsAsync(clock.Now, default));
        await controller.RetryScratchRetirementAsync(id, default);
        Assert.Equal(requests[1], requests[2]);
        var confirmed = await controller.FinalizeScratchAsync(owner, id, 0, "final", 1, transcript, default);
        Assert.True(confirmed.Confirmed);
        Assert.False(confirmed.Expired);
        clock.Now = clock.Now.AddMinutes(59);
        Assert.Empty(await store.ReadDueScratchRetirementsAsync(clock.Now, default));
        await controller.RetryScratchRetirementAsync(id, default);
        Assert.Equal(3, requests.Count);

        clock.Now = clock.Now.AddMinutes(1);
        complete = true;
        await controller.RetryScratchRetirementAsync(id, default);
        var retired = await controller.FinalizeScratchAsync(owner, id, 0, "final", 1, transcript, default);
        Assert.True(retired.Expired);
        Assert.Null(retired.RetryAt);
        Assert.Equal(requests[1], requests[3]);
        Assert.Empty(await store.ReadDueScratchRetirementsAsync(clock.Now.AddDays(1), default));
        Assert.True((await controller.PollTranscriptAsync(owner, id, transcript, default)).CaughtUp);
        Assert.Equal("ordinary completed reply", Assert.Single(redLeaf.Data).GetProperty("content").GetString());

        Task<(HttpStatusCode Status, byte[] Body)> Reply<T>(HttpStatusCode status, T data)
            => Task.FromResult((status, JsonSerializer.SerializeToUtf8Bytes(data, json)));
    }

    private sealed class ScratchRetirementClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(20);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task MirroredToolUseIsStoredBeforeItsFastSynchronousResult()
    {
        await using var redLeaf = await FakeRedLeaf.Start();
        var pipeline = redLeaf.Pipeline();

        // Claude's order: the tool_use is mirrored from the session store, then a fast tool's
        // result arrives live and is written synchronously with its payload.
        pipeline.MirrorMessages([ToolUse()]);
        pipeline.HandleLiveEvent("claude-code", "session-1", new UnifiedStreamEvent
        {
            Type = "tool_result", MessageId = "toolu_1", MessageUid = "turn-1", ToolResult = "1",
        });

        Assert.Equal(["tool_use:1", "tool_result:2"], redLeaf.Arrivals);
        Assert.Contains("transcript:epoch:1", redLeaf.ExternalIds);
    }

    [Fact]
    public async Task FailedInlineWriteFallsBackToTheBatchedWriter()
    {
        await using var redLeaf = await FakeRedLeaf.Start(rejectFirstRecordWrite: true);
        var pipeline = redLeaf.Pipeline();

        pipeline.MirrorMessages([ToolUse()]);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (redLeaf.Arrivals.IsEmpty && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.Equal(["tool_use:1"], redLeaf.Arrivals);
    }

    // LIVE fe9ef992, 13 Nov 14:56Z: RedLeaf committed an inline final answer but answered after
    // the 15 s client timeout. The fallback re-sent it through the batched writer without its
    // idempotency key, and the session read showed the text twice under one sequence.
    [Fact]
    public async Task InlineWriteWhoseAcknowledgementIsLostIsStoredOnce()
    {
        await using var redLeaf = await FakeRedLeaf.Start(loseFirstRecordAcknowledgement: true);
        var pipeline = redLeaf.Pipeline();
        var at = new DateTimeOffset(2026, 11, 13, 14, 56, 1, 148, TimeSpan.Zero);

        pipeline.MirrorMessages([new AiMessageSnapshot
        {
            Provider = "claude-code", SessionId = "session-1", Role = "assistant", EventType = "text",
            Content = "It's 16:00, time for Tinder's gaba.", Phase = "final_answer",
            MessageId = "msg_1:1", MessageUid = "turn-1", Timestamp = at,
        }]);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (redLeaf.RecordPosts.Count < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        Assert.Equal(
            [("transcript:epoch:1", at), ("transcript:epoch:1", at)],
            redLeaf.RecordPosts.ToArray());
        Assert.Equal(["text:1"], redLeaf.Arrivals);
    }

    // The completed-prefix publisher retries a failed part under its receipt's stamp. A payload
    // write RedLeaf committed before the acknowledgement was lost must not become a second row.
    [Fact]
    public async Task PayloadRetryAfterALostAcknowledgementIsStoredOnce()
    {
        await using var redLeaf = await FakeRedLeaf.Start(loseFirstPayloadAcknowledgement: true);
        var pipeline = redLeaf.Pipeline();
        var result = new AiMessageSnapshot
        {
            Provider = "claude-code", SessionId = "session-1", Role = "assistant", EventType = "tool_result",
            ToolName = "Bash", ToolResult = "alpha", MessageId = "toolu_1", ProviderPartId = "part-1",
            MessageUid = "turn-1", Timestamp = DateTimeOffset.UtcNow,
        };

        Assert.ThrowsAny<Exception>(() => pipeline.MirrorCompletedMessages([result]));
        pipeline.MirrorCompletedMessages([result]);

        Assert.Equal(["transcript:epoch:1", "transcript:epoch:1"], redLeaf.PayloadExternalIds.ToArray());
        Assert.Equal(["tool_result:1"], redLeaf.Arrivals);
    }

    // Background work is attributed by id. RedLeaf record data is schemaless, so the key must be
    // written on every record path a child can take: inline (tool_use, task), payload (results).
    [Fact]
    public async Task ChildRecordsCarryTheirParentToolUseIdIntoRedLeafOnEveryPath()
    {
        await using var redLeaf = await FakeRedLeaf.Start();
        var pipeline = redLeaf.Pipeline();

        pipeline.MirrorMessages([
            new AiMessageSnapshot
            {
                Provider = "claude-code", SessionId = "session-1", Role = "assistant", EventType = "tool_use",
                ToolName = "Bash", ToolInput = "{}", MessageId = "toolu_child", MessageUid = "turn-1",
                ParentToolUseId = "toolu_agent", Timestamp = DateTimeOffset.UtcNow,
            },
            new AiMessageSnapshot
            {
                Provider = "claude-code", SessionId = "session-1", Role = "system", EventType = "task",
                ToolInput = "{\"taskId\":\"task-1\",\"status\":\"running\"}", MessageId = "task-1",
                MessageUid = "turn-1", ParentToolUseId = "toolu_agent", Timestamp = DateTimeOffset.UtcNow,
            },
            new AiMessageSnapshot
            {
                Provider = "claude-code", SessionId = "session-1", Role = "assistant", EventType = "text",
                Content = "noted", MessageUid = "turn-2", Timestamp = DateTimeOffset.UtcNow,
                TurnOrigin = new TurnOrigin { Kind = TurnOrigin.BackgroundTask, TaskId = "task-1" },
            },
        ]);
        pipeline.HandleLiveEvent("claude-code", "session-1", new UnifiedStreamEvent
        {
            Type = "tool_result", MessageId = "toolu_child", MessageUid = "turn-1", ToolResult = "alpha",
            ParentToolUseId = "toolu_agent",
        });

        var data = redLeaf.Data.ToList();
        Assert.Equal(4, data.Count);
        Assert.All(data.Take(2).Append(data[3]), record =>
            Assert.Equal("toolu_agent", record.GetProperty("parent_tool_use_id").GetString()));
        Assert.Equal("tool-output", data[3].GetProperty("payload_kind").GetString());
        Assert.Equal(JsonValueKind.Null, data[2].GetProperty("parent_tool_use_id").ValueKind);
        var origin = data[2].GetProperty("turn_origin");
        Assert.Equal(("background-task", "task-1"),
            (origin.GetProperty("kind").GetString(), origin.GetProperty("task_id").GetString()));
    }

    // Persist before publish on the live path. When the payload write fails (a 5xx, or the 15 s client timeout of a starved
    // machine) the result used to be published inline anyway, with nothing stored: a client saw it at a stamp the transcript
    // did not have, and the completed turn's mirror then stored the same output again under a new sequence.
    [Fact]
    public async Task ToolResultWhosePayloadWriteFailsIsNotPublishedBeforeItIsStored()
    {
        await using var redLeaf = await FakeRedLeaf.Start(rejectFirstPayloadWrite: true);
        var frames = new FrameSocket();
        var pipeline = redLeaf.Pipeline(frames);

        pipeline.HandleLiveEvent("claude-code", "session-1", ToolResultEvent());

        Assert.Empty(frames.Of("tool_result"));
        await redLeaf.WaitForArrivals(1);
        Assert.Equal(["tool_result:1"], redLeaf.Arrivals);
        Assert.Contains("transcript:epoch:1", redLeaf.ExternalIds);
        Assert.Equal("alpha", redLeaf.Data.Single().GetProperty("tool_result").GetString());
    }

    [Fact]
    public async Task AWithheldToolResultIsNotStoredAgainByTheCompletedTurnsMirror()
    {
        await using var redLeaf = await FakeRedLeaf.Start(rejectFirstPayloadWrite: true);
        var pipeline = redLeaf.Pipeline(new FrameSocket());

        pipeline.HandleLiveEvent("claude-code", "session-1", ToolResultEvent());
        pipeline.MirrorMessages([new AiMessageSnapshot
        {
            Provider = "claude-code", SessionId = "session-1", Role = "assistant", EventType = "tool_result",
            ToolName = "Bash", ToolResult = "alpha", MessageId = "toolu_1", MessageUid = "turn-1",
            Timestamp = DateTimeOffset.UtcNow,
        }]);

        await redLeaf.WaitForArrivals(1);
        // One failed attempt at the stamp; the mirror wrote nothing under a new sequence.
        Assert.Equal(["transcript:epoch:1"], redLeaf.PayloadExternalIds.ToArray());
        Assert.Equal(["tool_result:1"], redLeaf.Arrivals);
    }

    // The write RedLeaf committed before its acknowledgement was lost: the queued copy carries the same identity.
    [Fact]
    public async Task ToolResultWhoseAcknowledgementIsLostIsStoredOnceAndNotPublished()
    {
        await using var redLeaf = await FakeRedLeaf.Start(loseFirstPayloadAcknowledgement: true);
        var frames = new FrameSocket();
        var pipeline = redLeaf.Pipeline(frames);

        pipeline.HandleLiveEvent("claude-code", "session-1", ToolResultEvent());

        await redLeaf.WaitForRecordPosts(1);
        Assert.Empty(frames.Of("tool_result"));
        Assert.Equal(["tool_result:1"], redLeaf.Arrivals);
    }

    [Fact]
    public async Task AStoredToolResultIsPublishedWithItsPayloadReference()
    {
        await using var redLeaf = await FakeRedLeaf.Start();
        var frames = new FrameSocket();
        var pipeline = redLeaf.Pipeline(frames);

        pipeline.HandleLiveEvent("claude-code", "session-1", ToolResultEvent());

        var frame = Assert.Single(frames.Of("tool_result"));
        Assert.Equal(42L, frame.GetProperty("payloadRef").GetProperty("recordId").GetInt64());
        Assert.Equal(["tool_result:1"], redLeaf.Arrivals);
    }

    private static UnifiedStreamEvent ToolResultEvent() => new()
    {
        Type = "tool_result", ToolName = "Bash", MessageId = "toolu_1", MessageUid = "turn-1", ToolResult = "alpha",
    };

    /// <summary>The session.stream events a client would have been sent.</summary>
    internal sealed class FrameSocket : WebSocket
    {
        private readonly ConcurrentQueue<JsonElement> _events = new();
        public ConcurrentQueue<JsonElement> Invalidations { get; } = new();

        public WebSocketBroadcaster Broadcaster { get; } = new();

        public FrameSocket()
        {
            // AppHost cbe0265 added allowsLogEvents; the release pin predates it, so pass it only when AddClient takes it.
            var addClient = typeof(WebSocketBroadcaster).GetMethod("AddClient", BindingFlags.Instance | BindingFlags.NonPublic)!;
            addClient.Invoke(Broadcaster, addClient.GetParameters().Length == 3
                ? new object?[] { "test", this, false }
                : new object?[] { "test", this });
        }

        public List<JsonElement> Of(string type) => _events.Where(e => e.GetProperty("type").GetString() == type).ToList();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(Encoding.UTF8.GetString(buffer));
            var type = json.RootElement.GetProperty("type").GetString();
            if (type == SessionTranscriptPipeline.StreamEventType)
                _events.Enqueue(json.RootElement.GetProperty("data").GetProperty("event").Clone());
            if (type == "ai-session.changed")
                Invalidations.Enqueue(json.RootElement.GetProperty("data").Clone());
            return Task.CompletedTask;
        }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static AiMessageSnapshot ToolUse() => new()
    {
        Provider = "claude-code", SessionId = "session-1", Role = "assistant", EventType = "tool_use",
        ToolName = "Bash", ToolInput = "{}", MessageId = "toolu_1", MessageUid = "turn-1",
        Timestamp = DateTimeOffset.UtcNow,
    };

    private sealed class Sequences : ITranscriptSequenceStore
    {
        private long _value;
        public TranscriptStamp Next(string provider, string sessionId) => new("epoch", Interlocked.Increment(ref _value));
    }

    internal sealed class FakeRedLeaf : IAsyncDisposable
    {
        private readonly WebApplication _server;
        private RedLeafStreamClient _client = null!;
        private readonly ConcurrentDictionary<string, JsonElement> _sessionEntities = new(StringComparer.Ordinal);
        internal RedLeafStreamClient StreamClient => _client;

        internal RedLeafSessionReader SessionReader(SessionRecoveryTests.Fixture fixture)
        {
            var config = fixture.Config;
            var quality = new QualityModeService(config, (_, _) => { }, new ProviderConfigService(config, (_, _) => { }),
                new HttpClient(), Path.Combine(fixture.Root, "quality-cache.json"), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
            return new(_server.Urls.Single(), new JwtService(new JwtOptions { SigningKey = new string('a', 64) }), quality);
        }
        private int _rejectRecordWrites;
        private int _loseRecordAcknowledgements;
        private int _losePayloadAcknowledgements;
        private int _rejectPayloadWrites;
        private readonly ConcurrentDictionary<string, byte> _stored = new();
        public ConcurrentQueue<string> Arrivals { get; } = new();
        public ConcurrentQueue<(string? ExternalId, DateTimeOffset CreatedAt)> RecordPosts { get; } = new();
        public ConcurrentQueue<string> PayloadExternalIds { get; } = new();
        public ConcurrentQueue<string> PayloadBodies { get; } = new();
        public ConcurrentBag<string> ExternalIds { get; } = [];
        public ConcurrentQueue<JsonElement> Data { get; } = new();
        public ConcurrentQueue<JsonElement> EntityPatches { get; } = new();

        /// <summary>A session entity RedLeaf already holds (one another RedCompute mirrored).</summary>
        internal void SeedSession(string sessionId, object data) =>
            _sessionEntities[sessionId] = JsonSerializer.SerializeToElement(new
            {
                id = Guid.Parse("11111111-1111-1111-1111-111111111111"), slug = $"ai-session-seeded-{sessionId}", name = sessionId,
                data = JsonSerializer.SerializeToElement(data),
            });

        private FakeRedLeaf(WebApplication server) => _server = server;

        public SessionTranscriptPipeline Pipeline(SessionBindingTranscriptRoutes? bindings = null,
            ITranscriptSequenceStore? sequences = null, bool compactLive = false) =>
            new(_client, new WebSocketBroadcaster(), (_, _) => { }, null, sequences ?? new Sequences(), bindings, compactLive);

        public SessionTranscriptPipeline Pipeline(FrameSocket frames) =>
            new(_client, frames.Broadcaster, (_, _) => { }, null, new Sequences());

        /// <summary>The batched writer flushes on its own tick: wait for what it was handed, without a clock of its own.</summary>
        public Task WaitForArrivals(int count) => WaitFor(() => Arrivals.Count >= count);
        public Task WaitForRecordPosts(int count) => WaitFor(() => RecordPosts.Count >= count);

        private static async Task WaitFor(Func<bool> done)
        {
            var give = DateTime.UtcNow + Step.Backstop;
            while (!done())
            {
                if (DateTime.UtcNow > give) throw new TimeoutException("The batched writer never delivered the queued record");
                await Task.Delay(25);
            }
        }

        public static async Task<FakeRedLeaf> Start(bool rejectFirstRecordWrite = false,
            bool loseFirstRecordAcknowledgement = false, bool loseFirstPayloadAcknowledgement = false,
            bool rejectFirstPayloadWrite = false)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            var server = builder.Build();
            var f = new FakeRedLeaf(server)
            {
                _rejectRecordWrites = rejectFirstRecordWrite ? 1 : 0,
                _loseRecordAcknowledgements = loseFirstRecordAcknowledgement ? 1 : 0,
                _losePayloadAcknowledgements = loseFirstPayloadAcknowledgement ? 1 : 0,
                _rejectPayloadWrites = rejectFirstPayloadWrite ? 1 : 0,
            };
            server.MapGet("/api/entity-types/{type}", () => Results.Ok(new { slug = "ai-session" }));
            server.MapPut("/api/entities/by-slug/{slug}", async (HttpContext ctx, string slug) =>
            {
                using var json = await JsonDocument.ParseAsync(ctx.Request.Body);
                var data = json.RootElement.GetProperty("data");
                var id = Guid.Parse("11111111-1111-1111-1111-111111111111");
                f._sessionEntities[data.GetProperty("session_id").GetString()!] = JsonSerializer.SerializeToElement(new
                {
                    id, slug, name = json.RootElement.GetProperty("name").GetString(), data,
                });
                return Results.Ok(new { id });
            });
            server.MapGet("/api/entities", (HttpContext ctx) =>
            {
                var key = ctx.Request.Query["data.session_id"].ToString();
                return Results.Ok(new { items = f._sessionEntities.TryGetValue(key, out var entity) ? new[] { entity } : [] });
            });
            server.MapGet("/api/entities/{slug}", () => Results.Ok(new { id = Guid.Parse("11111111-1111-1111-1111-111111111111") }));
            server.MapPatch("/api/entities/{id}/data", async (HttpContext ctx) =>
            {
                using var json = await JsonDocument.ParseAsync(ctx.Request.Body);
                f.EntityPatches.Enqueue(json.RootElement.Clone());
                return Results.Ok();
            });
            server.MapPost("/api/streams/{stream}/records", async (HttpContext ctx) =>
            {
                if (Interlocked.Exchange(ref f._rejectRecordWrites, 0) == 1) return Results.StatusCode(503);
                using var body = await JsonDocument.ParseAsync(ctx.Request.Body);
                foreach (var record in body.RootElement.GetProperty("records").EnumerateArray())
                {
                    string? externalId = null;
                    if (record.TryGetProperty("external_id", out var id) && id.ValueKind == JsonValueKind.String)
                        f.ExternalIds.Add(externalId = id.GetString()!);
                    f.RecordPosts.Enqueue((externalId, record.GetProperty("created_at").GetDateTimeOffset()));
                    // RedLeaf's contract: an external_id is unique within the stream.
                    if (externalId is not null && !f._stored.TryAdd(externalId, 0)) continue;
                    var data = record.GetProperty("data");
                    f.Arrive(data.ValueKind == JsonValueKind.String ? data.GetString()! : data.GetRawText());
                }
                // Committed, but the producer never learns it (a timeout after RedLeaf's commit).
                if (Interlocked.Exchange(ref f._loseRecordAcknowledgements, 0) == 1) return Results.StatusCode(503);
                return Results.Ok(new { created = 1 });
            });
            server.MapPost("/api/streams/{stream}/records/payload", async (HttpContext ctx) =>
            {
                var form = await ctx.Request.ReadFormAsync();
                var externalId = form.ContainsKey("external_id") ? form["external_id"].ToString() : null;
                f.PayloadExternalIds.Enqueue(externalId ?? "(none)");
                if (Interlocked.Exchange(ref f._rejectPayloadWrites, 0) == 1) return Results.StatusCode(503);
                var payload = form.Files.GetFile("payload")!;
                if (externalId is null || f._stored.TryAdd(externalId, 0))
                {
                    using var body = new StreamReader(payload.OpenReadStream(), Encoding.UTF8);
                    f.PayloadBodies.Enqueue(await body.ReadToEndAsync(ctx.RequestAborted));
                    f.Arrive(form["data"].ToString());
                }
                if (Interlocked.Exchange(ref f._losePayloadAcknowledgements, 0) == 1) return Results.StatusCode(503);
                return Results.Ok(new
                {
                    id = 42L,
                    payload = new { available = true, length = payload.Length, contentType = "text/plain; charset=utf-8", encoding = "utf-8", sha256 = "" },
                });
            });
            server.Urls.Add("http://127.0.0.1:0");
            await server.StartAsync();
            f._client = new RedLeafStreamClient(server.Urls.Single(), "RedComputeTests", new JwtService(new JwtOptions { SigningKey = new string('a', 64) }));
            return f;
        }

        private void Arrive(string json)
        {
            using var data = JsonDocument.Parse(json);
            Data.Enqueue(data.RootElement.Clone());
            Arrivals.Enqueue($"{data.RootElement.GetProperty("event_type").GetString()}:{data.RootElement.GetProperty("sequence").GetInt64()}");
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync();
            await _server.DisposeAsync();
        }
    }
}
