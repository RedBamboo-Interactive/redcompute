using System.Net.WebSockets;
using RedCompute.Core.Jobs;

namespace RedCompute.PluginSdk;

public sealed record VoiceHistoryMessage(string Role, string Content);

public sealed record VoiceSessionCreateRequest(
    string SessionId,
    string OfferSdp,
    string Model,
    string Voice,
    string Instructions,
    JobProvenance Provenance,
    IReadOnlyList<VoiceHistoryMessage>? InitialHistory = null)
{
    /// <summary>
    /// What lets the provider call <see cref="IVoiceCapabilityCalls"/> for this session and no other. Set by RedCompute
    /// before the provider is asked to create the session; null when it has none to give.
    /// </summary>
    public VoiceCallAuthorization? CallAuthorization { get; init; }
    public string? ListeningLanguage { get; init; }
    public string? ReplyLanguage { get; init; }
    public string? AvatarMode { get; init; }
    public string? TalkPersona { get; init; }
    public string? TalkMood { get; init; }
    /// <summary>When the last turn of <see cref="InitialHistory"/> happened; null when unknown or there is no history.</summary>
    public DateTimeOffset? TalkHistoryEndedAt { get; init; }
    public IReadOnlyList<VoiceHistoryMessage>? TalkContinuity { get; init; }
    public bool AcceptsExactTurnResults { get; init; }
    public bool ParallelConversation { get; init; }
    public VoiceIceServer? RelayIceServer { get; init; }
    public string? RoomAgentName { get; init; }
}

public sealed record VoiceSessionCreateResult(
    string ProviderSessionId,
    string AnswerSdp);

public sealed record VoiceProviderSpeaker(string Key, string Name, string? AvatarUrl = null);

public sealed record VoiceProviderEvent(
    string Type,
    string? EventId = null,
    string? Delta = null,
    long? StartMs = null,
    long? EndMs = null,
    string? DelegationId = null,
    long? OffsetMs = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? ClientEventId = null)
{
    // Providers with explicit playback ownership use these fields on committed transcript events.
    public string? UtteranceId { get; init; }
    public string? SpeechId { get; init; }
    public string? UpdateId { get; init; }
    public bool TranscriptFinal { get; init; }
    public string? TranscriptReason { get; init; }
    public VoiceEmotion? Emotion { get; init; }
    public VoiceProviderSpeaker? Speaker { get; init; }
}

/// <summary>
/// What the discussion reports of delegated work. <c>commentary</c> is its answer and <c>failed</c> its failure: both
/// complete it. <c>spoken</c> is what the agent says before it is finished: said at once, in order, and the work goes on;
/// the answer that follows never repeats it.
/// </summary>
public sealed record VoiceDelegationUpdate(
    string EventId,
    string Kind,
    string Content);

/// <summary>
/// Unsolicited backend content for an open voice session, not tied to a delegation.
/// <see cref="VoiceBackendUpdateModes.Speak"/> asks the voice model to convey it aloud;
/// <see cref="VoiceBackendUpdateModes.Context"/> only adds it to the conversation;
/// <see cref="VoiceBackendUpdateModes.Activity"/> reports what the backend is doing now, which is neither a
/// verified fact nor something to read aloud.
/// </summary>
public sealed record VoiceBackendUpdate(
    string EventId,
    string UpdateId,
    string Mode,
    string Content);

public static class VoiceBackendUpdateModes
{
    public const string Speak = "speak";
    public const string Context = "context";
    public const string Activity = "activity";
    /// <summary>A tentative note for the fast layer: context it may weave in, never spoken verbatim by itself.</summary>
    public const string Hint = "hint";

    public static bool IsKnown(string? mode) => mode is Speak or Context or Activity or Hint;
}

/// <summary>
/// Provider-neutral low-latency voice transport. Implementations own only their
/// external protocol and credentials. Leaf lifecycle, transcript projection and
/// delegated work stay in RedCompute/Nova.
/// </summary>
public interface IVoiceSessionProvider
{
    string VoiceProviderId { get; }
    string DefaultModel { get; }
    string DefaultVoice { get; }
    VoiceInferenceTarget? InferenceTarget => null;
    Task<VoiceSessionCreateResult> CreateVoiceSessionAsync(
        VoiceSessionCreateRequest request,
        Func<VoiceProviderEvent, Task> onEvent,
        CancellationToken ct);
    Task SendDelegationUpdateAsync(
        string providerSessionId,
        string delegationId,
        VoiceDelegationUpdate update,
        CancellationToken ct);
    Task CloseVoiceSessionAsync(string providerSessionId, CancellationToken ct);

    /// <summary>
    /// Whether <see cref="SendBackendUpdateAsync"/> is implemented. Providers that
    /// predate unsolicited backend updates keep the default and report unsupported.
    /// </summary>
    bool SupportsBackendUpdates => false;

    /// <summary>Whether this provider emits a delegation cancellation when a turn is interrupted.</summary>
    bool SupportsDelegationCancellation => false;

    /// <summary>Whether this provider's delegates use the host's exact queue-turn result contract.</summary>
    bool SupportsExactTurnResults => false;

    /// <summary>
    /// Delivers one unsolicited backend update. The core decides timing: it never calls
    /// this for a spoken update while the user or the voice model is speaking.
    /// </summary>
    Task SendBackendUpdateAsync(string providerSessionId, VoiceBackendUpdate update,
        CancellationToken ct)
        => throw new NotSupportedException($"{VoiceProviderId} does not accept backend updates");
}

/// <summary>A provider with a server-to-server room media connection bound to an existing call.</summary>
public interface IVoiceRoomSessionProvider : IVoiceSessionProvider
{
    Task<bool> RunRoomMediaAsync(string providerSessionId, WebSocket socket, CancellationToken ct);
}
