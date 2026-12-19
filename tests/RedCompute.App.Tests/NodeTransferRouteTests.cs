using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedCompute.App.Services.Nodes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Transfer;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// RedCompute's <c>/nodes/internal/transfer/*</c> (transfer ownership, slice 1a) on the real NodeHub with a node linked
/// through Noise: only the kernel from loopback, nothing reaches a node that was not armed, arming offers
/// <c>leaf.transfer.v1</c> to that node alone and renegotiates its link, a node whose owner did not allow it negotiates
/// nothing, the receiver proxy forwards bodies exactly and only stage, status and cancel, and the node's refusals map to
/// typed answers. The node side is a fake TransferHost: <see cref="LeafTransferHostTests"/> (Node.Tests) covers the real one.
/// </summary>
public sealed class NodeTransferRouteTests : NodeAssetRouteRig
{
    private const string TransferId = "tr_01JTEST";
    private readonly NodeTransferArming _arming = new();
    private readonly NodeTransferProgressBoard _board = new();
    private readonly FakeTransferNode _fake = new();

    private NodeTransferRoutes Routes() => new(_registry, _hub, _arming, _board, line => _rcLog.Enqueue(line)) { Relink = TimeSpan.FromSeconds(5) };

    private async Task StartAsync(bool nodeAllows = true)
    {
        await _hub.DisposeAsync();
        _hub = new NodeHub(_registry, _ => { }, new NodeHubOptions
        {
            LinkKeys = _keys, AssetStore = () => false, LeafTransferArmed = _arming.IsArmed, TransferProgress = _board.Record,
        });
        _arming.Changed += nodeId => _ = _hub.RenegotiateNodeAsync(nodeId);
        _fake.Hub = _hub;
        await LinkAsync(handler: _fake, features: nodeAllows
            ? [.. Node.AgentIdentity.Features, LinkFeatures.LeafTransferV1]
            : Node.AgentIdentity.Features);
    }

    public override async Task DisposeAsync()
    {
        _arming.Dispose();
        await base.DisposeAsync();
    }

    // ================================================================= who may call, and arming

    [Fact]
    public async Task Only_the_kernel_from_loopback_drives_a_transfer()
    {
        await StartAsync();
        var routes = Routes();
        Assert.Equal("service_only", (await CallAsync(routes, "/describe", user: LocalDefault())).Error);
        Assert.Equal("service_only", (await ArmAsync(routes, true, user: LocalDefault())).Error);
        Assert.Equal(403, (await CallAsync(routes, "/describe", peer: IPAddress.Parse("10.0.0.9"))).Status);
        Assert.False(_arming.IsArmed(_node));
        Assert.Empty(_fake.Calls);
    }

