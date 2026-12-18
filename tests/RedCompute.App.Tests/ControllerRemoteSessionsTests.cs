using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class ControllerRemoteSessionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "controller-remote-sessions-" + Guid.NewGuid().ToString("N"));
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly RemoteSessionPlacement Placement = new("node", "sessions", "fixture", "revision",
        "probe", "probe-local", "model", "low");
    private static readonly RemoteSessionPlacementPreview Preview = new("node", "sessions", "fixture", "revision",
        "probe", "probe-local", "ask", "ask");
    private static readonly RemoteSessionLifecycleThread Thread = new("runtime-session", "native-thread", "probe-local", "revision");

    [Fact]
    public void Remote_Nova_text_keeps_the_display_copy_separate_from_provider_context()
    {
        using var body = JsonDocument.Parse("""
            {"content":"Nova context followed by user text","displayContent":"user text","images":null,
             "metadata":{"app":"nova","discussionId":"0fdce5aa","internalMessage":false}}
            """);
        var input = UnifiedSessionEndpoints.RemoteSessions.ReadTextInput(body.RootElement, "nova");
        Assert.Equal("Nova context followed by user text", input.Text);
        Assert.Equal("user text", input.DisplayContent);
        Assert.Equal(body.RootElement.GetProperty("metadata").GetRawText(), input.MetadataJson);
        Assert.Throws<ControllerRemoteSessionException>(() =>
            UnifiedSessionEndpoints.RemoteSessions.ReadTextInput(body.RootElement, "codered"));
    }

    [Theory]
    [InlineData("{\"content\":\"prompt\",\"images\":[\"image\"]}")]
    [InlineData("{\"content\":\"prompt\",\"delivery\":\"interrupt-current\"}")]
    [InlineData("{\"content\":\"prompt\",\"metadata\":{\"app\":\"nova\",\"discussionId\":\"test\",\"expectedSteerMessageUid\":\"turn\"}}")]
    public void Remote_Nova_text_still_rejects_attachments_and_control_options(string json)
    {
        using var body = JsonDocument.Parse(json);
        var error = Assert.Throws<ControllerRemoteSessionException>(() =>
            UnifiedSessionEndpoints.RemoteSessions.ReadTextInput(body.RootElement, "nova"));
        Assert.Equal("remote_input_not_supported", error.Code);
    }

    [Fact]
    public async Task A_lost_start_can_only_replay_the_same_destination_and_resumes_the_same_native_thread()
    {
        var deliveries = new HashSet<(SessionRuntimeScope Scope, string Id, string Payload)>();
        var resumes = 0;
        var caller = Caller("owner");
        var controller = Open();
        Assert.Equal(Preview, await controller.ValidateAsync(caller, "key", Placement, default));
        Assert.Empty(deliveries);
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.StartAsync(caller, "key", Placement, default));
        var attempt = Assert.Single(deliveries);

        controller = Open();
        var conflict = await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.StartAsync(caller, "key", Placement with { Model = "different" }, default));
        Assert.Equal("remote_start_conflict", conflict.Code);
        Assert.Single(deliveries);

        var started = await controller.StartAsync(caller, "key", Placement, default);
        Assert.Equal(attempt.Scope, started.Scope);
        Assert.Equal(Thread, started.Thread);
        Assert.Single(deliveries);

        controller = Open();
        var forbidden = await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.ResumeAsync(Caller("somebody-else"), started.Scope.LogicalSessionId, "resume", default));
        Assert.Equal(404, forbidden.Status);
        Assert.Equal(0, resumes);
        Assert.Equal(started, await controller.ResumeAsync(caller, started.Scope.LogicalSessionId, "resume", default));
        Assert.Equal(1, resumes);

        ControllerRemoteSessions Open() => new(Queue(), (principal, scope, operation, requestId, payload, _) =>
        {
            Assert.Same(caller, principal);
            switch (operation)
            {
                case SessionRuntimeOperation.Inspect:
                    return Reply(HttpStatusCode.OK, Preview);
                case SessionRuntimeOperation.Start:
                    if (deliveries.Add((scope, requestId, Convert.ToBase64String(payload))))
                        throw new HttpRequestException("The destination started a native thread but the link dropped.");
                    return Reply(HttpStatusCode.Created, Thread);
                case SessionRuntimeOperation.Resume:
                    resumes++;
                    Assert.Equal(Thread.NativeThreadId, JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(payload, Json)!.NativeThreadId);
                    return Reply(HttpStatusCode.OK, Thread);
                default:
                    throw new InvalidOperationException();
            }
        });
    }

    [Fact]
    public async Task A_carried_session_is_adopted_once_under_its_own_id_and_then_resumes_as_a_remote_session()
    {
        var target = new RemoteSessionLaunchTarget(null, null);
        var revision = RemoteSessionRuntimeConfiguration.RemoteSessionLaunchTargetRevision;
        var placement = new RemoteSessionPlacement("node", "sessions", target.Reference, revision, "codex", "codex", null, null, target);
        var preview = new RemoteSessionPlacementPreview("node", "sessions", target.Reference, revision, "codex", "codex", "ask", "ask");
        var thread = new RemoteSessionLifecycleThread("binding-carried", "old-native", "codex", revision, LaunchTarget: target);
        var deliveries = new List<(SessionRuntimeScope Scope, string Id, RemoteSessionLifecycleRequest Request)>();
        var resumes = 0;
        var caller = Caller("owner");

        var invalid = await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            Open(thread).AdoptCarriedAsync(caller, "old-session", "old-native", placement with { Model = "other" }, default));
        Assert.Equal("invalid_remote_placement", invalid.Code);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Open(thread, loseReply: true).AdoptCarriedAsync(caller, "old-session", "old-native", placement, default));
        var adopted = await Open(thread).AdoptCarriedAsync(caller, "old-session", "old-native", placement, default);
        Assert.Equal(new SessionRuntimeScope("node", "sessions", "old-session", 0, "owner", target.Reference), adopted.Scope);
        Assert.Equal(thread, adopted.Thread);
        Assert.Equal(2, deliveries.Count);
        Assert.Single(deliveries.Select(delivery => (delivery.Scope, delivery.Id, delivery.Request)).Distinct());
        Assert.StartsWith("carried-", deliveries[0].Id);
        Assert.Equal(new RemoteCarriedSession("old-session", "old-native"), deliveries[0].Request.Carried);
        Assert.Equal(target, deliveries[0].Request.LaunchTarget);

        // Asking again finds the committed binding; the session is an ordinary remote session from now on.
        Assert.Equal(adopted, await Open(thread).AdoptCarriedAsync(caller, "old-session", "old-native", placement, default));
        Assert.Equal(2, deliveries.Count);
        Assert.Equal(adopted, await Open(thread).ResumeAsync(caller, "old-session", "resume", default));
        Assert.Equal(1, resumes);

        // A worker that answers another native thread is refused and nothing is bound.
        var mismatch = await Assert.ThrowsAsync<ControllerRemoteSessionException>(() => Open(thread with { NativeThreadId = "other" })
            .AdoptCarriedAsync(caller, "second-session", "second-native", placement, default));
        Assert.Equal("remote_thread_mismatch", mismatch.Code);

        ControllerRemoteSessions Open(RemoteSessionLifecycleThread answer, bool loseReply = false) => new(Queue(),
            (principal, scope, operation, requestId, payload, _) =>
            {
                Assert.Same(caller, principal);
                switch (operation)
                {
                    case SessionRuntimeOperation.Inspect:
                        return Reply(HttpStatusCode.OK, preview);
                    case SessionRuntimeOperation.AdoptCarried:
                        deliveries.Add((scope, requestId, JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(payload, Json)!));
                        if (loseReply) throw new HttpRequestException("The worker took the session over but the link dropped.");
                        return Reply(HttpStatusCode.Created, answer);
                    case SessionRuntimeOperation.Resume:
                        resumes++;
                        return Reply(HttpStatusCode.OK, answer);
                    default:
                        throw new InvalidOperationException(operation.ToString());
                }
            });
    }

    [Fact]
    public async Task A_preview_with_a_different_provider_cannot_open_a_thread()
    {
        var commands = new List<SessionRuntimeOperation>();
        var controller = new ControllerRemoteSessions(Queue(), (_, _, operation, _, _, _) =>
        {
            commands.Add(operation);
            return Reply(HttpStatusCode.OK, Preview with { ProviderId = "different" });
        });

        var failure = await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            controller.StartAsync(Caller("owner"), "key", Placement, default));
        Assert.Equal("remote_placement_mismatch", failure.Code);
        Assert.Equal([SessionRuntimeOperation.Inspect], commands);
    }

    [Fact]
    public async Task A_remote_delivery_stays_the_fifo_head_across_a_controller_restart()
    {
        using var fixture = new SessionRecoveryTests.Fixture("maintenance_restart");
        var scope = new SessionRuntimeScope(Placement.NodeId, Placement.RuntimeId, "remote-logical", 0, "owner", Placement.Workspace);
        var binding = new ControllerRemoteSession(scope, Placement, Preview, Thread);
        var store = fixture.Store;
        await store.ReserveControllerRemoteStartAsync(scope, Placement, Preview, default);
        await store.CommitControllerRemoteStartAsync(binding, default);
        var first = (await store.EnqueueAsync(fixture.Submission("first") with { SessionId = scope.LogicalSessionId })).Item;
        var second = (await store.EnqueueAsync(fixture.Submission("second") with { SessionId = scope.LogicalSessionId })).Item;

        Assert.Null(await store.ClaimControllerRemoteInputAsync(binding with { Scope = scope with { OwnerId = "different" } }, first.Id, default));
        var admitted = await store.ClaimControllerRemoteInputAsync(binding, first.Id, default);
        Assert.Equal(first.Id, admitted!.Id);
        Assert.Equal(SessionInputQueueState.Delivering, admitted.State);
        Assert.Equal(1, admitted.AttemptCount);

        store = new SessionInputQueueStore(fixture.Config, fixture.Attachments);
        Assert.Equal(0, await store.RecoverExpiredLeasesAsync());
        Assert.Contains(scope.LogicalSessionId, await store.GetRunnableSessionIdsAsync());
        var again = await store.ClaimControllerRemoteInputAsync(binding, first.Id, default);
        Assert.Equal(first.Id, again!.Id);
        Assert.Equal(1, again.AttemptCount);
        var cancel = await Assert.ThrowsAsync<SessionInputQueueStoreException>(() => store.CancelAsync(scope.LogicalSessionId, first.Id, "owner"));
        Assert.Equal("delivery_in_progress", cancel.Code);
        Assert.Equal(SessionInputQueueState.Pending, (await store.GetAsync(scope.LogicalSessionId, second.Id, "owner"))!.State);

        await store.MarkDeliveredAsync([again], first.MessageUid);
        // A verified receipt or recovery token for the previous head cannot admit its successor.
        Assert.Null(await store.ClaimControllerRemoteInputAsync(binding, first.Id, default));
        Assert.Equal(SessionInputQueueState.Pending, (await store.GetAsync(scope.LogicalSessionId, second.Id, "owner"))!.State);
        Assert.Equal(second.Id, (await store.ClaimControllerRemoteInputAsync(binding, second.Id, default))!.Id);
        Assert.Contains(scope.LogicalSessionId, await store.GetRunnableSessionIdsAsync());
    }

    [Fact]
    public async Task An_offline_inspection_lease_does_not_prove_a_prompt_was_dispatched()
    {
        using var fixture = new SessionRecoveryTests.Fixture("maintenance_restart");
        var scope = new SessionRuntimeScope(Placement.NodeId, Placement.RuntimeId, "remote-logical", 0, "owner", Placement.Workspace);
        var binding = new ControllerRemoteSession(scope, Placement, Preview, Thread);
        var store = fixture.Store;
        await store.ReserveControllerRemoteStartAsync(scope, Placement, Preview, default);
        await store.CommitControllerRemoteStartAsync(binding, default);
        var first = (await store.EnqueueAsync(fixture.Submission("first") with { SessionId = scope.LogicalSessionId })).Item;
        var next = (await store.EnqueueAsync(fixture.Submission("next") with { SessionId = scope.LogicalSessionId })).Item;
        var claimed = await store.ClaimControllerRemoteInputAsync(binding, first.Id, default);
        Assert.NotNull(claimed);

        store = new SessionInputQueueStore(fixture.Config, fixture.Attachments);
        Assert.False(await store.HasUnsettledControllerRemoteDispatchAsync(scope.LogicalSessionId, default));
        Assert.False(await store.MarkControllerRemoteDispatchIssuedAsync(binding, next.Id, default));
        Assert.False(await store.MarkControllerRemoteDispatchIssuedAsync(binding with { Scope = scope with { Generation = 1 } }, first.Id, default));
        Assert.True(await store.MarkControllerRemoteDispatchIssuedAsync(binding, first.Id, default));
        Assert.True(await store.MarkControllerRemoteDispatchIssuedAsync(binding, first.Id, default));

        store = new SessionInputQueueStore(fixture.Config, fixture.Attachments);
        Assert.True(await store.HasUnsettledControllerRemoteDispatchAsync(scope.LogicalSessionId, default));
        await store.MarkDeliveredAsync([claimed], first.MessageUid);
        Assert.False(await store.HasUnsettledControllerRemoteDispatchAsync(scope.LogicalSessionId, default));
        Assert.Equal(next.Id, (await store.GetHeadAsync(scope.LogicalSessionId))!.Id);
    }

    [Fact]
    public async Task Workspace_authority_requires_the_exact_reserved_or_active_binding()
    {
        var store = Queue();
        var agent = Guid.NewGuid();
        var reference = $"workspace:{agent:D}";
        var placement = Placement with { Workspace = reference, LaunchTarget = new(new(agent), null) };
        var preview = Preview with { Workspace = reference };
        var scope = new SessionRuntimeScope(placement.NodeId, placement.RuntimeId, "remote-workspace", 0, "owner", reference);
        var binding = new WorkspaceMountBinding(scope, agent);
        Assert.Null(await store.ReadRemoteWorkspaceBindingAsync(binding, scope.NodeId, default));

        await store.ReserveControllerRemoteStartAsync(scope, placement, preview, default);
        Assert.Equal(binding, await store.ReadRemoteWorkspaceBindingAsync(binding, scope.NodeId, default));
        Assert.Null(await store.ReadRemoteWorkspaceBindingAsync(binding, "wrong-peer", default));
        Assert.Null(await store.ReadRemoteWorkspaceBindingAsync(binding with { Scope = scope with { Generation = 1 } }, scope.NodeId, default));
        Assert.Null(await store.ReadRemoteWorkspaceBindingAsync(binding with { Scope = scope with { OwnerId = "other-owner" } }, scope.NodeId, default));
        Assert.Null(await store.ReadRemoteWorkspaceBindingAsync(binding with { Scope = scope with { RuntimeId = "other-runtime" } }, scope.NodeId, default));
        var other = Guid.NewGuid();
        var otherBinding = new WorkspaceMountBinding(scope with { AccessScope = $"workspace:{other:D}" }, other);
        Assert.Null(await store.ReadRemoteWorkspaceBindingAsync(otherBinding, scope.NodeId, default));

        await store.CommitControllerRemoteStartAsync(new(scope, placement, preview, Thread), default);
        var reopened = Queue();
        Assert.Equal(binding, await reopened.ReadRemoteWorkspaceBindingAsync(binding, scope.NodeId, default));
        Assert.Null(await reopened.ReadRemoteWorkspaceBindingAsync(otherBinding, scope.NodeId, default));
    }

    [Fact]
    public async Task Remote_workspace_reads_reach_the_kernel_only_after_exact_binding_authorization()
    {
        var store = Queue();
        var agent = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var reference = $"workspace:{agent:D}";
        var placement = Placement with { Workspace = reference, LaunchTarget = new(new(agent), null) };
        var preview = Preview with { Workspace = reference };
        var scope = new SessionRuntimeScope(placement.NodeId, placement.RuntimeId, "remote-workspace-read", 0, "owner", reference);
        var binding = new WorkspaceMountBinding(scope, agent);
        var calls = 0;
        using var http = new HttpClient(new WorkspaceKernelHandler(async (message, ct) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, message.Method);
            using var body = JsonDocument.Parse(await message.Content!.ReadAsByteArrayAsync(ct));
            var root = body.RootElement;
            if (message.RequestUri!.AbsolutePath == "/api/compute/workspaces/probe")
            {
                Assert.Equal(scope.LogicalSessionId, root.GetProperty("sessionId").GetString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { workspaceId = workspace })),
                };
            }

            Assert.Equal("/api/compute/workspaces/read", message.RequestUri.AbsolutePath);
            Assert.Equal(scope.OwnerId, root.GetProperty("scope").GetProperty("ownerId").GetString());
            Assert.Equal(workspace, root.GetProperty("workspaceId").GetGuid());
            Assert.Equal("memory/Fixture.md", root.GetProperty("path").GetString());
            Assert.Equal(5, root.GetProperty("length").GetInt32());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("bytes"u8.ToArray()) };
        })) { BaseAddress = new Uri("http://127.0.0.1:18804") };
        using var projection = new KernelWorkspaceProjectionClient(store, http);
        var probe = new WorkspaceProjectionRequest(binding, WorkspaceProjectionOperation.Probe);
        Assert.Equal(403, (await projection.ProjectAsync(scope.NodeId, probe, default, default)).Status.StatusCode);
        Assert.Equal(0, calls);

        await store.ReserveControllerRemoteStartAsync(scope, placement, preview, default);
        Assert.Equal(422, (await projection.ProjectAsync("other-peer", probe, default, default)).Status.StatusCode);
        Assert.Equal(workspace, (await projection.ProjectAsync(scope.NodeId, probe, default, default)).Status.WorkspaceId);
        var read = new WorkspaceProjectionRequest(binding, WorkspaceProjectionOperation.Read, "memory/Fixture.md",
            Length: 5, WorkspaceId: workspace);
        var reply = await projection.ProjectAsync(scope.NodeId, read, default, default);
        Assert.Equal(200, reply.Status.StatusCode);
        Assert.Equal("bytes"u8.ToArray(), reply.Body);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_mutation_relays_require_an_active_binding_and_preserve_revision_conflicts_and_receipts(bool create)
    {
        var store = Queue();
        var agent = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var reference = $"workspace:{agent:D}";
        var placement = Placement with { Workspace = reference, LaunchTarget = new(new(agent), null) };
        var preview = Preview with { Workspace = reference };
        var scope = new SessionRuntimeScope(placement.NodeId, placement.RuntimeId, "remote-workspace-save", 0, "owner", reference);
        var content = "fixture é"u8.ToArray();
        var operation = Guid.NewGuid();
        var page = Guid.NewGuid();
        var parent = create ? Guid.NewGuid() : (Guid?)null;
        var revision = create ? 0u : 2u;
        var commit = new WorkspaceProjectionRequest(new(scope, agent),
            create ? WorkspaceProjectionOperation.Create : WorkspaceProjectionOperation.Commit, "memory/Fixture.md",
            Length: content.Length, OperationId: operation, PageId: page, BaseRevision: revision, WorkspaceId: workspace,
            ParentId: parent);
        var receipt = new WorkspaceProjectionRequest(commit.Binding, WorkspaceProjectionOperation.Receipt,
            OperationId: operation, WorkspaceId: workspace);
        var calls = 0;
        using var http = new HttpClient(new WorkspaceKernelHandler(async (message, ct) =>
        {
            calls++;
            using var body = JsonDocument.Parse(await message.Content!.ReadAsByteArrayAsync(ct));
            var root = body.RootElement;
            var binding = root.GetProperty("scope");
            Assert.Equal(scope.LogicalSessionId, binding.GetProperty("sessionId").GetString());
            Assert.Equal(scope.OwnerId, binding.GetProperty("ownerId").GetString());
            Assert.Equal(scope.Generation, binding.GetProperty("generation").GetInt64());
            Assert.Equal(agent, binding.GetProperty("agentId").GetGuid());
            Assert.Equal(workspace, root.GetProperty("workspaceId").GetGuid());
            Assert.Equal(operation, root.GetProperty("operationId").GetGuid());
            if (message.RequestUri!.AbsolutePath == "/api/compute/workspaces/commit")
            {
                Assert.Equal(content, root.GetProperty("content").GetBytesFromBase64());
                Assert.Equal(page, root.GetProperty("pageId").GetGuid());
                Assert.Equal(commit.Path, root.GetProperty("path").GetString());
                Assert.Equal(revision, root.GetProperty("baseRevision").GetUInt32());
                var actualParent = root.GetProperty("parentId");
                if (create) Assert.Equal(parent, actualParent.GetGuid());
                else Assert.Equal(JsonValueKind.Null, actualParent.ValueKind);
                if (calls == 1)
                    return new(HttpStatusCode.Conflict) { Content = new StringContent("""{"error":"workspace_revision_conflict"}""") };
            }
            else
            {
                Assert.Equal("/api/compute/workspaces/receipt", message.RequestUri.AbsolutePath);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"revision":3}""") };
        })) { BaseAddress = new Uri("http://127.0.0.1:18804") };
        using var projection = new KernelWorkspaceProjectionClient(store, http);

        await store.ReserveControllerRemoteStartAsync(scope, placement, preview, default);
        Assert.Equal("workspace_binding_refused", (await projection.ProjectAsync(scope.NodeId, commit, content, default)).Status.Error);
        Assert.Equal(0, calls);

        await store.CommitControllerRemoteStartAsync(new(scope, placement, preview, Thread), default);
        Assert.Equal("workspace_request_invalid", (await projection.ProjectAsync(scope.NodeId, commit, default, default)).Status.Error);
        Assert.Equal(0, calls);
        Assert.Equal(WorkspaceProjectionReply.Error(409, "workspace_revision_conflict").Status,
            (await projection.ProjectAsync(scope.NodeId, commit, content, default)).Status);
        var saved = await projection.ProjectAsync(scope.NodeId, commit, content, default);
        var replay = await projection.ProjectAsync(scope.NodeId, receipt, default, default);
        Assert.Equal(new WorkspaceProjectionStatus(200, Revision: 3, WorkspaceId: workspace), saved.Status);
        Assert.Equal(saved.Status, replay.Status);
        Assert.Empty(saved.Body);
        Assert.Empty(replay.Body);
        Assert.Equal(3, calls);
    }

    private sealed class WorkspaceKernelHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => send(request, ct);
    }

    private SessionInputQueueStore Queue()
    {
        Directory.CreateDirectory(_root);
        var config = new RedComputeConfig();
        return new(config, new InputAttachmentStore(config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db")));
    }

    private static ClaimsPrincipal Caller(string owner) => new(new ClaimsIdentity([new Claim("sub", owner)], "test-signed"));

    private static Task<(HttpStatusCode Status, byte[] Body)> Reply<T>(HttpStatusCode status, T body) =>
        Task.FromResult((status, JsonSerializer.SerializeToUtf8Bytes(body, Json)));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
