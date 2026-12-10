namespace RedCompute.PluginSdk;

/// <summary>Server-side transport preparation, independent of voice admission.</summary>
public interface IVoiceRelayProvider
{
    bool RelayAvailable { get; }
    Task<VoiceRelayCredentials> MintRelayCredentialsAsync(CancellationToken ct);
    Task<VoiceRelayCredentials> MintRelayCredentialsAsync(bool supportsAlternateTurnPorts, CancellationToken ct)
        => MintRelayCredentialsAsync(ct);
}

public sealed class VoiceIceServer(IReadOnlyList<string> urls, string username, string credential)
{
    public IReadOnlyList<string> Urls { get; } = urls;
    public string Username { get; } = username;
    public string Credential { get; } = credential;
}

public sealed class VoiceRelayCredentials(VoiceIceServer browser, VoiceIceServer native, DateTimeOffset expiresAt)
{
    public VoiceIceServer Browser { get; } = browser;
    public VoiceIceServer Native { get; } = native;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
}

public sealed class VoiceRelayCandidateException()
    : Exception("The native voice peer could not gather a TURN relay candidate");