    [Fact]
    public async Task Nothing_reaches_a_node_that_was_not_armed()
    {
        await StartAsync();
        var routes = Routes();
        Assert.False(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.LeafTransferV1));
        foreach (var (path, body) in new[] { ("/describe", "{}"), ("/prepare-receiver", PrepareBody()), ("/receiver/setup-code", "{}"),
                     ("/receiver/restore", """{"operation":"status"}""") })
        {
            var answer = await CallAsync(routes, path, body);
            Assert.Equal(409, answer.Status);
            Assert.Equal("transfer_not_armed", answer.Error);
        }
        Assert.Equal("transfer_not_armed", (await CallAsync(routes, "/status", method: "GET")).Error);
        Assert.Empty(_fake.Calls);
        Assert.Empty(_fake.Forwarded);
    }

    [Fact]
    public async Task Arming_offers_the_feature_to_that_node_and_disarming_takes_it_away()
    {
        await StartAsync();
        var routes = Routes();
        var armed = await ArmAsync(routes, true);
        Assert.Equal(200, armed.Status);
        Assert.True(armed.Json!["link"]!["negotiated"]!.GetValue<bool>());
        Assert.True(armed.Json["link"]!["encrypted"]!.GetValue<bool>());
        Assert.True(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.LeafTransferV1));

        var described = await CallAsync(routes, "/describe");
        Assert.Equal(200, described.Status);
        Assert.Equal("linux", described.Json!["os"]!.GetValue<string>());
        Assert.Equal(TransferId, (await SendAsync(routes, NodeTransferRoutes.ArmRoute, "GET")).Json!["leases"]![0]!["transferId"]!.GetValue<string>());

        // Another transfer cannot take the node over while the lease holds.
        var other = await SendAsync(routes, NodeTransferRoutes.ArmRoute, "PUT", Arm(true, "tr_OTHER"));
        Assert.Equal("transfer_already_armed", other.Error);

        var disarmed = await ArmAsync(routes, false);
        Assert.Equal(200, disarmed.Status);
        Assert.False(disarmed.Json!["link"]!["negotiated"]!.GetValue<bool>());
        Assert.Equal("transfer_not_armed", (await CallAsync(routes, "/describe")).Error);
        Assert.False(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.LeafTransferV1));
    }

    [Fact]
    public async Task A_node_whose_owner_did_not_allow_it_negotiates_nothing_even_when_armed()
    {
        await StartAsync(nodeAllows: false);
        var routes = Routes();
        var before = _hub.Server.FindSession(_node);
        var armed = await ArmAsync(routes, true);
        Assert.Equal(200, armed.Status);
        Assert.False(armed.Json!["link"]!["negotiated"]!.GetValue<bool>());
        // Arming renegotiates the link (close 4012, the node redials): the arm answer cannot wait for a feature this node
        // never lists, so wait for the observable end of the relink, a new attached, encrypted session, before calling.
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true, ControllerKeyId: not null } now
                              && !ReferenceEquals(now, before), "the renegotiated link", 20_000);
        var answer = await CallAsync(routes, "/describe");
        Assert.Equal(409, answer.Status);
        Assert.Equal("feature_not_negotiated", answer.Error);
        Assert.Contains("--allow-leaf-transfer", answer.Json!["message"]!.GetValue<string>());
        Assert.Empty(_fake.Calls);
    }

    [Theory]
    [InlineData("""{"nodeId":"node_x","transferId":"t","armed":true}""")]
    [InlineData("""{"nodeId":"NODE","transferId":"t","armed":"yes"}""")]
    [InlineData("""{"transferId":"t","armed":true}""")]
    [InlineData("""{"nodeId":"node_01JCK4Z8X9T5V6W7Y8Z9A0B1C2","transferId":"t/../x","armed":true}""")]
    [InlineData("""{"nodeId":"node_01JCK4Z8X9T5V6W7Y8Z9A0B1C2","transferId":"t","armed":true,"leaseSeconds":5}""")]
    [InlineData("""{"nodeId":"node_01JCK4Z8X9T5V6W7Y8Z9A0B1C2","transferId":"t","armed":true,"path":"/x"}""")]
    public void An_arm_body_is_exactly_the_contract(string body)
        => Assert.Null(NodeTransferRoutes.ParseArm(Encoding.UTF8.GetBytes(body), out _));

    // ================================================================= node methods

    [Fact]
    public async Task Prepare_is_checked_here_then_answered_by_the_node_and_its_refusals_are_typed()
    {
        await StartAsync();
        var routes = Routes();
        await ArmAsync(routes, true);
        var notOfficial = await CallAsync(routes, "/prepare-receiver", PrepareBody(url: "https://example.com/install.sh"));
        Assert.Equal(400, notOfficial.Status);
        Assert.Equal(LeafTransferErrors.InstallerNotOfficial, notOfficial.Error);
        Assert.Empty(_fake.Calls);

        var started = await CallAsync(routes, "/prepare-receiver", PrepareBody());
        Assert.Equal(200, started.Status);
        Assert.Equal(TransferStates.Running, started.Json!["state"]!.GetValue<string>());
        Assert.Equal(LeafTransferProtocol.PrepareReceiverMethod, _fake.Calls.Single().Method);
        Assert.Equal("1.4.2", _fake.Calls.Single().Parameters["version"]!.GetValue<string>());

        _fake.Refusal = (LeafTransferErrors.ReceiverNewer, "The receiver installed here is 1.5.0.");
        var newer = await CallAsync(routes, "/prepare-receiver", PrepareBody());
        Assert.Equal(409, newer.Status);
        Assert.Equal(LeafTransferErrors.ReceiverNewer, newer.Error);
        _fake.Refusal = (LeafTransferErrors.UnsupportedOs, "Linux only.");
        Assert.Equal(422, (await CallAsync(routes, "/prepare-receiver", PrepareBody())).Status);
    }

    [Fact]
    public async Task Status_long_polls_until_the_node_pushes_progress()
    {
        await StartAsync();
        var routes = Routes();
        await ArmAsync(routes, true);
        var waiting = CallAsync(routes, "/status", method: "GET", query: "?after=1&waitSeconds=20");
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        _fake.Status = Progress(2, TransferStates.Running, TransferPhases.Downloading);
        await _link!.Client.Session!.NotifyAsync(LeafTransferProtocol.ProgressNotification, _fake.Status.ToJson());
        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(200, answer.Status);
        Assert.Equal("node", answer.Json!["source"]!.GetValue<string>());
        Assert.Equal(TransferPhases.Downloading, answer.Json["operation"]!["phase"]!.GetValue<string>());
        Assert.Equal(2, _board.Latest(_node)!.Sequence);
        Assert.Equal("invalid_request", (await CallAsync(routes, "/status", method: "GET", query: "?waitSeconds=61")).Error);
    }

    [Fact]
    public async Task The_setup_code_is_answered_without_being_logged()
    {
        await StartAsync();
        var routes = Routes();
        await ArmAsync(routes, true);
        var answer = await CallAsync(routes, "/receiver/setup-code");
        Assert.Equal(200, answer.Status);
        Assert.Equal(FakeTransferNode.SetupCode, answer.Json!["setupCode"]!.GetValue<string>());
        Assert.Equal("no-store", answer.Headers.CacheControl.ToString());
        Assert.DoesNotContain(_rcLog, line => line.Contains(FakeTransferNode.SetupCode, StringComparison.Ordinal));
    }

    // ================================================================= the receiver proxy

    [Fact]
    public async Task The_proxy_forwards_a_restore_body_exactly_and_answers_as_the_receiver_did()
    {
        await StartAsync();
        var routes = Routes();
        await ArmAsync(routes, true);
        const string secret = "r2-secret-0f9e8d7c6b5a";
        var body = "{\"operation\" : \"stage\", \"setupCode\":\"7K2M-QX4R-9TBW-H3NP\",\n \"source\":{\"repositoryCredentials\":{\"secretAccessKey\":\"" + secret + "\"}}}";
        var answer = await CallAsync(routes, "/receiver/restore", body);
        Assert.Equal(202, answer.Status);
        Assert.Equal("""{"state":"staging"}""", Encoding.UTF8.GetString(answer.Body));
        var forwarded = _fake.Forwarded.Single();
        Assert.Equal(LeafTransferProtocol.RestorePath, forwarded.Path);
        Assert.Equal(Encoding.UTF8.GetBytes(body), forwarded.Body);
        Assert.Contains(_rcLog, line => line.Contains("receiver restore operation=stage answered 202", StringComparison.Ordinal));
        Assert.DoesNotContain(_rcLog, line => line.Contains(secret, StringComparison.Ordinal) || line.Contains("7K2M", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"operation":"promote","grant":{}}""")]
    [InlineData("""{"operation":"stage-final"}""")]
    [InlineData("""{"source":{"operation":"stage"}}""")]
    public async Task The_proxy_refuses_other_operations_before_the_link(string body)
    {
        await StartAsync();
        var routes = Routes();
        await ArmAsync(routes, true);
        var answer = await CallAsync(routes, "/receiver/restore", body);
        Assert.Equal(400, answer.Status);
        Assert.Equal(LeafTransferErrors.OperationNotAllowed, answer.Error);
        Assert.Empty(_fake.Forwarded);
    }

    [Fact]
    public async Task The_warm_catalogue_streams_with_its_setup_header_and_needs_its_length()
    {
        await StartAsync();
        var routes = Routes();
        await ArmAsync(routes, true);
        var catalogue = new byte[2 * 1024 * 1024 + 3];
        new Random(9).NextBytes(catalogue);
        var answer = await CallAsync(routes, "/receiver/warm-assets-catalogue", raw: catalogue,
            header: (LeafTransferProtocol.SetupCodeHeader, FakeTransferNode.SetupCode));
        Assert.Equal(204, answer.Status);
        var forwarded = _fake.Forwarded.Single();
        Assert.Equal(catalogue, forwarded.Body);
        Assert.Equal(FakeTransferNode.SetupCode, forwarded.SetupHeader);

        var noLength = await CallAsync(routes, "/receiver/warm-assets-catalogue", raw: catalogue, contentLength: -1);
        Assert.Equal(411, noLength.Status);
    }

    // ================================================================= the rig

    private static string PrepareBody(string? url = null) => new JsonObject
    {
        ["version"] = "1.4.2",
        ["installerUrl"] = url ?? LeafTransferProtocol.OfficialInstallerPrefix + "redleaf-abc/install.sh",
        ["installerSha256"] = new string('b', 64),
    }.ToJsonString();

    private string Arm(bool armed, string transferId = TransferId)
        => new JsonObject { ["nodeId"] = _node, ["transferId"] = transferId, ["armed"] = armed }.ToJsonString();

    private Task<Answer> ArmAsync(NodeTransferRoutes routes, bool armed, ClaimsPrincipal? user = null)
        => SendAsync(routes, NodeTransferRoutes.ArmRoute, "PUT", Arm(armed), user: user);

    private Task<Answer> CallAsync(NodeTransferRoutes routes, string path, string body = "{}", string method = "POST", string? query = null,
        ClaimsPrincipal? user = null, IPAddress? peer = null, byte[]? raw = null, (string, string)? header = null, long? contentLength = null)
        => SendAsync(routes, NodeTransferRoutes.NodePrefix + path, method, body, query, user, peer, raw, header, contentLength);

    private async Task<Answer> SendAsync(NodeTransferRoutes routes, string route, string method, string? body = null, string? query = null,
        ClaimsPrincipal? user = null, IPAddress? peer = null, byte[]? raw = null, (string Name, string Value)? header = null, long? contentLength = null)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        NodeTransferRoutes.Map(app, routes);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext { RequestServices = app.Services, User = user ?? RedLeafService(_jwt) };
        context.Request.Method = method;
        if (route.Contains("{nodeId}", StringComparison.Ordinal)) context.Request.RouteValues["nodeId"] = _node;
        context.Connection.RemoteIpAddress = peer ?? IPAddress.Loopback;
        if (query is not null) context.Request.QueryString = new QueryString(query);
        if (header is { } h) context.Request.Headers[h.Name] = h.Value;
        var bytes = raw ?? Encoding.UTF8.GetBytes(body ?? "");
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = contentLength == -1 ? null : contentLength ?? bytes.Length;
        context.Request.ContentType = "application/json";
        var response = new MemoryStream();
        context.Response.Body = response;
        await endpoint.RequestDelegate!(context).WaitAsync(TimeSpan.FromSeconds(60));
        await app.DisposeAsync();
        return new Answer(context.Response.StatusCode, context.Response.Headers, response.ToArray());
    }

    private static TransferProgress Progress(long sequence, string state, string phase)
        => new("op1", "prepare-receiver", state, phase, "1.4.2", sequence, DateTimeOffset.UtcNow);

    /// <summary>A node's TransferHost in miniature: answers the four methods, runs the transfer forward to a fake receiver.</summary>
    private sealed class FakeTransferNode : LinkHandler
    {
        public const string SetupCode = "7K2M-QX4R-9TBW-H3NP";

        public sealed record Call(string Method, JsonObject Parameters);
        public sealed record Seen(string Path, byte[] Body, string? SetupHeader);

        public ConcurrentQueue<Call> Calls { get; } = new();
        public ConcurrentQueue<Seen> Forwarded { get; } = new();
        public (string Code, string Message)? Refusal { get; set; }
        public TransferProgress? Status { get; set; }
        public NodeHub? Hub { get; set; }
        private readonly ForwardHost _forward;

        public FakeTransferNode() => _forward = new ForwardHost(new Receiver(this), channel: ForwardChannel.LeafTransfer);

        public override ChannelAcceptance? AcceptChannel(LinkSession session, ChannelOpenInfo info)
            => _forward.Channel.Carries(info.Class) && session.HasFeature(LinkFeatures.LeafTransferV1) ? _forward.Accept(session, info) : null;

        public override ValueTask<JsonNode?> OnRequestAsync(LinkSession session, string method, JsonElement parameters, CancellationToken ct)
        {
            if (!LeafTransferProtocol.Methods.Contains(method) || !session.HasFeature(LinkFeatures.LeafTransferV1))
                return base.OnRequestAsync(session, method, parameters, ct);
            if (method == LeafTransferProtocol.StatusMethod)
                return ValueTask.FromResult<JsonNode?>(new JsonObject { ["operation"] = Status?.ToJson() });
            Calls.Enqueue(new Call(method, JsonNode.Parse(parameters.GetRawText())!.AsObject()));
            if (Refusal is { } refusal) throw new LinkRpcException(refusal.Code, refusal.Message);
            JsonNode answer = method switch
            {
                LeafTransferProtocol.DescribeMethod => new JsonObject { ["os"] = "linux", ["arch"] = "x64", ["receiver"] = new JsonObject() },
                LeafTransferProtocol.PrepareReceiverMethod => Progress(1, TransferStates.Running, TransferPhases.Checking).ToJson(),
                _ => new JsonObject { ["setupCode"] = SetupCode, ["issuedAt"] = DateTimeOffset.UtcNow.ToString("O") },
            };
            return ValueTask.FromResult<JsonNode?>(answer);
        }

        private sealed class Receiver(FakeTransferNode node) : IForwardTarget
        {
            public ForwardDecision Decide(ForwardOpen open) => ForwardDecision.Accept(LeafTransferProtocol.MaxWarmCatalogueBytes);

            public async Task<ForwardUpstreamResponse> ExchangeAsync(ForwardOpen open, ForwardDecision decision, Stream requestBody, CancellationToken ct)
            {
                var buffer = new MemoryStream();
                await requestBody.CopyToAsync(buffer, ct);
                var setup = open.Headers.FirstOrDefault(h => h.Key == LeafTransferProtocol.SetupCodeHeader).Value;
                node.Forwarded.Enqueue(new Seen(open.Path, buffer.ToArray(), setup));
                return open.Path == LeafTransferProtocol.RestorePath
                    ? new ForwardUpstreamResponse(202, [new("content-type", "application/json")], new MemoryStream("""{"state":"staging"}"""u8.ToArray()))
                    : new ForwardUpstreamResponse(204, [], new MemoryStream());
            }

            public Task<WebSocket> ConnectAsync(ForwardOpen open, ForwardDecision decision, CancellationToken ct) => throw new NotSupportedException();
        }
    }
}
