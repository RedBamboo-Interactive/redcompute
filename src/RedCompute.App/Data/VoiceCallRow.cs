namespace RedCompute.App.Data;

/// <summary>
/// The durable, content-free record of one Leaf Voice call (<c>VoiceCalls</c>): who it was for, which
/// provider carried it, when it was admitted, connected and ended, and why it ended. Never SDP,
/// instructions, history, transcripts, voice prompts or any token. <see cref="UserId"/> is the
/// provenance beneficiary, used only to scope reads; <see cref="LastActivityAt"/> is what a call left
/// open by a previous process is closed at.
/// </summary>
internal sealed class VoiceCallRow
{
    public string Id { get; set; } = "";
    public string? UserId { get; set; }
    public string Provider { get; set; } = "";
    public string? Model { get; set; }
    public bool IsRoom { get; set; }
    public string? DiscussionId { get; set; }
    public string? OriginApp { get; set; }
    public string Status { get; set; } = VoiceCallStatuses.Connecting;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ConnectedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public DateTimeOffset LastActivityAt { get; set; }
    public string? EndReason { get; set; }
    public string? ErrorCode { get; set; }
    public int DelegationCount { get; set; }

    public VoiceCallRow Copy() => (VoiceCallRow)MemberwiseClone();
}

internal static class VoiceCallStatuses
{
    public const string Connecting = "connecting";
    public const string Active = "active";
    public const string Closed = "closed";
    public const string Failed = "failed";

    public static bool IsTerminal(string status) => status is Closed or Failed;
}

/// <summary>Why a call ended. Reasons the coordinator decides; a provider's own error code goes in errorCode.</summary>
internal static class VoiceCallEndReasons
{
    /// <summary>The client (Nova, the device) asked to close it: <c>POST /voice-session/sessions/{id}/close</c>.</summary>
    public const string ClientClose = "client_close";
    /// <summary>The provider ended it without being asked: the peer hung up or its connection dropped.</summary>
    public const string PeerClosed = "peer_closed";
    /// <summary>The provider ended it after reporting an error.</summary>
    public const string ProviderError = "provider_error";
    /// <summary>Nobody spoke and nothing arrived. An active call has no maximum duration.</summary>
    public const string IdleTimeout = "idle_timeout";
    /// <summary>The provider could not create it; nothing was ever connected.</summary>
    public const string AdmissionFailed = "admission_failed";
    /// <summary>The admission request was abandoned before the provider answered.</summary>
    public const string AdmissionCancelled = "admission_cancelled";
    /// <summary>The session watchdog failed and closed it to be safe.</summary>
    public const string WatchdogFailed = "watchdog_failed";
    /// <summary>RedCompute closed it while shutting down.</summary>
    public const string HostShutdown = "host_shutdown";
    /// <summary>A previous RedCompute process ended without closing it; closed at its last known activity.</summary>
    public const string HostRestart = "host_restart";
}
