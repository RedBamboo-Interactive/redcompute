using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RedCompute.Plugin.VoicePipeline;
using Xunit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>The path of a call whose browser runs on this PC: which address the peer binds and which candidates it keeps.</summary>
[Collection("VoicePipeline")]
public sealed class DirectVoicePathTests
{
    private const string Firefox = "o=mozilla...THIS_IS_SDPARTA-99.0 1 0 IN IP4 127.0.0.1";
    private const string Chromium = "o=- 1 2 IN IP4 127.0.0.1";
    private static readonly IPAddress Lan = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress Other = IPAddress.Parse("198.51.100.7");
    private static readonly IPAddress Six = IPAddress.Parse("2001:db8::7");
    private static readonly IPAddress[] Own = [IPAddress.Loopback, Six, Other, Lan];

    [Fact]
    public void Chromium_stays_on_loopback_and_keeps_only_candidates_reachable_from_it()
    {
        var offer = Offer(Chromium, Udp("192.0.2.10", 1), Tcp("192.0.2.10"), Udp("127.0.0.1", 2), Udp("name.local", 3));
        // Loopback needs no look at the PC's networks: a failure there must not cost the call.
        var (bind, filtered) = WebRtcPeer.DirectPath(offer,
            () => throw new NetworkInformationException(), () => throw new NetworkInformationException());
        Assert.Equal(IPAddress.Loopback, bind);
        Assert.Equal(Offer(Chromium, Udp("127.0.0.1", 2)), filtered);
    }

    [Fact]
    public void Firefox_uses_the_offered_address_of_the_default_route()
    {
        var offer = Offer(Firefox, Udp("198.51.100.7", 1), Udp("192.0.2.10", 2), Tcp("192.0.2.10"),
            Udp("192.0.2.10", 3, component: 2), Udp("2001:db8::7", 4));
        var (bind, filtered) = WebRtcPeer.DirectPath(offer, () => Own, () => Lan);
        Assert.Equal(Lan, bind);
        Assert.Equal(Offer(Firefox, Udp("192.0.2.10", 2)), filtered);
    }

    [Theory]
    [InlineData("198.51.100.7", new[] { "2001:db8::7", "198.51.100.7" })] // IPv4 first
    [InlineData("2001:db8::7", new[] { "2001:db8::7" })]
    [InlineData("127.0.0.1", new[] { "192.0.2.10", "127.0.0.1" })] // media.peerconnection.ice.loopback=true
    public void Firefox_without_a_default_route_uses_another_offered_address_of_this_pc(string expected, string[] offered)
        => Assert.Equal(IPAddress.Parse(expected),
            WebRtcPeer.DirectPath(Offer(Firefox, [.. offered.Select(a => Udp(a, 1))]), () => Own, () => null).Bind);

    [Fact]
    public void Firefox_behind_an_mdns_name_uses_the_default_route()
    {
        var (bind, filtered) = WebRtcPeer.DirectPath(Offer(Firefox, Udp("5a3e.local", 1)), () => Own, () => Lan);
        Assert.Equal(Lan, bind);
        Assert.DoesNotContain("a=candidate:", filtered);
    }

    [Theory]
    [InlineData("")]            // a PC without a network
    [InlineData("203.0.113.9")] // the address of another computer
    public void Firefox_without_an_address_of_this_pc_is_refused_at_once_with_the_reason(string offered)
    {
        var offer = offered.Length == 0 ? Offer(Firefox) : Offer(Firefox, Udp(offered, 1));
        var refused = Assert.Throws<ArgumentException>(() => WebRtcPeer.DirectPath(offer, () => Own, () => Lan));
        Assert.Equal("Firefox has no network address on this PC to call from. Connect the PC to a network, then call again.",
            refused.Message); // shown to the caller as is
    }

