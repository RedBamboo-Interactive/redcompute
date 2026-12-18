using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Nodes;
using RedCompute.Core.Providers;
using RedCompute.Node;
using RedCompute.Node.Control;
using RedCompute.NodeLink;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// Transfer ownership, slice 1b: RedCompute's <c>/nodes/internal/local-node/*</c> (the kernel asks its own machine's
/// leaf-node for the source PC's adoption key, custody and discard, and the promoted target's retirement) and
/// <c>/nodes/internal/node-runtimes/{nodeId}</c> (what an adopted old zero serves). Only the kernel from loopback; strict
/// bodies; the agent's refusals as typed answers; and one round trip to a real leaf-node agent over its control channel.
/// </summary>
public sealed class LocalNodeRouteTests : IAsyncLifetime
{
    private readonly JwtService _jwt = new(JwtOptions());
    private readonly FakeNode _fake = new();
    private readonly ConcurrentQueue<string> _log = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => Task.CompletedTask;

    private LocalNodeRoutes Routes(ILocalLeafNode? node = null) => new(node ?? _fake, line => _log.Enqueue(line));

    [Fact]
    public async Task Only_the_kernel_from_loopback_reaches_this_machines_leaf_node()
    {
        var routes = Routes();
        Assert.Equal((403, "service_only"), Head(await SendAsync(routes, "GET", "/adoption", user: LocalDefault())));
        Assert.Equal(403, (await SendAsync(routes, "POST", "/adoption-key", """{"receiverOrigin":"https://x.test"}""",
            peer: IPAddress.Parse("10.0.0.7"))).Status);
        Assert.Empty(_fake.Requests);
    }

    [Theory]
    [InlineData("/adoption-key", """{"receiverOrigin":"https://x.test","extra":1}""")]
    [InlineData("/adoption-key", """{"allowFileKey":true}""")]
    [InlineData("/adoption-key", """{"receiverOrigin":"https://x.test","allowFileKey":"yes"}""")]
    [InlineData("/prepare-adoption", """{"challengePath":"C:/c.json","receiverFingerprint":"f","folder":"C:/a","inventoryPath":"C:/i","quotaBytes":-1}""")]
    [InlineData("/retire", """{"nodeId":"node_x","leafInstallId":"3f9c2a7be1d04c5f8a6b0e2d4c1f7a93"}""")]
    [InlineData("/retire", """{"nodeId":"node_01JD0000000000000000000001","leafInstallId":"ABC"}""")]
    [InlineData("/discard-adoption", """[1]""")]
    public async Task A_body_outside_the_grammar_never_reaches_the_node(string path, string body)
    {
        var answer = await SendAsync(Routes(), "POST", path, body);
        Assert.Equal((400, "invalid_request"), Head(answer));
        Assert.Empty(_fake.Requests);
    }

