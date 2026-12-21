using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.Core.Configuration;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests.VoicePipeline;

[Collection("VoicePipeline")]
public sealed class VoiceRelayTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preflight_fails_closed_and_a_ticket_reaches_only_the_matching_native_peer_once(bool? supportsAlternateTurnPorts)
    {
        var grants = Credentials();
        const string alternate = "turn:turn.cloudflare.com:443?transport=udp";
        using var mintResponse = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            iceServers = new[] { new
            {
                urls = new[] { CloudflareTurn.Udp, alternate, CloudflareTurn.Tls, "turn:foreign.invalid:3478?transport=udp" },
                username = grants.Browser.Username,
                credential = grants.Browser.Credential,
            } },
        }));
        int mints = 0, peers = 0;
        VoiceIceServer? applied = null;
        var config = VoicePipelineTestKit.Config(extra =>
        {
            extra["turnEnabled"] = true;
            extra["turnKeyId"] = "test-key";
        });
        config.EntitySlug = "voice-pipeline";
        config.ApiKey = "vault-test";
        config.KeyBinding = new("vault-test", "https://rtc.live.cloudflare.com:443");
        var provider = new VoicePipelineProvider(config, _ => { }, new FakeCalls(), settings =>
        {
            peers++;
            applied = settings.RelayIceServer;
            return new FakePeer(manualPlayback: true) { OpenOnNegotiate = false };
        }, new SessionSlots(), (id, secret, alternatePorts, _) =>
        {
            Assert.Equal("test-key", id);
            Assert.Equal("vault-test", secret);
            mints++;
            var browser = CloudflareTurn.Parse(mintResponse.RootElement, true, secret, alternatePorts);
            return Task.FromResult(new VoiceRelayCredentials(browser, grants.Native, grants.ExpiresAt));
        }, () => true);
        await provider.StartAsync();
        var other = new VoicePipelineProvider(config, _ => { }, new FakeCalls(),
            _ => throw new InvalidOperationException("The mismatched provider must never create a peer"),
            nativeAvailable: () => true);
        await other.StartAsync();
        var registry = new CapabilityRegistry();
        registry.Register("voice-session", new() { Slug = "voice-session", DisplayName = "Test voice" },
            new() { Providers = new() { ["pipeline-instance"] = config } },
            new() { ["pipeline-instance"] = provider, ["other"] = other }, "pipeline-instance");
        using var http = new HttpClient(new CallbackHandler());
        var records = new VoiceCallRecordTests.CapturingRecorder();
        var coordinator = new VoiceSessionCoordinator(http, (_, _) => { }, "http://127.0.0.1:18804") { Records = records };
        var builder = WebApplication.CreateSlimBuilder();
        var options = new JwtOptions { SigningKey = "voice-turn-endpoint-tests-local-signing-key-12345" };
        var jwt = new JwtService(options);
        var issuer = new ExecutionTokenIssuer(jwt, options);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IExecutionTokenIssuer>(issuer);
        await using var app = builder.Build();
        VoiceSessionEndpoints.Map(new EndpointRegistry(app), registry, coordinator);
        const string preflight = "/voice-session/relay-credentials";
        const string create = "/voice-session/sessions";
        var prepare = new Dictionary<string, object> { ["discussionId"] = "discussion-1", ["provider"] = "voice-pipeline" };
        if (supportsAlternateTurnPorts is { } optedIn) prepare["supportsAlternateTurnPorts"] = optedIn;
        Assert.Equal(403, (await Post(preflight, prepare, null)).Status);
        Assert.Equal(403, (await Post(preflight, prepare, Identity(discussion: "another"))).Status);
        Assert.Equal(403, (await Post(preflight, prepare, Identity(app: "codered"))).Status);
        Assert.Equal(403, (await Post(preflight, prepare, Identity() with { Context = [] })).Status);
        Assert.Equal(0, mints);
        config.Extra!["turnEnabled"] = false;
        Assert.Equal(503, (await Post(preflight, prepare, Identity())).Status);
        config.Extra["turnEnabled"] = true;

        var issued = await Post(preflight, prepare, Identity());
        Assert.Equal(200, issued.Status);
        Assert.Equal(1, mints);
        Assert.Equal(0, peers);
        Assert.DoesNotContain("native-password", issued.Body);
        Assert.DoesNotContain("vault-test", issued.Body);
        using var response = JsonDocument.Parse(issued.Body);
        var ticket = response.RootElement.GetProperty("relayTicket").GetString();
        var browserIceServer = response.RootElement.GetProperty("iceServers")[0];
        Assert.Equal("browser-password", browserIceServer.GetProperty("credential").GetString());
        string[] expectedUrls = supportsAlternateTurnPorts == true
            ? [CloudflareTurn.Udp, alternate, CloudflareTurn.Tls]
            : [CloudflareTurn.Udp, CloudflareTurn.Tls];
        Assert.Equal(expectedUrls, browserIceServer.GetProperty("urls").Deserialize<string[]>());
        Assert.True(response.RootElement.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);

        object Start(string? relayTicket, string provider = "pipeline-instance", string discussionId = "discussion-1")
            => new { relayTicket, provider, discussionId, offerSdp = "offer", aiSessionId = "ai", instructions = "hello" };
        Assert.Equal(403, (await Post(create, Start(ticket), null)).Status);
        Assert.Equal(409, (await Post(create, Start(ticket), Identity(agent: "different-agent"))).Status);
        Assert.Equal(409, (await Post(create, Start(ticket), Identity(user: "different-user"))).Status);
        Assert.Equal(409, (await Post(create, Start(ticket, discussionId: "other"), Identity(discussion: "other"))).Status);
        Assert.Equal(409, (await Post(create, Start(ticket, "other"), Identity())).Status);
        Assert.Equal(0, peers);
        Assert.Equal(201, (await Post(create, Start(ticket), Identity())).Status);
        Assert.Same(grants.Native, applied);
        Assert.Equal(409, (await Post(create, Start(ticket), Identity())).Status);
        Assert.Equal(1, peers);
        Assert.Equal(201, (await Post(create, Start(null), Identity())).Status);
        Assert.Null(applied);
        Assert.Equal(1, mints);
        await coordinator.StopAllAsync(default);
        // The call record names the provider as the voice-session capability lists it, not by its entity slug.
        Assert.NotEmpty(records.Rows);
        Assert.All(records.Rows, item => Assert.Equal("pipeline-instance", item.Row.Provider));

        async Task<(int Status, string Body)> Post(string path, object body, ExecutionIdentity? identity)
        {
            // POST only: GET /voice-session/sessions (the call record list) shares the create route's pattern.
            var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>().Single(endpoint => endpoint.RoutePattern.RawText == path
                    && endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains("POST") == true);
            var ctx = new DefaultHttpContext { RequestServices = app.Services };
            if (identity is not null)
                ctx.User = jwt.ValidateToken(issuer.Issue(identity,
                    new ExecutionPrincipal(identity.Beneficiary.Id!, "test@example.test", "Test", ["admin"])).AccessToken)!;
            else
                ctx.User = new(new ClaimsIdentity([new Claim("sub", "user-1")], "LocalDefault"));
            ctx.Request.Method = "POST";
            ctx.Request.ContentType = "application/json";
            ctx.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body));
            using var stream = new MemoryStream();
            ctx.Response.Body = stream;
            using var scope = identity is null ? null : ExecutionContextScope.Push(identity);
            await endpoint.RequestDelegate!(ctx);
            Assert.Contains("no-store", ctx.Response.Headers.CacheControl.ToString());
            return (ctx.Response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        }
    }

    [Fact]
    public async Task Ticket_expiry_and_quotas_hold_after_consumption_and_under_concurrency()
    {
        var clock = new TestClock();
        var tickets = new VoiceRelayTickets(clock);
        var scope = new VoiceRelayScope("user", "agent", "discussion");
        var provider = new VoicePipelineProvider(VoicePipelineTestKit.Config(), "voice-session", _ => { });
        var credentials = Credentials();
        var (ticket, expiry) = tickets.Issue(scope, provider, credentials);
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => tickets.Consume(ticket, scope, provider))));
        Assert.Single(results.OfType<VoiceIceServer>());
        for (var i = 0; i < 4; i++) Assert.True(tickets.TryReserveIssuance(scope));
        Assert.False(tickets.TryReserveIssuance(scope));
        for (var i = 0; i < 56; i++) Assert.True(tickets.TryReserveIssuance(scope with { Discussion = $"other-{i}" }));
        Assert.False(tickets.TryReserveIssuance(scope with { Discussion = "overflow" }));
        var (next, _) = tickets.Issue(scope, provider, credentials);
        clock.Now = expiry;
        Assert.Null(tickets.Consume(next, scope, provider));
        Assert.True(tickets.TryReserveIssuance(scope));
    }

    [Fact]
    public void Cloudflare_results_are_credentialed_and_url_allowlisted_by_role()
    {
        using var document = JsonDocument.Parse("""
            {"iceServers":[{"urls":["stun:stun.cloudflare.com:3478"]},
            {"urls":["turn:turn.cloudflare.com:3478?transport=udp","turn:turn.cloudflare.com:3478?transport=tcp",
            "turns:turn.cloudflare.com:5349?transport=tcp","turn:turn.cloudflare.com:443?transport=udp",
            "turn:turn.cloudflare.com:80?transport=tcp","turns:turn.cloudflare.com:443?transport=tcp",
            "turn:foreign.invalid:3478?transport=udp","turn:turn.cloudflare.com:80?transport=udp",
            "turn:turn.cloudflare.com:3478?transport=udp"],
            "username":"temporary-user","credential":"temporary-password"}]}
            """);
        Assert.Equal([
            CloudflareTurn.Udp,
            "turn:turn.cloudflare.com:3478?transport=tcp",
            "turns:turn.cloudflare.com:5349?transport=tcp",
            "turn:turn.cloudflare.com:443?transport=udp",
            "turn:turn.cloudflare.com:80?transport=tcp",
            CloudflareTurn.Tls,
        ], CloudflareTurn.Parse(document.RootElement, true, "vault", supportsAlternateTurnPorts: true).Urls);
        Assert.Equal([CloudflareTurn.Udp, CloudflareTurn.Tls], CloudflareTurn.Parse(document.RootElement, true, "vault").Urls);
        Assert.Equal([CloudflareTurn.Udp], CloudflareTurn.Parse(document.RootElement, false, "vault", supportsAlternateTurnPorts: true).Urls);
        Assert.Throws<InvalidOperationException>(() => CloudflareTurn.Parse(document.RootElement, true, "temporary-password"));
        using var malformed = JsonDocument.Parse("""
            {"iceServers":[{"urls":["turn:turn.cloudflare.com:3478?transport=udp"],"username":"user","credential":"bad\u0000key"}]}
            """);
        Assert.Throws<InvalidOperationException>(() => CloudflareTurn.Parse(malformed.RootElement, false, "vault"));
    }

    [Fact]
    public void Cloudflare_browser_accepts_an_alternate_alone_but_requires_an_approved_turn_url()
    {
        const string alternate = "turn:turn.cloudflare.com:443?transport=udp";
        using var approved = Response(alternate);
        Assert.Equal([alternate], CloudflareTurn.Parse(approved.RootElement, true, "vault", supportsAlternateTurnPorts: true).Urls);
        Assert.Throws<InvalidOperationException>(() => CloudflareTurn.Parse(approved.RootElement, true, "vault"));
        Assert.Throws<InvalidOperationException>(() => CloudflareTurn.Parse(approved.RootElement, false, "vault"));

        using var foreign = Response("turns:turn.cloudflare.com.foreign.invalid:443?transport=tcp");
        Assert.Throws<InvalidOperationException>(() => CloudflareTurn.Parse(foreign.RootElement, true, "vault", supportsAlternateTurnPorts: true));

        static JsonDocument Response(string url) => JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            iceServers = new[] { new { urls = new[] { url }, username = "temporary-user", credential = "temporary-password" } },
        }));
    }

    [Fact]
    public void Relay_sdp_requires_a_udp_relay_candidate_and_removes_host_candidates()
    {
        const string host = "a=candidate:1 1 UDP 2122260223 127.0.0.1 12345 typ host\r\n";
        const string relay = "a=candidate:2 1 UDP 2122260223 192.0.2.1 23456 typ relay\r\n";
        Assert.Throws<ArgumentException>(() => WebRtcPeer.RelayOnlySdp(host, offer: true));
        Assert.Throws<VoiceRelayCandidateException>(() => WebRtcPeer.RelayOnlySdp(host, offer: false));
        Assert.Equal(relay, WebRtcPeer.RelayOnlySdp(host + relay, offer: false));
    }

    [Theory]
    [InlineData("UDP", "192.0.2.1", 23456, "relay", true)]
    [InlineData("udp", "192.0.2.1", 23456, "prflx", true)]
    [InlineData("UDP", "::ffff:192.0.2.1", 23456, "prflx", true)]
    [InlineData("UDP", "192.0.2.1", 23457, "prflx", false)]
    [InlineData("UDP", "192.0.2.2", 23456, "relay", false)]
    [InlineData("UDP", "192.0.2.1", 23456, "host", false)]
    [InlineData("TCP", "192.0.2.1", 23456, "relay", false)]
    public void Only_an_offered_browser_relay_endpoint_can_pass_media(
        string protocol, string address, int port, string type, bool allowed)
    {
        HashSet<IPEndPoint> offered = [];
        WebRtcPeer.RelayOnlySdp(
            "a=candidate:1 1 UDP 16777215 192.0.2.1 23456 typ relay\r\n"
            + "a=candidate:2 1 UDP 16777215 192.0.2.1 23457 typ host\r\n",
            offer: true, offered);
        Assert.Equal(allowed, WebRtcPeer.IsAdmittedBrowserRelay(
            $"a=candidate:3 1 {protocol} 16777215 {address} {port} typ {type}", offered));
    }

    [NativeFact(Timeout = 20_000)]
    public async Task A_real_peer_reports_a_missing_allocation_without_falling_back()
    {
        using var noTurn = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)noTurn.Client.LocalEndPoint!).Port;
        var settings = new VoicePipelineSettings
        {
            UdpPortBegin = 0,
            UdpPortEnd = 0,
            RelayIceServer = new([$"turn:127.0.0.1:{port}?transport=udp"], "test:user", "test@password"),
        };
        using var peer = new WebRtcPeer(settings, _ => { });
        var offer = NativeLifecycleTests.OfferSdp()
            + $"a=candidate:2 1 UDP 16777215 127.0.0.1 {port} typ relay\r\n";
        await Assert.ThrowsAsync<VoiceRelayCandidateException>(() => peer.NegotiateAsync(offer, default));
    }

    private static ExecutionIdentity Identity(string discussion = "discussion-1", string app = "nova",
        string agent = "agent-1", string user = "user-1") => new(
        ExecutionIdentity.CurrentSchemaVersion, Guid.NewGuid().ToString(),
        new(app, "Test App"), new("agent", agent, "Test Agent", agent),
        new("user", user), [new ExecutionContextReference("discussion", discussion)]);

    private static VoiceRelayCredentials Credentials() => new(
        new([CloudflareTurn.Udp, CloudflareTurn.Tls], "browser-user", "browser-password"),
        new([CloudflareTurn.Udp], "native-user", "native-password"), DateTimeOffset.UtcNow.AddMinutes(20));

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CallbackHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
