using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Nodes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Noise;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// The <c>build.v1</c> routes (W21) over a real hub and an encrypted pinned link to an in-memory node: only the node's
/// owner (their own session, or their own Agent) reaches the runtime; an admin who is not the owner, another person's
/// Agent, the kernel and anonymous callers are answered as for an unknown node; every route sends exactly one grant, signed
/// by the link's controller key for its operation; a body outside the contract never reaches the node.
/// </summary>
public sealed class NodeBuildEndpointsTests : IAsyncLifetime
{
    private const string Admin = "user-admin";
    private const string Stranger = "user-stranger";
    private static readonly string Commit = new('a', 40);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rc-build-routes-" + Guid.NewGuid().ToString("N"));
    private readonly string _node = RemoteId(1);
    private readonly string _offline = RemoteId(2);
    private readonly ECDsa _identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly NoiseKeyPair _nodeLinkKey = NoiseKeyPair.Generate();
    private readonly JwtService _jwt = new(JwtOptions());
    private readonly RuntimeNodeHandler _handler = new();
    private NodeRegistry _registry = null!;
    private NodeLinkKeyStore _keys = null!;
    private NodeHub _hub = null!;
    private WebApplication _app = null!;
    private PipedNode _piped = null!;

    public async Task InitializeAsync()
    {
        _registry = Registry(Path.Combine(_root, "nodes"), trustDirectory: Path.Combine(_root, "node-trust"));
        _registry.ApplyKernelNodes([Kernel(_node) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = false }, Kernel(_offline, "Asleep")]);
        _keys = new NodeLinkKeyStore(Path.Combine(_root, "node-link-key"), _ => { });
        _hub = new NodeHub(_registry, _ => { }, new NodeHubOptions { LinkKeys = _keys });
        var runtime = RuntimeNodeHandler.ComfyUi(managed: "attach", status: "running");
        runtime["kind"] = BuildRuntimeProtocol.Kind;
        runtime["capabilities"] = new System.Text.Json.Nodes.JsonArray(BuildRuntimeProtocol.Kind);
        _handler.Runtimes.Clear();
        _handler.Runtimes.Add(runtime);
        _piped = new PipedNode(_hub, _node, nodeHandler: _handler, features: RuntimeNodeHandler.Phase4Features,
            secure: async (transport, ct) => await NoiseLink.InitiateAsync(transport, new NoiseInitiatorOptions
            {
                NodeId = _node,
                LocalStatic = _nodeLinkKey,
                ServerStatic = _keys.Keys()[0].PublicKey,
                Binding = binding => NoiseBinding.Payload(binding,
                    bytes => _identity.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
            }, ct));
        _app = WebApplication.CreateSlimBuilder().Build();
        NodeBuildEndpoints.Map(new EndpointRegistry(_app), _hub);
        // The link is a real encrypted handshake: wait for it with the kit's generous deadline, not a fixed 5 s that a busy
        // parallel run misses (xunit then reports the theory case as a 1 ms failure, which reads like a wrong access answer).
        await WaitAsync(() => _hub.Server.FindSession(_node)?.ControllerKeyId is not null && _registry.Find(_node)?.Status == NodeStatus.Online
                              && _registry.RuntimesOf(_node).Count > 0, "the node to link");
    }