    [Fact]
    public async Task Each_route_asks_the_agent_its_verb_and_answers_only_what_the_contract_names()
    {
        _fake.Answer = request => request["verb"]!.GetValue<string>() switch
        {
            "local-adoption-key" => new JsonObject
            {
                ["ok"] = true, ["publicKey"] = "AAAA", ["fingerprint"] = "ab", ["keyStore"] = "cng", ["receiverOrigin"] = "https://x.test",
                ["created"] = true, ["secretThing"] = "never",
            },
            "local-adoption-custody-status" => new JsonObject
            {
                ["ok"] = true,
                ["operation"] = new JsonObject
                {
                    ["operationId"] = "op", ["receiverOrigin"] = "https://x.test", ["state"] = "succeeded",
                    ["document"] = """{"fingerprint":"ab","manifest":{"algorithm":"ES256"}}""",
                },
            },
            "local-retire" => new JsonObject { ["ok"] = true, ["nodeId"] = RemoteId(1), ["retired"] = true, ["already"] = false },
            _ => new JsonObject { ["ok"] = true, ["operation"] = null, ["discarded"] = true },
        };
        var routes = Routes();
        var key = await SendAsync(routes, "POST", "/adoption-key", """{"receiverOrigin":"https://x.test","allowFileKey":true}""");
        Assert.Equal(200, key.Status);
        Assert.Equal("AAAA", key.Json["publicKey"]!.GetValue<string>());
        Assert.Null(key.Json["secretThing"]);
        var sent = _fake.Requests.Single();
        Assert.Equal("local-adoption-key", sent["verb"]!.GetValue<string>());
        Assert.Equal("https://x.test", sent["server"]!.GetValue<string>());
        Assert.True(sent["allowFileKey"]!.GetValue<bool>());

        var start = await SendAsync(routes, "POST", "/prepare-adoption",
            """{"challengePath":"C:/c.json","receiverFingerprint":"f","folder":"C:/a","inventoryPath":"C:/i","quotaBytes":5}""");
        Assert.Equal(202, start.Status);
        var started = _fake.Requests.Last();
        Assert.Equal(("local-adoption-custody-start", "C:/c.json", "C:/i", 5L), (started["verb"]!.GetValue<string>(),
            started["challenge"]!.GetValue<string>(), started["inventory"]!.GetValue<string>(), started["quotaBytes"]!.GetValue<long>()));

        // The custody document is handed over as the JSON object it is.
        var status = await SendAsync(routes, "GET", "/prepare-adoption");
        Assert.Equal("ES256", status.Json["operation"]!["document"]!["manifest"]!["algorithm"]!.GetValue<string>());

        var retire = await SendAsync(routes, "POST", "/retire", $$"""{"nodeId":"{{RemoteId(1)}}","leafInstallId":"3f9c2a7be1d04c5f8a6b0e2d4c1f7a93"}""");
        Assert.True(retire.Json["retired"]!.GetValue<bool>());
        Assert.True((await SendAsync(routes, "POST", "/discard-adoption", """{"receiverOrigin":"https://x.test"}""")).Json["discarded"]!.GetValue<bool>());
        Assert.All(_log, line => Assert.DoesNotContain("AAAA", line));
    }

