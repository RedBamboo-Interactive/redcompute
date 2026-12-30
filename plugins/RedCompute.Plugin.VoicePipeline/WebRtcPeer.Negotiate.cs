using System.Net.Sockets;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.VoicePipeline;

// The asynchronous part (outside the unsafe context): the negotiation of the SDP.
internal sealed partial class WebRtcPeer
{
    public async Task<string> NegotiateAsync(string offerSdp, CancellationToken ct)
    {
        bool relayOnly = _settings.RelayIceServer is not null;
        if (relayOnly) offerSdp = RelayOnlySdp(offerSdp, offer: true, _offeredBrowserRelays);
        else (_directAddress, offerSdp) = DirectPath(offerSdp, OwnAddresses, DefaultAddress);
        CreateAndApplyOffer(offerSdp);
        try { await WaitAsync(_gathered.Task, TimeSpan.FromSeconds(10), "ICE gathering took too long", ct).ConfigureAwait(false); }
        catch (TimeoutException) when (relayOnly) { throw new VoiceRelayCandidateException(); }
        try { await WaitAsync(_trackReady.Task, TimeSpan.FromSeconds(3), "no Opus audio track", ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw new ArgumentException("the SDP offer has no Opus audio track", nameof(offerSdp)); }
        var answer = ReadAnswer();
        if (relayOnly)
        {
            answer = RelayOnlySdp(answer, offer: false);
            _hasRelayAnswer = true;
            return answer;
        }
        try
        {
            var (withTcp, relay) = LocalIceTcpRelay.AddCandidate(answer, _log);
            _iceTcp = relay;
            if (Disposed)
            {
                Interlocked.Exchange(ref _iceTcp, null)?.Dispose();
                throw new ObjectDisposedException(nameof(WebRtcPeer));
            }
            return withTcp;
        }
        catch (SocketException ex)
        {
            // An unavailable TCP port must not prevent existing UDP clients from connecting.
            _log($"[voice-pipeline] localhost ICE-TCP candidate unavailable ({ex.SocketErrorCode})");
            return answer;
        }
    }

    private static async Task WaitAsync(Task task, TimeSpan timeout, string message, CancellationToken ct)
    {
        var delay = Task.Delay(timeout, ct);
        if (await Task.WhenAny(task, delay).ConfigureAwait(false) != task)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException(message);
        }
        await task.ConfigureAwait(false);
    }
}
