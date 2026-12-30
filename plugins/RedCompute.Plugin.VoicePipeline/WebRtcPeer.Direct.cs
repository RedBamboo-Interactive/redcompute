using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RedCompute.Plugin.VoicePipeline;

/// <summary>
/// Direct calls: the browser runs on this PC. Chromium reaches a peer on 127.0.0.1. Firefox leaves its loopback
/// addresses out and never pairs them with another one, so for Firefox the peer binds the PC's own address that
/// Firefox offered. That traffic never leaves the PC, and any other computer is refused (<see cref="ConfirmBrowser"/>).
/// </summary>
internal sealed unsafe partial class WebRtcPeer
{
    private IPAddress _directAddress = IPAddress.Loopback;
    private volatile bool _sameComputer;

    /// <summary>
    /// The address to bind, and the offer with only the candidates a socket on it can reach. libjuice keeps the first
    /// 30 remote candidates and then has no room for the browser's real one; a PC with many interfaces offers hundreds.
    /// </summary>
    internal static (IPAddress Bind, string Offer) DirectPath(
        string offer, Func<IReadOnlyCollection<IPAddress>> ownAddresses, Func<IPAddress?> defaultAddress)
    {
        var lines = offer.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var bind = lines.Any(line => line.StartsWith("o=mozilla", StringComparison.Ordinal))
            ? FirefoxAddress(lines, ownAddresses(), defaultAddress())
            : IPAddress.Loopback;
        return (bind, string.Join("\r\n", lines.Where(line =>
            !IsCandidate(line) || bind.Equals(ReadUdpCandidate(line, out _)?.Address))));
    }

    private static IPAddress FirefoxAddress(
        string[] lines, IReadOnlyCollection<IPAddress> ownAddresses, IPAddress? defaultAddress)
    {
        var candidates = lines.Where(IsCandidate).ToList();
        var offered = candidates.Select(line => ReadUdpCandidate(line, out _)?.Address).OfType<IPAddress>().Distinct().ToList();
        if (offered.Contains(IPAddress.Loopback)) return IPAddress.Loopback; // media.peerconnection.ice.loopback
        var mine = offered.Where(ownAddresses.Contains).ToList();
        if (defaultAddress is not null && mine.Contains(defaultAddress)) return defaultAddress;
        // Without microphone capture Firefox uses the default route only, and hides it behind an mDNS name.
        var hidden = candidates.Any(line => line.Contains(".local ", StringComparison.OrdinalIgnoreCase));
        return mine.OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault()
            ?? (hidden ? defaultAddress : null)
            ?? throw new ArgumentException(
                "Firefox has no network address on this PC to call from. Connect the PC to a network, then call again.");
    }

    private static bool IsCandidate(string line) => line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase);

    private static HashSet<IPAddress> OwnAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(network => network.OperationalStatus == OperationalStatus.Up)
        .SelectMany(network => network.GetIPProperties().UnicastAddresses)
        .Select(unicast => unicast.Address)
        .ToHashSet();

    /// <summary>The address of the default IPv4 route, or null. Connecting a UDP socket sends nothing.</summary>
    private static IPAddress? DefaultAddress()
    {
        try
        {
            using var probe = new UdpClient(AddressFamily.InterNetwork);
            probe.Connect("192.0.2.1", 9); // TEST-NET-1, RFC 5737
            return (probe.Client.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException) { return null; }
    }

    /// <summary>Whether media may flow on the selected pair: this PC for a direct call, the offered relay for a relayed one.</summary>
    private bool ConfirmBrowser()
    {
        if (_settings.RelayIceServer is not null) return ConfirmBrowserRelay();
        return _sameComputer = IPAddress.IsLoopback(_directAddress)
            || ReadUdpCandidate(SelectedRemoteCandidate(), out _)?.Address is { } browser
                && (browser.Equals(_directAddress) || OwnAddresses().Contains(browser));
    }
}
