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