    /// <summary>libjuice keeps 30 remote candidates: the browser's own check must still find room after a long offer.</summary>
    [NativeTheory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_real_peer_answers_the_browser_after_an_offer_of_342_candidates(bool firefox)
    {
        var address = firefox ? NetworkAddress() : IPAddress.Loopback;
        if (address is null) return; // no network here: refused, as tested above
        using var browser = new UdpClient(new IPEndPoint(address, 0));
        var port = ((IPEndPoint)browser.Client.LocalEndPoint!).Port;
        var candidates = Enumerable.Range(0, 341).Select(i => Udp($"203.0.113.{i % 250 + 1}", 20_000 + i))
            .Append(Udp(address.ToString(), port));
        var offer = NativeLifecycleTests.OfferSdp();
        if (firefox) offer = offer.Replace("o=- 4611731400430051336 2 IN IP4 127.0.0.1", Firefox);
        offer = offer.Replace("a=mid:0\r\n", "a=mid:0\r\n" + string.Concat(candidates.Select(c => c + "\r\n")));

        using var peer = new WebRtcPeer(new VoicePipelineSettings { UdpPortBegin = 50320, UdpPortEnd = 50339 }, _ => { });
        var answer = await peer.NegotiateAsync(offer, default);

        var native = Regex.Matches(answer, @"a=candidate:\S+ 1 UDP \d+ (\S+) (\d+) typ host");
        Assert.All(native, m => Assert.Equal(address.ToString(), m.Groups[1].Value)); // never another interface
        Assert.Equal(!firefox, answer.Contains("tcptype passive"));
        var request = BindingRequest(Value(answer, "ice-ufrag") + ":abcd", Value(answer, "ice-pwd"));
        var target = new IPEndPoint(address, int.Parse(native[0].Groups[2].Value));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await browser.SendAsync(request, target, deadline.Token);
        while (true)
        {
            var packet = (await browser.ReceiveAsync(deadline.Token)).Buffer;
            if (BinaryPrimitives.ReadUInt16BigEndian(packet) != 0x0101) continue; // the peer's own checks
            Assert.Equal(request[8..20], packet[8..20]);
            return;
        }
    }

    private static string Offer(string origin, params string[] candidates)
        => string.Join("\r\n", ["v=0", origin, "s=-", "m=audio 9 UDP/TLS/RTP/SAVPF 111", .. candidates, "a=end-of-candidates", ""]);

    private static string Udp(string address, int port, int component = 1)
        => $"a=candidate:0 {component} UDP 2122252543 {address} {port} typ host";

    private static string Tcp(string address) => $"a=candidate:1 1 TCP 2105524479 {address} 9 typ host tcptype active";

    private static string Value(string sdp, string name) => Regex.Match(sdp, $@"a={name}:(\S+)").Groups[1].Value;

    private static IPAddress? NetworkAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork
            && (!OperatingSystem.IsWindows() || a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred))?.Address;

    /// <summary>An ICE connectivity check (RFC 8445 §7.2.2) signed with the peer's password.</summary>
    private static byte[] BindingRequest(string username, string password)
    {
        var name = Encoding.UTF8.GetBytes(username);
        var body = new List<byte>();
        void Attribute(ushort type, ReadOnlySpan<byte> value)
        {
            Span<byte> head = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16BigEndian(head, type);
            BinaryPrimitives.WriteUInt16BigEndian(head[2..], (ushort)value.Length);
            body.AddRange(head);
            body.AddRange(value);
            while (body.Count % 4 != 0) body.Add(0);
        }
        Attribute(0x0006, name);
        Attribute(0x0024, [0x6E, 0x7F, 0x00, 0xFF]);         // PRIORITY
        Attribute(0x802A, RandomNumberGenerator.GetBytes(8)); // ICE-CONTROLLING
        var message = new byte[20 + body.Count];
        BinaryPrimitives.WriteUInt16BigEndian(message, 0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)(body.Count + 24)); // MESSAGE-INTEGRITY included
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(4), 0x2112A442);
        RandomNumberGenerator.Fill(message.AsSpan(8, 12));
        body.CopyTo(message, 20);
        var integrity = HMACSHA1.HashData(Encoding.UTF8.GetBytes(password), message);
        Attribute(0x0008, integrity);
        return [.. message, .. body.TakeLast(24)];
    }
}

internal sealed class NativeTheoryAttribute : TheoryAttribute
{
    public NativeTheoryAttribute() => Skip = new NativeFactAttribute().Skip;
}
