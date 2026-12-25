using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.App.Services.Nodes;
using RedCompute.App.Services.SessionBindings;
using RedCompute.Core.Sessions;
using RedCompute.App.Services.Placement;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk.Hosting;
using RedCompute.Core.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.NodeLink;
using Xunit;

namespace RedCompute.App.Tests;

[Collection("Unified session endpoint mapping")]
public sealed class RemoteSessionEndpointsTests
{
    [Fact]
    public async Task A_session_the_former_node_zero_ran_resumes_on_the_node_it_became()
    {
        await using var leaf = await TranscriptMirrorOrderTests.FakeRedLeaf.Start();
        using var fixture = new SessionRecoveryTests.Fixture("maintenance_restart");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var nodeId = NodeTestKit.RemoteId(2);
        var nodes = NodeTestKit.Registry();
        nodes.ApplyKernelNodes([NodeTestKit.Kernel(nodeId, name: "OLD-PC", owner: "owner")]);
        var target = new RemoteSessionLaunchTarget(null, null);
        var revision = RemoteSessionRuntimeConfiguration.RemoteSessionLaunchTargetRevision;
        var adoptions = new List<(SessionRuntimeScope Scope, RemoteSessionLifecycleRequest Request)>();
        var resumes = 0;
        var controller = new ControllerRemoteSessions(fixture.Store, (_, scope, operation, _, bytes, _) =>
        {
            var request = JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(bytes, json)!;
            var thread = new RemoteSessionLifecycleThread("binding-carried", "old-native", "codex", revision, LaunchTarget: target);
            switch (operation)
            {
                case SessionRuntimeOperation.Inspect:
                    return Reply(HttpStatusCode.OK, new RemoteSessionPlacementPreview(nodeId, "sessions", "scratch", revision,
                        "codex", "codex", "ask", "ask"));
                case SessionRuntimeOperation.AdoptCarried:
                    adoptions.Add((scope, request));
                    return Reply(HttpStatusCode.Created, thread);
                case SessionRuntimeOperation.Resume:
                    resumes++;
                    return Reply(HttpStatusCode.OK, thread);
                default:
                    throw new InvalidOperationException(operation.ToString());
            }
        });
        var jobs = new ClaudeDeveloperInstructionsTests.MemoryJobTracker();
        var queue = fixture.Service();
        queue.BindingCommands = new SessionBindingCommands(fixture.Registry, new SessionBindingTranscriptRoutes(fixture.Store));
        var reader = leaf.SessionReader(fixture);
        var remote = new UnifiedSessionEndpoints.RemoteSessions(controller, reader, leaf.StreamClient, jobs, queue);
        await using var app = WebApplication.CreateSlimBuilder().Build();
        UnifiedSessionEndpoints.Map(new EndpointRegistry(app), fixture.Registry, jobs, (_, _) => { }, fixture.Config,
            redLeafReader: reader, attachmentStore: fixture.Attachments, inputQueue: queue, nodes: nodes, remote: remote,
            placementAuthority: new(new(nodes, null, null, null), null, (_, _) => { }));
        leaf.SeedSession("carried-1", new
        {
            session_id = "carried-1", provider = "codex", external_session_id = "old-native", user_id = "owner",
            node_id = nodeId, status = "Stopped", project_path = @"C:\work\project",
        });
        leaf.SeedSession("carried-opencode", new
        {
            session_id = "carried-opencode", provider = "opencode", external_session_id = "x", user_id = "owner", node_id = nodeId,
        });
        leaf.SeedSession("node-zero-session", new
        {
            session_id = "node-zero-session", provider = "codex", external_session_id = "x", user_id = "owner",
            node_id = nodes.LocalNodeId,
        });

        // Neither someone else's nor a session of node zero (or no node): the route answers as before.
        Assert.Equal(404, (await Resume("carried-1", owner: "someone-else")).Status);
        Assert.Equal(404, (await Resume("node-zero-session")).Status);
        Assert.Equal(404, (await Resume("carried-1", signed: false)).Status);
        Assert.Equal(("node_offline", 409), await Error("carried-1"));
        nodes.AttachRemoteHosts(_ => nodes.LocalHost);
        nodes.LinkUp(nodeId, new NodeLinkState("link", NodeTestKit.Now, NodeTestKit.Now, null, null, 1,
            [LinkFeatures.RuntimeV1, LinkFeatures.ForwardHttpV1], "0.2.0", false, null));
        Assert.Equal(("provider_unavailable_on_node", 409), await Error("carried-1"));
        nodes.ApplyRuntimes(nodeId, [Worker([SessionRuntimeProtocol.Kind, SessionRuntimeProtocol.ManagedStartCapability])]);
        Assert.Equal(("resume_not_supported", 422), await Error("carried-1"));
        Assert.Equal(("resume_not_supported", 422), await Error("carried-opencode"));
        Assert.Empty(adoptions);

        nodes.ApplyRuntimes(nodeId, [Worker([SessionRuntimeProtocol.Kind, SessionRuntimeProtocol.ManagedStartCapability,
            SessionRuntimeProtocol.ResumeCarriedCapability])]);
        var resumed = await Resume("carried-1");
        Assert.Equal(200, resumed.Status);
        Assert.Equal(nodeId, resumed.Body.GetProperty("nodeId").GetString());
        Assert.Equal("old-native", resumed.Body.GetProperty("providerSessionId").GetString());
        var (scope, request) = Assert.Single(adoptions);
        Assert.Equal(new SessionRuntimeScope(nodeId, "sessions", "carried-1", 0, "owner", "scratch"), scope);
        Assert.Equal(new RemoteCarriedSession("carried-1", "old-native"), request.Carried);
        Assert.Equal(("codex", revision, target), (request.ProviderInstanceId, request.Revision, request.LaunchTarget));
        var patch = Assert.Single(leaf.EntityPatches);
        Assert.Equal(nodeId, patch.GetProperty("node_id").GetString());
        Assert.Equal("Idle", patch.GetProperty("status").GetString());
        Assert.Equal("sessions", patch.GetProperty("placement").GetProperty("sessionRuntime").GetProperty("id").GetString());

        // Bound now: the next resume is the ordinary remote one, on the same worker and native thread.
        Assert.Equal(200, (await Resume("carried-1")).Status);
        Assert.Single(adoptions);
        Assert.Equal(1, resumes);

        HostRuntime Worker(string[] capabilities) => new("sessions", SessionRuntimeProtocol.Kind, "Session runtime",
            HostRuntimeManagement.Attach, true, BackendStatus.Running, null, "cpu", capabilities, [18820], null);

        Task<(HttpStatusCode Status, byte[] Body)> Reply<T>(HttpStatusCode status, T body)
            => Task.FromResult((status, JsonSerializer.SerializeToUtf8Bytes(body, json)));

        async Task<(string?, int)> Error(string id)
        {
            var answer = await Resume(id);
            return (answer.Body.TryGetProperty("error", out var code) ? code.GetString() : null, answer.Status);
        }

        async Task<(int Status, JsonElement Body)> Resume(string id, bool signed = true, string owner = "owner")
        {
            const string path = "/ai-session/sessions/{id}/resume";
            var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
                .Single(value => value.RoutePattern.RawText == path
                    && value.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("POST"));
            var context = new DefaultHttpContext { RequestServices = app.Services };
            ExecutionIdentity? identity = null;
            if (signed)
            {
                SessionRollbackTests.Identify(context, "agent", owner);
                identity = (ExecutionIdentity)context.Items[ExecutionIdentityClaims.HttpContextItemKey]!;
                ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim("execution_identity", JsonSerializer.Serialize(identity, json)));
            }
            context.SetEndpoint(endpoint);
            context.Request.Method = "POST";
            context.Request.Path = path.Replace("{id}", id);
            context.Request.RouteValues["id"] = id;
            using var response = new MemoryStream();
            context.Response.Body = response;
            using var executing = identity is null ? null : ExecutionContextScope.Push(identity);
            await endpoint.RequestDelegate!(context);
            response.Position = 0;
            using var result = await JsonDocument.ParseAsync(response);
            return (context.Response.StatusCode, result.RootElement.Clone());
        }
    }

    [Fact]
    public async Task Ordinary_routes_validate_start_resume_and_admit_a_remote_session_with_signed_authority()
    {
        await using var leaf = await TranscriptMirrorOrderTests.FakeRedLeaf.Start();
        using var fixture = new SessionRecoveryTests.Fixture("maintenance_restart");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var nodeId = NodeTestKit.RemoteId(1);
        var nodes = NodeTestKit.Registry();
        nodes.ApplyKernelNodes([NodeTestKit.Kernel(nodeId, name: "TITINE-VI", owner: "owner")]);
        var preview = new RemoteSessionPlacementPreview(nodeId, "sessions", "workspace", "revision", "codex", "probe", "ask", "ask");
        var thread = new RemoteSessionLifecycleThread("native-session", "native-thread", "probe", "revision",
            "resolved-probe-model", "low", DateTimeOffset.UnixEpoch);
        var starts = 0;
        var resumes = 0;
        var permissionDecisions = 0;
        SessionRuntimeScope? activeScope = null;
        var browserPrompt = JsonSerializer.SerializeToElement(new { command = "echo test fixture" });
        var controller = new ControllerRemoteSessions(fixture.Store, (_, scope, operation, key, bytes, _) =>
        {
            Assert.Equal("owner", scope.OwnerId);
            var request = JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(bytes, json)!;
            if (request.LaunchTarget is { } launch)
            {
                Assert.Equal(new RemoteSessionLaunchTarget(null, null), launch);
                Assert.Equal("scratch", scope.AccessScope);
                Assert.Equal("codex", request.ProviderInstanceId);
                Assert.Equal(0, scope.Generation);
                return operation switch
                {
                    SessionRuntimeOperation.Inspect => Reply(HttpStatusCode.OK, preview with
                    {
                        Workspace = "scratch", Revision = request.Revision, ProviderInstanceId = "codex",
                    }),
                    SessionRuntimeOperation.Start => Reply(HttpStatusCode.Created, StartTyped()),
                    _ => throw new InvalidOperationException(),
                };
                RemoteSessionLifecycleThread StartTyped()
                {
                    starts++;
                    return thread with { Revision = request.Revision, ProviderInstanceId = "codex", LaunchTarget = launch };
                }
            }
            switch (operation)
            {
                case SessionRuntimeOperation.Inspect: return Reply(HttpStatusCode.OK, preview);
                case SessionRuntimeOperation.Start:
                    Assert.Equal("start", key);
                    if (activeScope is null)
                    {
                        starts++;
                        activeScope = scope;
                        throw new TaskCanceledException("The remote runtime start reply timed out.", new TimeoutException());
                    }
                    Assert.Equal(activeScope, scope);
                    return Reply(HttpStatusCode.Created, thread);
                case SessionRuntimeOperation.ReadEvents:
                    Assert.Equal(activeScope, scope);
                    var pending = new PendingSessionQuestion
                    {
                        RequestId = "tool-request", Kind = PendingSessionQuestion.PermissionKind, ToolName = "Bash",
                        Permission = new() { ToolName = "Bash", Summary = "echo test fixture", Input = browserPrompt },
                        AskedAt = DateTimeOffset.UtcNow, Questions = JsonSerializer.SerializeToElement(Array.Empty<object>()),
                        Input = browserPrompt,
                    };
                    return Reply(HttpStatusCode.OK, new RemoteSessionEventPage(0, 0, false, [], [pending]));
                case SessionRuntimeOperation.ResolvePermission:
                    Assert.Equal(activeScope, scope);
                    Assert.Equal(thread.RuntimeSessionId, request.RuntimeSessionId);
                    Assert.Equal(thread.NativeThreadId, request.NativeThreadId);
                    Assert.Equal(new RemotePermissionDecision("tool-request", SessionPermissionDecisions.AllowOnce), request.PermissionDecision);
                    permissionDecisions++;
                    return Reply(HttpStatusCode.OK, new RemotePermissionReceipt("tool-request", request.PermissionDecision!.Decision));
                case SessionRuntimeOperation.Resume:
                    resumes++;
                    Assert.Equal(thread.NativeThreadId, JsonSerializer.Deserialize<RemoteSessionLifecycleRequest>(bytes, json)!.NativeThreadId);
                    return Reply(HttpStatusCode.OK, thread);
                default:
                    throw new InvalidOperationException();
            }
        });
        var jobs = new ClaudeDeveloperInstructionsTests.MemoryJobTracker();
        var queue = fixture.Service();
        var bindingRoutes = new SessionBindingTranscriptRoutes(fixture.Store);
        queue.BindingCommands = new SessionBindingCommands(fixture.Registry, bindingRoutes);
        var reader = leaf.SessionReader(fixture);
        var remote = new UnifiedSessionEndpoints.RemoteSessions(controller, reader, leaf.StreamClient, jobs, queue);
        await using var app = WebApplication.CreateSlimBuilder().Build();
        UnifiedSessionEndpoints.Map(new EndpointRegistry(app), fixture.Registry, jobs, (_, _) => { }, fixture.Config,
            redLeafReader: reader, attachmentStore: fixture.Attachments, inputQueue: queue, nodes: nodes, remote: remote,
            placementAuthority: new(new(nodes, null, null, null), null, (_, _) => { }));

        var denied = await Call("POST", "/ai-session/sessions", Start(false), key: "start", signed: false);
        Assert.Equal(401, denied.Status);
        var validation = await Call("POST", "/ai-session/sessions", Start(true), key: "start");
        Assert.Equal(200, validation.Status);
        Assert.True(validation.Body.GetProperty("eligible").GetBoolean());
        Assert.Equal(0, starts);

        var timeout = await Call("POST", "/ai-session/sessions", Start(false), key: "start");
        Assert.Equal(504, timeout.Status);
        Assert.Equal("remote_native_start_timeout", timeout.Body.GetProperty("error").GetString());
        Assert.True(timeout.Body.GetProperty("retryable").GetBoolean());
        var retryKey = timeout.Body.GetProperty("idempotencyKey").GetString();
        Assert.Equal("start", retryKey);
        Assert.Equal(1, starts);

        var creation = await Call("POST", "/ai-session/sessions", Start(false), key: retryKey);
        Assert.Equal(201, creation.Status);
        var id = creation.Body.GetProperty("id").GetString()!;
        Assert.Equal(nodeId, creation.Body.GetProperty("nodeId").GetString());
        Assert.Equal("native-thread", creation.Body.GetProperty("providerSessionId").GetString());
        Assert.Equal("resolved-probe-model", creation.Body.GetProperty("model").GetString());
        Assert.Equal("low", creation.Body.GetProperty("effort").GetString());
        Assert.Equal(1, starts);
        Assert.Equal(404, (await Call("POST", "/ai-session/sessions/{id}/resume", null, id, owner: "someone-else")).Status);
        Assert.Equal(0, resumes);
        Assert.Equal(200, (await Call("POST", "/ai-session/sessions/{id}/resume", null, id)).Status);
        Assert.Equal(1, resumes);
        Assert.Equal(1, starts);

        var readContext = new DefaultHttpContext();
        SessionRollbackTests.Identify(readContext, "agent");
        var polled = await controller.PollTranscriptAsync(readContext.User, id, leaf.Pipeline(bindingRoutes,
            new TranscriptSequenceStore(fixture.Attachments.DatabasePath)), default);
        Assert.True(polled.Changed);
        Assert.True(polled.CaughtUp);
        const string detailRoute = "/ai-session/sessions/{id}";
        var detail = await Call("GET", detailRoute, null, id, tail: 0);
        Assert.Equal(200, detail.Status);
        Assert.Equal((int)SessionStatus.Active, detail.Body.GetProperty("session").GetProperty("status").GetInt32());
        Assert.Equal("awaiting_answer", detail.Body.GetProperty("session").GetProperty("workState").GetString());
        var approval = Assert.Single(detail.Body.GetProperty("pendingQuestions").EnumerateArray());
        var requestId = approval.GetProperty("requestId").GetString();
        Assert.Equal($"remote-permission:{id}:0:tool-request", requestId);
        Assert.Equal("echo test fixture", approval.GetProperty("permission").GetProperty("summary").GetString());
        const string approvalRoute = "/ai-session/sessions/{id}/question";
        var decision = new { requestId, decision = "allow_once" };
        var agentApproval = await Call("POST", approvalRoute, decision, id);
        Assert.Equal(403, agentApproval.Status);
        Assert.Equal("approval_requires_person", agentApproval.Body.GetProperty("error").GetString());
        Assert.Equal(404, (await Call("POST", approvalRoute, decision, id, owner: "another", caller: "nova through the kernel")).Status);
        Assert.Equal(409, (await Call("POST", approvalRoute, new { requestId = $"remote-permission:{id}:1:tool-request", decision = "allow_once" },
            id, caller: "nova through the kernel")).Status);
        Assert.Equal(409, (await Call("POST", approvalRoute, new { requestId = "remote-permission:another-session:0:tool-request", decision = "allow_once" },
            id, caller: "nova through the kernel")).Status);
        Assert.Equal(0, permissionDecisions);
        var approved = await Call("POST", approvalRoute, decision, id, caller: "nova through the kernel");
        Assert.Equal(200, approved.Status);
        Assert.Equal("allowed_once", approved.Body.GetProperty("outcome").GetString());
        Assert.Equal(1, permissionDecisions);
        var cleared = await Call("GET", detailRoute, null, id, tail: 0);
        Assert.Empty(cleared.Body.GetProperty("pendingQuestions").EnumerateArray());

        const string offlineRoute = "/ai-session/sessions/offline-nodes";
        var offline = await Call("GET", offlineRoute, null, sessionIds: [id, id, "unknown"]);
        Assert.Equal(200, offline.Status);
        var item = Assert.Single(offline.Body.GetProperty("items").EnumerateArray());
        Assert.Equal(id, item.GetProperty("sessionId").GetString());
        Assert.Equal("TITINE-VI", item.GetProperty("name").GetString());
        Assert.Equal(401, (await Call("GET", offlineRoute, null, signed: false, sessionIds: [id])).Status);
        Assert.Empty((await Call("GET", offlineRoute, null, owner: "someone-else", sessionIds: [id])).Body.GetProperty("items").EnumerateArray());
        Assert.Equal(400, (await Call("GET", offlineRoute, null, sessionIds: Enumerable.Repeat(id, 65).ToArray())).Status);

        nodes.LinkUp(nodeId, new NodeLinkState("link", NodeTestKit.Now, NodeTestKit.Now, null, null, 1, [], "0.2.0", false, null));
        Assert.Empty((await Call("GET", offlineRoute, null, sessionIds: [id])).Body.GetProperty("items").EnumerateArray());
        nodes.LinkDown(nodeId, "link", "disconnected");
        Assert.Single((await Call("GET", offlineRoute, null, sessionIds: [id])).Body.GetProperty("items").EnumerateArray());

        var input = await Call("POST", "/ai-session/sessions/{id}/message", new { content = "one prompt", messageUid = "first" }, id);
        Assert.Equal(202, input.Status);
        var itemId = input.Body.GetProperty("queueItemId").GetString()!;
        var receipt = await Call("GET", "/ai-session/sessions/{id}/input-queue/{itemId}", null, id, itemId);
        Assert.Equal(200, receipt.Status);
        Assert.Equal("first", receipt.Body.GetProperty("messageUid").GetString());
        Assert.Equal(404, (await Call("GET", "/ai-session/sessions/{id}/input-queue/{itemId}", null, id, itemId,
            owner: "someone-else")).Status);

        nodes.AttachRemoteHosts(_ => nodes.LocalHost);
        nodes.LinkUp(nodeId, new NodeLinkState("typed-link", NodeTestKit.Now, NodeTestKit.Now, null, null, 1,
            [LinkFeatures.RuntimeV1, LinkFeatures.ForwardHttpV1], "0.2.0", false, null));
        nodes.ApplyRuntimes(nodeId, [new HostRuntime("sessions", SessionRuntimeProtocol.Kind, "Session runtime",
            HostRuntimeManagement.Attach, true, BackendStatus.Running, null, "cpu",
            [SessionRuntimeProtocol.Kind, SessionRuntimeProtocol.ManagedStartCapability], [40501], null)]);

        var typedBody = new { placement = new { nodeId }, provider = "codex-default" };
        var typed = await Call("POST", "/ai-session/sessions", typedBody, key: "typed-start");
        Assert.Equal(201, typed.Status);
        Assert.Equal(nodeId, typed.Body.GetProperty("nodeId").GetString());
        Assert.Equal(nodeId, typed.Body.GetProperty("placement").GetProperty("nodeId").GetString());
        Assert.Equal(2, starts);
        var typedRetry = await Call("POST", "/ai-session/sessions", typedBody, key: "typed-start");
        Assert.Equal(201, typedRetry.Status);
        Assert.Equal(typed.Body.GetProperty("id").GetString(), typedRetry.Body.GetProperty("id").GetString());
        Assert.Equal(2, starts);

        if (!fixture.Config.Capabilities.TryGetValue("ai-session", out var capability))
            fixture.Config.Capabilities["ai-session"] = capability = new CapabilityConfig();
        capability.DefaultNodeId = nodeId;
        var defaultStart = await Call("POST", "/ai-session/sessions", new { provider = "codex-default" }, key: "default-start");
        Assert.Equal(201, defaultStart.Status);
        Assert.Equal(nodeId, defaultStart.Body.GetProperty("nodeId").GetString());
        Assert.Equal(PlacementResolution.Default, jobs.GetJob(defaultStart.Body.GetProperty("jobId").GetGuid())!.PlacementWhy);
        Assert.Equal(PlacementResolution.Explicit, jobs.GetJob(typed.Body.GetProperty("jobId").GetGuid())!.PlacementWhy);
        Assert.Equal(3, starts);

        object Start(bool validateOnly) => new
        {
            placement = new { nodeId, sessionRuntime = new
            {
                id = "sessions", workspace = "workspace", revision = "revision", providerInstanceId = "probe",
            } },
            provider = "codex", validateOnly,
        };

        Task<(HttpStatusCode Status, byte[] Body)> Reply<T>(HttpStatusCode status, T body)
            => Task.FromResult((status, JsonSerializer.SerializeToUtf8Bytes(body, json)));

        async Task<(int Status, JsonElement Body)> Call(string method, string path, object? body, string? id = null,
            string? itemId = null, string? key = null, bool signed = true, string owner = "owner", string[]? sessionIds = null,
            string caller = "agent", int? tail = null)
        {
            var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
                .Single(value => value.RoutePattern.RawText == path
                    && value.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
            var context = new DefaultHttpContext { RequestServices = app.Services };
            ExecutionIdentity? identity = null;
            if (signed)
            {
                SessionRollbackTests.Identify(context, caller, owner);
                identity = (ExecutionIdentity)context.Items[ExecutionIdentityClaims.HttpContextItemKey]!;
                ((ClaimsIdentity)context.User.Identity!).AddClaim(new Claim("execution_identity", JsonSerializer.Serialize(identity, json)));
            }

            context.SetEndpoint(endpoint);
            context.Request.Method = method;
            context.Request.Path = path.Replace("{id}", id ?? "").Replace("{itemId}", itemId ?? "");
            if (sessionIds is not null) context.Request.QueryString = QueryString.Create(
                sessionIds.Select(value => new KeyValuePair<string, string?>("sessionId", value)));
            if (tail is not null) context.Request.QueryString = QueryString.Create("tail", tail.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (id is not null) context.Request.RouteValues["id"] = id;
            if (itemId is not null) context.Request.RouteValues["itemId"] = itemId;
            if (key is not null) context.Request.Headers["X-Idempotency-Key"] = key;
            using var request = body is null ? null : new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body, json));
            if (request is not null)
            {
                context.Request.ContentType = "application/json";
                context.Request.ContentLength = request.Length;
                context.Request.Body = request;
            }
            using var response = new MemoryStream();
            context.Response.Body = response;
            using var scope = identity is null ? null : ExecutionContextScope.Push(identity);
            await endpoint.RequestDelegate!(context);
            response.Position = 0;
            using var result = await JsonDocument.ParseAsync(response);
            return (context.Response.StatusCode, result.RootElement.Clone());
        }
    }
}