    [Theory]
    [InlineData("already_paired", 409)]
    [InlineData("no_secret_service", 409)]
    [InlineData("install_id_mismatch", 409)]
    [InlineData("invalid_request", 400)]
    [InlineData("something_else", 502)]
    public async Task The_agents_refusals_are_typed(string code, int status)
    {
        _fake.Answer = _ => new JsonObject { ["ok"] = false, ["error"] = code, ["message"] = "said by the node" };
        var answer = await SendAsync(Routes(), "GET", "/adoption");
        Assert.Equal((status, code), Head(answer));
        Assert.Equal("said by the node", answer.Json["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task No_agent_is_503_and_an_older_agent_is_named()
    {
        _fake.Answer = _ => null;
        var none = await SendAsync(Routes(), "GET", "/adoption");
        Assert.Equal((503, "local_node_unavailable"), Head(none));
        Assert.Equal("5", none.Headers.RetryAfter.ToString());
        _fake.Answer = _ => new JsonObject { ["ok"] = false, ["error"] = "unknown_verb", ["message"] = "Unknown control request" };
        Assert.Equal((501, "local_node_outdated"), Head(await SendAsync(Routes(), "GET", "/adoption")));
    }

    [Fact]
    public async Task A_real_leaf_node_answers_over_its_control_channel()
    {
        var root = Path.Combine(Path.GetTempPath(), "leaf-node-local-" + Guid.NewGuid().ToString("N")[..10]);
        var paths = NodePaths.Resolve(name => name == NodePaths.HomeVariable ? root : null,
            _ => throw new InvalidOperationException("isolated"), OperatingSystem.IsWindows());
        var env = new NodeEnvironment
        {
            Paths = paths, Host = new LocalExecutionHost("node_local_route"), KeyStores = new FileKeys(paths),
            Log = new NodeLog(paths.LogFile), SweepContainmentAtStart = false,
        };
        await using var agent = new NodeAgent(env);
        await using (var control = new ControlServer(paths, (request, ct) => NodeCommands.HandleControlAsync(agent, request, () => Task.CompletedTask, ct), env.Log))
        {
            control.Start();
            var routes = Routes(new LocalLeafNode(ControlChannel.Endpoint(paths)));
            var described = await SendAsync(routes, "GET", "/adoption");
            Assert.Equal(200, described.Status);
            Assert.True(described.Json["supported"]!.GetValue<bool>());
            var key = await SendAsync(routes, "POST", "/adoption-key", """{"receiverOrigin":"https://new.leaf.test","allowFileKey":true}""");
            Assert.Equal(200, key.Status);
            Assert.Equal("file", key.Json["keyStore"]!.GetValue<string>());
            Assert.Equal("https://new.leaf.test",
                (await SendAsync(routes, "GET", "/adoption")).Json["pending"]!["receiverOrigin"]!.GetValue<string>());
            var discard = await SendAsync(routes, "POST", "/discard-adoption", """{"receiverOrigin":"https://new.leaf.test"}""");
            Assert.True(discard.Json["discarded"]!.GetValue<bool>());
            Assert.Null((await SendAsync(routes, "GET", "/adoption")).Json["pending"]);
            // Not this node's pairing: the retirement is refused, typed.
            Assert.Equal((409, "not_paired"), Head(await SendAsync(routes, "POST", "/retire",
                $$"""{"nodeId":"{{RemoteId(2)}}","leafInstallId":"3f9c2a7be1d04c5f8a6b0e2d4c1f7a93"}""")));
        }
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
    }

    // ================================================================= node-runtimes

    [Fact]
    public async Task The_kernel_reads_what_an_adopted_node_serves_and_what_its_owner_must_add()
    {
        var registry = Registry();
        var node = RemoteId(5);
        registry.ApplyKernelNodes([Kernel(node, "Old zero")]);
        registry.AttachRemoteHosts(_ => registry.LocalHost);
        registry.LinkUp(node, new NodeLinkState("s1", Now, Now, null, null, 1, [LinkFeatures.RuntimeV1, LinkFeatures.ForwardHttpV1], "0.2.0", true, "cng"));
        registry.ApplyRuntimes(node, [
            new HostRuntime("comfy", "comfyui", "ComfyUI", HostRuntimeManagement.Spawn, true, BackendStatus.Running, null, "cuda:0", ["image-gen"], [8188], Now),
            new HostRuntime("tts", "tts-local", "TTS", HostRuntimeManagement.Attach, true, BackendStatus.Stopped, null, "cpu", ["tts"], [8001], null),
        ]);
        var routes = new NodeRuntimeReportRoutes(registry);
        Assert.Equal(403, (await ReportAsync(routes, node, LocalDefault())).Status);
        Assert.Equal(404, (await ReportAsync(routes, LocalId)).Status);
        var report = await ReportAsync(routes, node);
        Assert.Equal(200, report.Status);
        Assert.True(report.Json["eligible"]!.GetValue<bool>());
        var runtimes = report.Json["runtimes"]!.AsArray();
        Assert.Equal(["comfyui", "tts-local"], runtimes.Select(r => r!["kind"]!.GetValue<string>()));
        Assert.True(runtimes[0]!["serving"]!.GetValue<bool>());
        Assert.False(runtimes[1]!["serving"]!.GetValue<bool>());
        Assert.Equal("attach", runtimes[1]!["managed"]!.GetValue<string>());
        Assert.Equal(["ai-session.v1", "stt-local", "kev-local-quality"],
            report.Json["missing"]!.AsArray().Select(m => m!["kind"]!.GetValue<string>()));
        Assert.All(report.Json["missing"]!.AsArray(), m => Assert.StartsWith("leaf-node runtime ", m!["setupCommand"]!.GetValue<string>()));

        // Offline: nothing serves.
        registry.LinkDown(node, "s1", "gone");
        Assert.All((await ReportAsync(routes, node)).Json["runtimes"]!.AsArray(), r => Assert.False(r!["serving"]!.GetValue<bool>()));
    }

    // ================================================================= rig

    [Fact]
    public async Task The_custody_first_hands_this_machines_runtimes_to_its_leaf_node()
    {
        var plan = new JsonArray(new JsonObject { ["id"] = "stt-local", ["kind"] = "stt-local", ["managed"] = 1, ["port"] = 8766 });
        var routes = new LocalNodeRoutes(_fake, line => _log.Enqueue(line), () => (JsonArray)plan.DeepClone());
        const string body = """{"challengePath":"C:/c.json","receiverFingerprint":"f","folder":"C:/a","inventoryPath":"C:/i"}""";
        Assert.Equal(202, (await SendAsync(routes, "POST", "/prepare-adoption", body)).Status);
        var sent = _fake.Requests.ToArray();
        Assert.Equal(["local-adoption-runtimes", "local-adoption-custody-start"], sent.Select(r => r["verb"]!.GetValue<string>()));
        Assert.Equal(plan.ToJsonString(), sent[0]["runtimes"]!.ToJsonString());
        Assert.Null(sent[0]["server"]); // the pending adoption's own receiving Leaf
        Assert.Null(sent[0]["sessions"]);

        // With session providers, the worker that takes their sessions over goes with the runtimes.
        while (_fake.Requests.TryDequeue(out _)) { }
        var sessions = new JsonObject { ["dataRoot"] = "C:/data", ["providers"] = new JsonArray("codex") };
        var withSessions = new LocalNodeRoutes(_fake, line => _log.Enqueue(line), () => (JsonArray)plan.DeepClone(),
            carriedSessions: () => (JsonObject)sessions.DeepClone());
        Assert.Equal(202, (await SendAsync(withSessions, "POST", "/prepare-adoption", body)).Status);
        Assert.Equal(sessions.ToJsonString(), _fake.Requests.First()["sessions"]!.ToJsonString());
        while (_fake.Requests.TryDequeue(out _)) { }

        // An older agent (or a refusal) leaves the custody as it was: it still starts.
        while (_fake.Requests.TryDequeue(out _)) { }
        _fake.Answer = request => request["verb"]!.GetValue<string>() == "local-adoption-runtimes"
            ? new JsonObject { ["ok"] = false, ["error"] = "unknown_verb" }
            : new JsonObject { ["ok"] = true, ["operation"] = new JsonObject { ["operationId"] = "op", ["state"] = "running" } };
        Assert.Equal(202, (await SendAsync(routes, "POST", "/prepare-adoption", body)).Status);
        Assert.Equal(2, _fake.Requests.Count);
        Assert.Contains("[LocalNode] local-adoption-runtimes: unknown_verb", _log);
    }

    [Fact]
    public async Task The_adoption_key_hands_this_machines_runtimes_to_its_leaf_node_before_the_fence()
    {
        // The kernel runs prepare-adoption inside the offline window, maybe straight to the agent: the plan goes with the key.
        var plan = new JsonArray(new JsonObject { ["id"] = "tts-local", ["kind"] = "tts-local", ["managed"] = 0, ["port"] = 8765 });
        var sessions = new JsonObject { ["dataRoot"] = "C:/data", ["providers"] = new JsonArray("claude-code", "codex") };
        _fake.Answer = request => request["verb"]!.GetValue<string>() switch
        {
            "local-adoption-key" => new JsonObject
            {
                ["ok"] = true, ["publicKey"] = "AAAA", ["fingerprint"] = "ab", ["keyStore"] = "cng", ["receiverOrigin"] = "https://x.test",
                ["created"] = true,
            },
            "local-adoption-runtimes" => new JsonObject
            {
                ["ok"] = true,
                ["runtimes"] = new JsonArray(new JsonObject { ["id"] = "tts-local", ["kind"] = "tts-local", ["port"] = 8765 }),
                ["sessions"] = new JsonObject { ["providers"] = new JsonArray("claude-code", "codex") },
            },
            _ => new JsonObject { ["ok"] = true },
        };
        var routes = new LocalNodeRoutes(_fake, line => _log.Enqueue(line), () => (JsonArray)plan.DeepClone(),
            carriedSessions: () => (JsonObject)sessions.DeepClone());
        var key = await SendAsync(routes, "POST", "/adoption-key", """{"receiverOrigin":"https://x.test"}""");
        Assert.Equal(200, key.Status);
        Assert.Equal("AAAA", key.Json["publicKey"]!.GetValue<string>());
        var sent = _fake.Requests.ToArray();
        Assert.Equal(["local-adoption-key", "local-adoption-runtimes"], sent.Select(r => r["verb"]!.GetValue<string>()));
        Assert.Equal(plan.ToJsonString(), sent[1]["runtimes"]!.ToJsonString());
        Assert.Equal(sessions.ToJsonString(), sent[1]["sessions"]!.ToJsonString());
        Assert.Equal("""{"runtimes":["tts-local"],"sessions":["claude-code","codex"]}""", key.Json["carried"]!.ToJsonString());

        // A refused key carries nothing; an agent that refuses the plan still gives its key, with carried null.
        while (_fake.Requests.TryDequeue(out _)) { }
        _fake.Answer = _ => new JsonObject { ["ok"] = false, ["error"] = "already_paired", ["message"] = "paired" };
        Assert.Equal(409, (await SendAsync(routes, "POST", "/adoption-key", """{"receiverOrigin":"https://x.test"}""")).Status);
        Assert.Single(_fake.Requests);
        while (_fake.Requests.TryDequeue(out _)) { }
        _fake.Answer = request => request["verb"]!.GetValue<string>() == "local-adoption-key"
            ? new JsonObject { ["ok"] = true, ["publicKey"] = "AAAA", ["created"] = false }
            : new JsonObject { ["ok"] = false, ["error"] = "unknown_verb" };
        var older = await SendAsync(routes, "POST", "/adoption-key", """{"receiverOrigin":"https://x.test"}""");
        Assert.Equal(200, older.Status);
        Assert.True(older.Json.ContainsKey("carried"));
        Assert.Null(older.Json["carried"]);
    }

    private sealed record Answer(int Status, IHeaderDictionary Headers, JsonObject Json);

    private static (int, string?) Head(Answer answer) => (answer.Status, answer.Json["error"]?.GetValue<string>());

    private async Task<Answer> SendAsync(LocalNodeRoutes routes, string method, string path, string? body = null,
        ClaimsPrincipal? user = null, IPAddress? peer = null)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        LocalNodeRoutes.Map(app, routes);
        var route = LocalNodeRoutes.Prefix + path;
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext { RequestServices = app.Services, User = user ?? RedLeafService(_jwt) };
        context.Request.Method = method;
        context.Connection.RemoteIpAddress = peer ?? IPAddress.Loopback;
        var bytes = Encoding.UTF8.GetBytes(body ?? "");
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = "application/json";
        var response = new MemoryStream();
        context.Response.Body = response;
        await endpoint.RequestDelegate!(context).WaitAsync(TimeSpan.FromSeconds(60));
        await app.DisposeAsync();
        var text = Encoding.UTF8.GetString(response.ToArray());
        return new Answer(context.Response.StatusCode, context.Response.Headers, text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject());
    }

    private async Task<Answer> ReportAsync(NodeRuntimeReportRoutes routes, string nodeId, ClaimsPrincipal? user = null)
    {
        var context = new DefaultHttpContext { User = user ?? RedLeafService(_jwt) };
        context.Request.Method = "GET";
        context.Request.RouteValues["nodeId"] = nodeId;
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        var response = new MemoryStream();
        context.Response.Body = response;
        await routes.HandleAsync(context);
        return new Answer(context.Response.StatusCode, context.Response.Headers, JsonNode.Parse(response.ToArray())!.AsObject());
    }

    private sealed class FakeNode : ILocalLeafNode
    {
        public ConcurrentQueue<JsonObject> Requests { get; } = new();
        public Func<JsonObject, JsonObject?> Answer { get; set; } = _ => new JsonObject { ["ok"] = true };

        public Task<JsonObject?> SendAsync(JsonObject request, TimeSpan timeout, CancellationToken ct)
        {
            Requests.Enqueue(JsonNode.Parse(request.ToJsonString())!.AsObject());
            return Task.FromResult(Answer(request));
        }
    }

    private sealed class FileKeys(NodePaths paths) : RedCompute.Node.Credentials.INodeKeyStores
    {
        public RedCompute.Node.Credentials.INodeKeyStore ForNewKey(bool allowFileKey) => new RedCompute.Node.Credentials.FileKeyStore(paths);
        public RedCompute.Node.Credentials.INodeKeyStore ForKeyRef(string keyRef) => new RedCompute.Node.Credentials.FileKeyStore(paths);
    }
}
