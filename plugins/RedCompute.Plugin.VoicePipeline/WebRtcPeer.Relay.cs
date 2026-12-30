using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using RedCompute.Plugin.VoicePipeline.Interop;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

internal sealed unsafe partial class WebRtcPeer
{
    private readonly HashSet<IPEndPoint> _offeredBrowserRelays = [];
    private volatile bool _hasRelayAnswer;
    private volatile bool _browserRelaySelected;

    private bool MediaAllowed => _settings.RelayIceServer is null
        ? _sameComputer
        : _hasRelayAnswer && _browserRelaySelected && !_failedRaised;

    private string PairRequired => _settings.RelayIceServer is null ? "local_pair_required" : "relay_pair_required";

    private static int CreateRelayPeer(ref Rtc.RtcConfiguration config, VoiceIceServer relay)
    {
        // libdatachannel copies the const char** synchronously and decodes URL userinfo.
        // Production URLs are Cloudflare-allowlisted before reaching this server-only path.
        var url = relay.Urls.Single();
        if (!url.StartsWith("turn:", StringComparison.Ordinal) || !url.EndsWith("?transport=udp", StringComparison.Ordinal))
            throw new InvalidOperationException("The native voice peer requires a UDP TURN server");
        var uri = $"turn:{Uri.EscapeDataString(relay.Username)}:{Uri.EscapeDataString(relay.Credential)}@{url[5..]}";
        var server = Marshal.StringToCoTaskMemUTF8(uri);
        try
        {
            config.iceServers = (IntPtr)(&server);
            config.iceServersCount = 1;
            return Rtc.rtcCreatePeerConnection(ref config);
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUTF8(server);
            config.iceServers = IntPtr.Zero;
            config.iceServersCount = 0;
        }
    }

    private bool ConfirmBrowserRelay()
    {
        // libdatachannel's relay policy filters SDP. libjuice may still reach the browser's
        // TURN allocation directly from its native socket, so check the browser endpoint.
        return _browserRelaySelected = IsAdmittedBrowserRelay(SelectedRemoteCandidate(), _offeredBrowserRelays);
    }

    /// <summary>The browser's end of the selected pair, or an empty string.</summary>
    private string SelectedRemoteCandidate()
    {
        const int size = 1024;
        byte* local = stackalloc byte[size];
        byte* remote = stackalloc byte[size];
        return Rtc.rtcGetSelectedCandidatePair(_pc, local, size, remote, size) > 0
            ? Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(remote)) : "";
    }

    internal static bool IsAdmittedBrowserRelay(string candidate, IReadOnlySet<IPEndPoint> offeredRelays)
        => ReadUdpCandidate(candidate, out var type) is { } endpoint
            && type is "relay" or "prflx" && offeredRelays.Contains(endpoint);

    internal static string RelayOnlySdp(string sdp, bool offer, HashSet<IPEndPoint>? offeredRelays = null)
    {
        var lines = sdp.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var relayCount = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase)) continue;
            if (ReadUdpCandidate(lines[i], out var type) is { } endpoint && type == "relay")
            {
                offeredRelays?.Add(endpoint);
                relayCount++;
            }
            else lines[i] = "";
        }
        if (relayCount == 0)
        {
            if (offer) throw new ArgumentException("A relay call requires a TURN candidate in the offer");
            throw new VoiceRelayCandidateException();
        }
        return string.Join("\r\n", lines.Where(line => line.Length > 0)) + "\r\n";
    }

    private static IPEndPoint? ReadUdpCandidate(string candidate, out string? type)
    {
        type = null;
        var parts = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 8 || parts[1] != "1"
            || !parts[2].Equals("UDP", StringComparison.OrdinalIgnoreCase)
            || parts[6] != "typ" || !IPAddress.TryParse(parts[4], out var address)
            || !ushort.TryParse(parts[5], out var port) || port == 0)
            return null;
        type = parts[7];
        return new(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, port);
    }
}
