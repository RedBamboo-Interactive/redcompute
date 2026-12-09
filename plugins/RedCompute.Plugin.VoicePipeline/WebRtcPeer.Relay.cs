using System.Runtime.InteropServices;
using System.Text;
using RedCompute.Plugin.VoicePipeline.Interop;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

internal sealed unsafe partial class WebRtcPeer
{
    private bool MediaAllowed => _settings.RelayIceServer is null || (_relaySelected && !_failedRaised);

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

    private bool ConfirmRelayPair()
    {
        const int size = 1024;
        byte* local = stackalloc byte[size];
        byte* remote = stackalloc byte[size];
        _relaySelected = Rtc.rtcGetSelectedCandidatePair(_pc, local, size, remote, size) > 0
            && IsRelayCandidate(Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(local)))
            && IsRelayCandidate(Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(remote)));
        return _relaySelected;
    }

    internal static string RelayOnlySdp(string sdp, bool offer)
    {
        var lines = sdp.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var relayCount = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsRelayCandidate(lines[i])) relayCount++;
            else lines[i] = "";
        }
        if (relayCount == 0)
        {
            if (offer) throw new ArgumentException("A relay call requires a TURN candidate in the offer");
            throw new VoiceRelayCandidateException();
        }
        return string.Join("\r\n", lines.Where(line => line.Length > 0)) + "\r\n";
    }

    private static bool IsRelayCandidate(string candidate)
    {
        var parts = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 8 && parts[2].Equals("UDP", StringComparison.OrdinalIgnoreCase)
            && parts[6] == "typ" && parts[7] == "relay";
    }
}