    public async Task DisposeAsync()
    {
        await _piped.DisposeAsync();
        await _hub.DisposeAsync();
        await _app.DisposeAsync();
        _keys.Dispose();
        _identity.Dispose();
        _nodeLinkKey.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // ================================================================= who may reach it

    public static IEnumerable<object[]> Callers()
    {
        // (name, allowed)
        yield return ["the owner, in person", true];
        yield return ["an Agent working for the owner", true];
        // Release Manager is a plugin: the kernel signs its /compute calls for the person it runs for. RedLeaf's actor kinds for
        // such calls are user (a person's request), app (the browser-initiated token) and automation (a re-signed background run).
        yield return ["a plugin call signed for the owner", true];
        yield return ["a plugin's browser-initiated call signed for the owner", true];
        yield return ["a plugin's background run re-signed for the owner", true];
        yield return ["a plugin call signed for an admin who is not the owner", false];
        yield return ["an admin who is not the owner, in person", false];
        yield return ["an Agent working for an admin who is not the owner", false];
        yield return ["another user", false];
        yield return ["another person's Agent", false];
        yield return ["a plugin call signed for another person", false];
        yield return ["kernel work for no person", false];
        yield return ["a local-user execution badge with roles admin", false];
        yield return ["the anonymous local identity", false];
        yield return ["no identity", false];
    }

    private ClaimsPrincipal? Caller(string name) => name switch
    {
        "the owner, in person" => User(Owner),
        "an Agent working for the owner" => Execution(Owner, "nova", "agent", "user"),
        "a plugin call signed for the owner" => Execution(Owner, "release-manager", "user", "user"),
        "a plugin's browser-initiated call signed for the owner" => Execution(Owner, "release-manager", "app", "user"),
        "a plugin's background run re-signed for the owner" => Execution(Owner, "release-manager", "automation", "user"),
        "a plugin call signed for an admin who is not the owner" => Execution(Admin, "release-manager", "user", "admin"),
        "an admin who is not the owner, in person" => User(Admin, "admin"),
        "an Agent working for an admin who is not the owner" => Execution(Admin, "nova", "agent", "admin"),
        "another user" => User(Stranger),
        "another person's Agent" => Execution(Stranger, "nova", "agent", "user"),
        "a plugin call signed for another person" => Execution(Stranger, "image-studio", "user", "user"),
        "kernel work for no person" => Execution("system", "redleaf", "service", "admin"),
        "a local-user execution badge with roles admin" => Execution("local-user", "nova", "agent", "admin"),
        "the anonymous local identity" => LocalDefault(),
        _ => null,
    };

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task Only_the_nodes_owner_reaches_every_route_and_anyone_else_is_told_the_node_does_not_exist(string name, bool allowed)
    {
        var caller = Caller(name);
        foreach (var route in Routes())
        {
            var before = _handler.Runtime.Opens.Count;
            var (status, text) = await CallAsync(route, caller);
            if (allowed)
            {
                Assert.True(status == 200, $"{name}: {route.Pattern} -> {status} {text}");
                Assert.Equal(before + 1, _handler.Runtime.Opens.Count);
            }
            else
            {
                Assert.Equal(404, status);
                Assert.Equal("node_not_found", JsonDocument.Parse(text).RootElement.GetProperty("error").GetString());
                Assert.Equal(before, _handler.Runtime.Opens.Count);
            }
        }
    }

    // ================================================================= what is sent

    [Fact]
    public async Task Every_route_sends_one_grant_for_its_operation_signed_by_the_links_controller_key_for_the_nodes_owner()
    {
        var key = _keys.Keys()[0];
        foreach (var route in Routes())
        {
            var (status, text) = await CallAsync(route, User(Owner));
            Assert.Equal(200, status);
            Assert.Equal(BuildRuntimeProtocol.PathFor(route.Operation), _handler.Runtime.Opens.Last().Path);
            // Artefacts stream as octet-stream; the in-memory node answers every build command with the grant it received.
            var grant = JsonSerializer.Deserialize<BuildRuntimeGrant>(text)!;
            Assert.True(grant.Verify(key.PublicKey, _node, MemoryRuntime.Id, route.Operation, DateTimeOffset.UtcNow), route.Pattern);
            Assert.Equal(new BuildRuntimeScope(_node, MemoryRuntime.Id, Owner), grant.Scope);
            Assert.Equal(route.Payload, Encoding.UTF8.GetString(grant.Payload));
            if (route.Operation == BuildRuntimeOperation.Start) Assert.Equal("start-request-1", grant.RequestId);
            else Assert.True(Guid.TryParseExact(grant.RequestId, "N", out _));
            // Never valid as another operation.
            foreach (var other in Enum.GetValues<BuildRuntimeOperation>().Where(operation => operation != route.Operation))
                Assert.False(grant.Verify(key.PublicKey, _node, MemoryRuntime.Id, other, DateTimeOffset.UtcNow));
        }
    }

    [Fact]
    public async Task A_name_a_body_or_a_query_outside_the_contract_never_reaches_the_node()
    {
        var run = new string('b', 32);
        var owner = User(Owner);
        var cases = new (string Pattern, Dictionary<string, string> Values, string? Body, string? Query)[]
        {
            ("/nodes/{id}/build/runs", Id(), null, null),
            ("/nodes/{id}/build/runs", Id(), "[]", null),
            ("/nodes/{id}/build/runs", Id(), Start(requestId: "short"), null),
            ("/nodes/{id}/build/runs", Id(), Start(requestId: "has space in it"), null),
            ("/nodes/{id}/build/runs", Id(), Start(recipe: "Build Component"), null),
            ("/nodes/{id}/build/runs", Id(), Start(recipe: "../x"), null),
            ("/nodes/{id}/build/runs", Id(), Start(commit: new string('A', 40)), null),
            ("/nodes/{id}/build/runs", Id(), Start(commit: "main"), null),
            ("/nodes/{id}/build/runs", Id(), Start(extra: ",\"workingDirectory\":\"C:\\\\\""), null),
            ("/nodes/{id}/build/runs", Id(), Start(parameters: "[1]"), null),
            ("/nodes/{id}/build/runs/{runId}", Id(runId: "not-a-run"), null, null),
            ("/nodes/{id}/build/runs/{runId}", Id(runId: new string('B', 32)), null, null),
            ("/nodes/{id}/build/runs/{runId}/events", Id(runId: run), null, "?after=-1"),
            ("/nodes/{id}/build/runs/{runId}/events", Id(runId: run), null, "?after=x"),
            ("/nodes/{id}/build/runs/{runId}/events", Id(runId: run), null, "?maxBytes=big"),
            ("/nodes/{id}/build/runs/{runId}/events/ack", Id(runId: run), "{}", null),
            ("/nodes/{id}/build/runs/{runId}/events/ack", Id(runId: run), "{\"through\":-3}", null),
            ("/nodes/{id}/build/runs/{runId}/events/ack", Id(runId: run), "{\"through\":1,\"x\":2}", null),
            ("/nodes/{id}/build/runs/{runId}/artifacts/{name}", Id(runId: run, name: "../run.json"), null, null),
            ("/nodes/{id}/build/runs/{runId}/artifacts/{name}", Id(runId: run, name: "a/b"), null, null),
        };
        foreach (var (pattern, values, body, query) in cases)
        {
            var method = pattern.EndsWith("/runs") || pattern.EndsWith("/ack") || pattern.EndsWith("/cancel") ? "POST" : "GET";
            var before = _handler.Runtime.Opens.Count;
            var (status, text) = await CallAsync(new Route(method, pattern, values, body, query, BuildRuntimeOperation.Start, ""), owner);
            Assert.True(status == 400, $"{pattern} {body} {query}: {status} {text}");
            Assert.Equal("invalid_request", JsonDocument.Parse(text).RootElement.GetProperty("error").GetString());
            Assert.Equal(before, _handler.Runtime.Opens.Count);
        }
    }

    // ================================================================= unknown node and runtime

    [Fact]
    public async Task An_unknown_node_an_unlinked_node_and_an_unknown_runtime_are_typed_refusals()
    {
        var owner = User(Owner);
        var start = Routes().First(route => route.Operation == BuildRuntimeOperation.Start);

        var (unknown, unknownText) = await CallAsync(start with { Values = Id(node: RemoteId(9)) }, owner);
        Assert.Equal(404, unknown);
        Assert.Equal("node_not_found", JsonDocument.Parse(unknownText).RootElement.GetProperty("error").GetString());
        var (local, _) = await CallAsync(start with { Values = Id(node: "local") }, owner);
        Assert.Equal(404, local);

        var (asleep, asleepText) = await CallAsync(start with { Values = Id(node: _offline) }, owner);
        Assert.Equal(409, asleep);
        Assert.Equal("node_unavailable", JsonDocument.Parse(asleepText).RootElement.GetProperty("error").GetString());

        var (noRuntime, noRuntimeText) = await CallAsync(start with { Query = "?runtime=nobody" }, owner);
        Assert.Equal(409, noRuntime);
        Assert.Equal("build_runtime_unavailable", JsonDocument.Parse(noRuntimeText).RootElement.GetProperty("error").GetString());
        Assert.Equal(MemoryRuntime.Id, JsonSerializer.Deserialize<BuildRuntimeGrant>((await CallAsync(start with { Query = "?runtime=" + MemoryRuntime.Id }, owner)).Text)!.Scope.RuntimeId);

        // The one runtime this node reports is not a build runtime: nothing to send to.
        _handler.Runtimes[0]["kind"] = "comfyui";
        await _piped.Client.Session!.NotifyAsync("runtime.changed", _handler.Runtimes[0]);
        await WaitAsync(() => !_registry.RuntimesOf(_node).Any(runtime => runtime.Kind == BuildRuntimeProtocol.Kind), "the build runtime to go");
        var (gone, goneText) = await CallAsync(start, owner);
        Assert.Equal(409, gone);
        Assert.Equal("build_runtime_unavailable", JsonDocument.Parse(goneText).RootElement.GetProperty("error").GetString());
    }

    // ================================================================= harness

    private sealed record Route(string Method, string Pattern, Dictionary<string, string> Values, string? Body, string? Query,
        BuildRuntimeOperation Operation, string Payload)
    {
        public Dictionary<string, string> Values { get; init; } = Values;
        public string? Query { get; init; } = Query;
    }

    private Dictionary<string, string> Id(string? node = null, string? runId = null, string? name = null)
    {
        var values = new Dictionary<string, string> { ["id"] = node ?? _node };
        if (runId is not null) values["runId"] = runId;
        if (name is not null) values["name"] = name;
        return values;
    }

    private static string Start(string requestId = "start-request-1", string recipe = "build-component", string? commit = null,
        string? parameters = null, string extra = "")
        => "{\"requestId\":\"" + requestId + "\",\"recipe\":\"" + recipe + "\",\"expectedCommit\":\"" + (commit ?? Commit)
           + "\",\"parameters\":" + (parameters ?? "{\"channel\":\"nightly\"}") + extra + "}";

    /// <summary>One valid call of every route, with the payload the node must receive (as <see cref="JsonElement.ToString"/> prints it).</summary>
    private IReadOnlyList<Route> Routes()
    {
        var run = new string('c', 32);
        return
        [
            new("POST", "/nodes/{id}/build/runs", Id(), Start(), null, BuildRuntimeOperation.Start,
                "{\"recipe\":\"build-component\",\"expectedCommit\":\"" + Commit + "\",\"parameters\":{\"channel\":\"nightly\"}}"),
            new("GET", "/nodes/{id}/build/runs/{runId}", Id(runId: run), null, null, BuildRuntimeOperation.Inspect, $$"""{"runId":"{{run}}"}"""),
            new("GET", "/nodes/{id}/build/runs/{runId}/events", Id(runId: run), null, "?after=7&maxBytes=4096", BuildRuntimeOperation.ReadEvents,
                $$"""{"runId":"{{run}}","after":7,"maxBytes":4096}"""),
            new("POST", "/nodes/{id}/build/runs/{runId}/events/ack", Id(runId: run), "{\"through\":7}", null, BuildRuntimeOperation.AcknowledgeEvents,
                $$"""{"runId":"{{run}}","through":7}"""),
            new("POST", "/nodes/{id}/build/runs/{runId}/cancel", Id(runId: run), null, null, BuildRuntimeOperation.Cancel, $$"""{"runId":"{{run}}"}"""),
            new("GET", "/nodes/{id}/build/runs/{runId}/artifacts/{name}", Id(runId: run, name: "x-1.2.zip"), null, null,
                BuildRuntimeOperation.FetchArtifact, $$"""{"runId":"{{run}}","name":"x-1.2.zip"}"""),
        ];
    }

    private async Task<(int Status, string Text)> CallAsync(Route route, ClaimsPrincipal? user)
    {
        var endpoint = ((IEndpointRouteBuilder)_app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == route.Pattern
                         && (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(route.Method) ?? false));
        var context = new DefaultHttpContext { RequestServices = _app.Services };
        context.Request.Method = route.Method;
        if (route.Query is not null) context.Request.QueryString = new QueryString(route.Query);
        foreach (var (name, value) in route.Values) context.Request.RouteValues[name] = value;
        if (user is not null) context.User = user;
        if (route.Body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(route.Body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }
        context.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    private ClaimsPrincipal User(string subject, string role = "user")
        => _jwt.ValidateToken(_jwt.GenerateAccessToken(subject, subject + "@example.test", subject, [role]))!;

    private ClaimsPrincipal Execution(string person, string app, string actorKind, string role)
        => _jwt.ValidateToken(IngressToken(_jwt, actorKind == "agent" ? "agent-" + person : person, owner: person, app: app, actorKind: actorKind, roles: [role]))!;
}
