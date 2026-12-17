using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Transfer;
using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// <c>leaf.transfer.v1</c> on the link (transfer ownership, slice 1a): the feature is negotiated only when both sides list
/// it, the server can list it to one node alone and renegotiate only that node, the <c>transfer.http</c> forward is the
/// <c>port</c> protocol on its own class and gate, and the contract's parsers (installer URL, prepare parameters, restore
/// operation, progress) and redaction.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class LeafTransferLinkTests
{
    private static readonly IReadOnlyList<string> Base = [LinkFeatures.DescribeV1, LinkFeatures.DiagEcho];

    // ================================================================= negotiation

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)] // the owner allowed it, the server did not arm a transfer
    [InlineData(false, true, false)] // the server armed it, the owner never allowed it
    [InlineData(false, false, false)]
    public async Task The_feature_is_negotiated_only_when_both_sides_list_it(bool node, bool server, bool negotiated)
    {
        await using var pair = new LinkPair(nodeFeatures: node ? [.. Base, LinkFeatures.LeafTransferV1] : Base,
            serverFeatures: server ? [.. Base, LinkFeatures.LeafTransferV1] : Base).Start();
        var session = await pair.OnlineAsync();
        Assert.Equal(negotiated, session.HasFeature(LinkFeatures.LeafTransferV1));
        Assert.Equal(negotiated, pair.Server.FindSession(LinkPair.NodeId)!.HasFeature(LinkFeatures.LeafTransferV1));
    }

    [Fact]
    public async Task The_server_arms_one_node_and_renegotiates_only_that_node()
    {
        var armed = new ConcurrentDictionary<string, bool>();
        IReadOnlyList<string> Offer(string nodeId) => armed.ContainsKey(nodeId) ? [.. Base, LinkFeatures.LeafTransferV1] : Base;
        await using var pair = new LinkPair(nodeFeatures: [.. Base, LinkFeatures.LeafTransferV1], serverFeatures: Base,
            currentServerFeaturesFor: Offer).Start();
        var first = await pair.OnlineAsync();
        Assert.False(first.HasFeature(LinkFeatures.LeafTransferV1));

        // Another node's change ends nothing here.
        var before = pair.Server.FindSession(LinkPair.NodeId)!.LinkSessionId;
        Assert.Equal(0, await pair.Server.RenegotiateAsync(id => id == "node_01JCK4Z8X9T5V6W7Y8Z9A0B1ZZ"));
        Assert.Equal(before, pair.Server.FindSession(LinkPair.NodeId)!.LinkSessionId);

        armed[LinkPair.NodeId] = true;
        Assert.Equal(1, await pair.Server.RenegotiateAsync(id => id == LinkPair.NodeId));
        await Wait.UntilAsync(() => pair.Server.FindSession(LinkPair.NodeId) is { IsAttached: true } s && s.LinkSessionId != before,
            what: "the renegotiated link");
        Assert.True(pair.Server.FindSession(LinkPair.NodeId)!.HasFeature(LinkFeatures.LeafTransferV1));

        // Disarmed: the next renegotiation takes it away again.
        armed.TryRemove(LinkPair.NodeId, out _);
        before = pair.Server.FindSession(LinkPair.NodeId)!.LinkSessionId;
        await pair.Server.RenegotiateAsync(id => id == LinkPair.NodeId);
        await Wait.UntilAsync(() => pair.Server.FindSession(LinkPair.NodeId) is { IsAttached: true } s && s.LinkSessionId != before,
            what: "the disarmed link");
        Assert.False(pair.Server.FindSession(LinkPair.NodeId)!.HasFeature(LinkFeatures.LeafTransferV1));
    }

    // ================================================================= the transfer.http forward

    [Fact]
    public async Task A_transfer_forward_carries_a_body_byte_for_byte_on_its_own_class()
    {
        var target = new EchoTarget();
        var host = new ForwardHost(target, channel: ForwardChannel.LeafTransfer);
        var handler = new TransferNodeHandler(host);
        await using var pair = new LinkPair(handler,
            nodeFeatures: [.. Base, LinkFeatures.LeafTransferV1], serverFeatures: [.. Base, LinkFeatures.LeafTransferV1]).Start();
        await pair.OnlineAsync();
        var client = new ForwardClient(() => pair.Server.FindSession(LinkPair.NodeId), channel: ForwardChannel.LeafTransfer);
        using var http = new HttpClient(client.CreateHandler(LeafTransferProtocol.ReceiverRuntime)) { BaseAddress = new Uri("http://r.invalid/") };
        var body = Encoding.UTF8.GetBytes("{ \"operation\" :\"stage\",\n \"x\": [1, 2 ,3] }");
        using var response = await http.PostAsync(LeafTransferProtocol.RestorePath, new ByteArrayContent(body));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(body, target.Bodies.Single());
        Assert.Equal(ChannelClasses.TransferHttp.Name, handler.Classes.Single());
    }

    [Fact]
    public async Task A_transfer_forward_needs_the_feature_and_never_reaches_a_runtime_forward()
    {
        // A link that negotiated only the runtime forward: the transfer client refuses before opening anything.
        var runtimeHost = new ForwardHost(new EchoTarget());
        await using var pair = new LinkPair(new TransferNodeHandler(runtimeHost),
            nodeFeatures: ForwardFeatures.Node, serverFeatures: ForwardFeatures.Server).Start();
        await pair.OnlineAsync();
        var transfer = new ForwardClient(() => pair.Server.FindSession(LinkPair.NodeId), channel: ForwardChannel.LeafTransfer);
        using var http = new HttpClient(transfer.CreateHandler(LeafTransferProtocol.ReceiverRuntime)) { BaseAddress = new Uri("http://r.invalid/") };
        var refused = await Assert.ThrowsAsync<ForwardException>(() => http.PostAsync(LeafTransferProtocol.RestorePath, new StringContent("{}")));
        Assert.Equal(ForwardErrorCodes.Unsupported, refused.Code);

        // A runtime forward host never accepts the transfer class, nor a transfer host the runtime classes.
        Assert.False(runtimeHost.Channel.Carries(ChannelClasses.TransferHttp.Name));
        Assert.False(ForwardChannel.LeafTransfer.Carries(ChannelClasses.Port.Name));
        Assert.False(ForwardChannel.LeafTransfer.Carries(ChannelClasses.PortWs.Name));
        Assert.Null(ForwardChannel.LeafTransfer.WsClass);
        var ws = await Assert.ThrowsAsync<ForwardException>(() => transfer.ConnectWebSocketAsync(LeafTransferProtocol.ReceiverRuntime, "/ws", ""));
        Assert.Equal(ForwardErrorCodes.Unsupported, ws.Code);
    }

    // ================================================================= the contract's parsers

    [Theory]
    [InlineData("https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/redleaf-1a2b3c/install.sh", true)]
    [InlineData("https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/v1.4.2-nightly.3/install.sh", true)]
    [InlineData("http://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/redleaf-1a2b3c/install.sh", false)]
    [InlineData("https://github.com/someone-else/redleaf-releases/releases/download/redleaf-1a2b3c/install.sh", false)]
    [InlineData("https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/redleaf-1a2b3c/install.sh?x", false)]
    [InlineData("https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/redleaf-1a2b3c/install.sh#x", false)]
    [InlineData("https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/a/b/install.sh", false)]
    [InlineData("https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/../install.sh", false)]
    [InlineData("https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download//install.sh", false)]
    [InlineData("https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/redleaf-1a2b3c/redleaf-launcher", false)]
    public void Only_an_official_release_install_sh_is_an_installer_url(string url, bool official)
        => Assert.Equal(official, LeafTransferProtocol.IsOfficialInstallerUrl(url));

    [Fact]
    public void Prepare_parameters_are_exactly_the_contract()
    {
        const string url = LeafTransferProtocol.OfficialInstallerPrefix + "redleaf-1/install.sh";
        var sha = new string('a', 64);
        var parsed = Parse($$"""{"version":"1.4.2","installerUrl":"{{url}}","installerSha256":"{{sha}}"}""", out _, out _);
        Assert.Equal(new PrepareReceiverRequest("1.4.2", url, sha, "nightly"), parsed);
        Assert.Equal("stable", Parse($$"""{"version":"1.4.2","installerUrl":"{{url}}","installerSha256":"{{sha}}","channel":"stable"}""", out _, out _)!.Channel);

        Assert.Null(Parse($$"""{"version":"1.4.2","installerUrl":"{{url}}","installerSha256":"{{sha}}","path":"/tmp"}""", out var unknown, out var code));
        Assert.Equal(LinkErrorCodes.InvalidParams, code);
        Assert.DoesNotContain("/tmp", unknown);
        Assert.Null(Parse($$"""{"version":"1.4.2","installerUrl":"{{url}}","installerSha256":"{{sha.ToUpperInvariant()}}"}""", out _, out code));
        Assert.Equal(LinkErrorCodes.InvalidParams, code);
        Assert.Null(Parse($$"""{"version":"latest","installerUrl":"{{url}}","installerSha256":"{{sha}}"}""", out _, out code));
        Assert.Null(Parse($$"""{"version":"1.4.2","installerUrl":"{{url}}","installerSha256":"{{sha}}","channel":"beta"}""", out _, out code));
        Assert.Null(Parse($$"""{"version":"1.4.2","installerUrl":"https://evil.example/install.sh","installerSha256":"{{sha}}"}""", out _, out code));
        Assert.Equal(LeafTransferErrors.InstallerNotOfficial, code);
        Assert.Null(Parse($$"""{"version":"1.4.2","version":"1.4.3","installerUrl":"{{url}}","installerSha256":"{{sha}}"}""", out _, out code));

        static PrepareReceiverRequest? Parse(string json, out string? problem, out string code)
        {
            using var document = JsonDocument.Parse(json);
            return PrepareReceiverRequest.Parse(document.RootElement, out problem, out code);
        }
    }

    [Theory]
    [InlineData("""{"operation":"stage","source":{"operation":"promote"}}""", "stage")]
    [InlineData("""{"setupCode":"X","operation":"status"}""", "status")]
    [InlineData(""" {"operation":"cancel"} """, "cancel")]
    [InlineData("""{"operation":"promote"}""", "promote")]
    [InlineData("""{"operation":"status","operation":"status"}""", null)]
    [InlineData("""{"operation":1}""", null)]
    [InlineData("""{"source":{"operation":"status"}}""", null)]
    [InlineData("""[{"operation":"status"}]""", null)]
    [InlineData("""{"operation":"status"} {"operation":"promote"}""", null)]
    [InlineData("{\"operation\":\"status\"", null)]
    [InlineData("", null)]
    public void The_restore_operation_is_read_from_the_top_level_only(string body, string? operation)
        => Assert.Equal(operation, LeafTransferProtocol.RestoreOperation(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void Only_stage_status_and_cancel_are_forwarded()
    {
        Assert.Equal(["stage", "status", "cancel"], LeafTransferProtocol.RestoreOperations);
        foreach (var other in new[] { "promote", "stage-final", "adoption-challenge", "adoption-warm-challenge", "adoption-warm-verify",
                     "adoption-warm-verifier-admit", "Stage", "" })
            Assert.False(LeafTransferProtocol.IsForwardedRestoreOperation(other));
    }

    [Fact]
    public void Progress_round_trips_and_a_malformed_one_is_dropped()
    {
        var progress = new TransferProgress("op1", "prepare-receiver", TransferStates.Failed, TransferPhases.Verifying, "1.4.2", 7,
            DateTimeOffset.Parse("2026-12-17T10:00:00Z"), LeafTransferErrors.InstallerSha256Mismatch, "nothing was run", 30, 30);
        var json = progress.ToJson().ToJsonString();
        using var document = JsonDocument.Parse(json);
        Assert.Equal(progress, TransferProgress.Parse(document.RootElement));
        using var bad = JsonDocument.Parse("""{"operationId":"op1","operation":"prepare-receiver","state":"done","phase":"x","version":"1","sequence":1,"at":"2026-12-17T10:00:00Z"}""");
        Assert.Null(TransferProgress.Parse(bad.RootElement));
    }

    [Fact]
    public void A_log_line_names_the_operation_and_never_a_credential()
    {
        var line = LeafTransferRedaction.Describe(LeafTransferProtocol.RestorePath, "stage", 1234, 202, "forwarded");
        Assert.Equal("receiver restore operation=stage requestBytes=1234 status=202 outcome=forwarded", line);
        // An operation the proxy does not forward is never echoed (it is caller-chosen text).
        Assert.DoesNotContain("SECRET", LeafTransferRedaction.Describe(LeafTransferProtocol.RestorePath, "SECRET", 1, null, "refused"));
        Assert.Equal("RedLeaf installer: code [redacted] issued",
            LeafTransferRedaction.ScrubInstallerOutput("RedLeaf installer: code 7K2M-QX4R-9TBW-H3NP issued"));
    }

    // ================================================================= fakes

    private sealed class TransferNodeHandler(ForwardHost host) : LinkHandler
    {
        public ConcurrentQueue<string> Classes { get; } = new();

        public override ChannelAcceptance? AcceptChannel(LinkSession session, ChannelOpenInfo info)
        {
            Classes.Enqueue(info.Class);
            return host.Channel.Carries(info.Class) ? host.Accept(session, info) : null;
        }
    }

    /// <summary>Records each body and the class it came on; answers 200.</summary>
    private sealed class EchoTarget : IForwardTarget
    {
        public ConcurrentQueue<byte[]> Bodies { get; } = new();

        public ForwardDecision Decide(ForwardOpen open) => ForwardDecision.Accept(1024 * 1024);

        public async Task<ForwardUpstreamResponse> ExchangeAsync(ForwardOpen open, ForwardDecision decision, Stream requestBody, CancellationToken ct)
        {
            var buffer = new MemoryStream();
            await requestBody.CopyToAsync(buffer, ct);
            Bodies.Enqueue(buffer.ToArray());
            return new ForwardUpstreamResponse(200, [new("content-type", "application/json")], new MemoryStream("{}"u8.ToArray()));
        }

        public Task<WebSocket> ConnectAsync(ForwardOpen open, ForwardDecision decision, CancellationToken ct) => throw new NotSupportedException();
    }
}
