namespace RedCompute.PluginSdk;

/// <summary>Stable codes of an ephemeral call that did not succeed. They carry no text from the call.</summary>
public static class EphemeralErrorCodes
{
    /// <summary>Only <c>stt</c> and <c>tts</c> may be called ephemerally.</summary>
    public const string CapabilityNotAllowed = "capability_not_allowed";
    /// <summary>No authorization of an open voice session: missing, not issued by RedCompute, or of a session that is over.</summary>
    public const string SessionNotAuthorized = "session_not_authorized";
    /// <summary>The named provider does not exist on this node. An ephemeral call never falls back to another one.</summary>
    public const string ProviderNotFound = "provider_not_found";
    public const string ProviderNotRunning = "provider_not_running";
    /// <summary>Only local proxy providers or explicitly supported live speech engines can be called ephemerally.</summary>
    public const string ProviderNotSupported = "provider_not_supported";
    public const string ValidationFailed = "validation_failed";
    public const string PrepareFailed = "prepare_failed";
    /// <summary>The backend answered with an error status.</summary>
    public const string BackendError = "backend_error";
    public const string BackendUnavailable = "backend_unavailable";
    /// <summary>The caller or the voice session ended the call.</summary>
    public const string Cancelled = "cancelled";
    /// <summary>The session's aggregate trace could not be created, so nothing ran.</summary>
    public const string TraceUnavailable = "trace_unavailable";
    public const string InternalError = "internal_error";
}

/// <summary>What an ephemeral call measured. Numbers only.</summary>
/// <param name="Duration">From the call to its last byte (or its failure).</param>
/// <param name="FirstByte">From the call to the first byte of the answer, when there was one.</param>
/// <param name="InputBytes">Size of the request body sent to the backend.</param>
/// <param name="OutputBytes">Size of the answer read.</param>
public sealed record EphemeralMetrics(TimeSpan Duration, TimeSpan? FirstByte, long InputBytes, long OutputBytes);

/// <summary>
/// The right of one open voice session to make ephemeral calls. RedCompute creates it with the session and hands it to
/// the voice provider in <see cref="VoiceSessionCreateRequest.CallAuthorization"/>; it cannot be built by a plugin
/// (only RedCompute has a subclass it recognizes), cannot be reused once its session is over, and gives nothing else.
/// </summary>
public abstract class VoiceCallAuthorization
{
    /// <summary>Not for plugins: only RedCompute's own subclass is accepted.</summary>
    protected internal VoiceCallAuthorization() { }
}

/// <summary>One explicitly configured stateless model target for an open voice call.</summary>
public sealed record VoiceInferenceTarget(string Provider, string Model, string? Effort);

public enum VoiceEmotion
{
    Neutral,
    Excited,
    Happy,
    Sad,
    Angry,
    Sarcastic,
    Curious,
    Confident,
    Chuckles,
    Laughs,
    Sighs,
    Exhales,
    ClearsThroat,
    Gasps,
}

public static class VoiceReactionTags
{
    public static string? ReactionTag(this VoiceEmotion cue) => cue switch
    {
        VoiceEmotion.Chuckles => "chuckles",
        VoiceEmotion.Laughs => "laughs",
        VoiceEmotion.Sighs => "sighs",
        VoiceEmotion.Exhales => "exhales",
        VoiceEmotion.ClearsThroat => "clears throat",
        VoiceEmotion.Gasps => "gasps",
        _ => null,
    };
}

/// <summary>A verified routing decision. Null speech delegates the utterance to the discussion.</summary>
public sealed record VoiceConversationDecision(string? Speech)
{
    /// <summary>Optional speech for the call while the canonical discussion works on the delegation.</summary>
    public string? Acknowledgment { get; init; }
    public VoiceEmotion Emotion { get; init; }

    /// <summary>
    /// The voice keeps listening: no speech and no delegation. For a turn it marks an aside, an unfinished
    /// thought or words addressed to someone else; for a delivery it leaves the written result in the discussion.
    /// </summary>
    public bool Listen { get; init; }

    /// <summary>
    /// Set instead of a decision when the model produced none: why (<c>empty</c>, <c>unparseable</c>, <c>invalid_format</c>,
    /// <c>schema_invalid</c>, <c>cancelled</c>, <c>timeout</c>, <c>provider_error</c> ...). Never content. The reader treats
    /// such an answer as no decision at all.
    /// </summary>
    public string? Unavailable { get; init; }

    /// <summary>Length of the raw model output when <see cref="Unavailable"/> is set (never its text).</summary>
    public int RawLength { get; init; }

    public static VoiceConversationDecision NoDecision(string reason, int rawLength = 0)
        => new((string?)null) { Unavailable = reason, RawLength = rawLength };
}

/// <summary>Markers the voice pipeline puts into its own prompts so the model call can adapt its output rules.</summary>
public static class VoiceCallPrompts
{
    /// <summary>Present in the speaking prompt of a multi-party room call, absent from a one-to-one call.</summary>
    public const string RoomCallMarker = "This is a room call with several people.";
}

/// <summary>
/// One call of <c>stt</c> or <c>tts</c> made on behalf of an open voice session. It leaves no content behind:
/// no job input or result, no output file, no content log, no raw error text. Only measures and error codes are kept,
/// in one aggregate trace per session and capability.
/// </summary>
public sealed class EphemeralInvocation
{
    /// <summary><c>stt</c> or <c>tts</c>.</summary>
    public required string CapabilitySlug { get; init; }

    /// <summary>The provider, named exactly. There is no default and no fallback.</summary>
    public required string ProviderName { get; init; }

    /// <summary>The session's authorization, as it was given in <see cref="VoiceSessionCreateRequest.CallAuthorization"/>.</summary>
    public required VoiceCallAuthorization Authorization { get; init; }

    /// <summary>The provider's input, as for <c>/{slug}/generate</c>. For a streamed <c>tts</c> call it sets <c>stream</c>.</summary>
    public required IReadOnlyDictionary<string, object?> Parameters { get; init; }
}

public sealed class EphemeralResult
{
    public bool Success => ErrorCode is null;
    public string? ErrorCode { get; init; }
    public string? ContentType { get; init; }
    public byte[] Data { get; init; } = [];
    public EphemeralMetrics? Metrics { get; init; }
}

/// <summary>
/// The answer of a streamed call: <see cref="Body"/> yields bytes as the backend produces them, so the first block can
/// be played before the synthesis ends. The caller reads it and disposes it; disposing before the end cuts the call
/// (a barge-in), which is counted as cancelled. The voice session ending cuts it too.
/// </summary>
public sealed class EphemeralStream : IAsyncDisposable
{
    public string? ErrorCode { get; init; }
    public bool Success => ErrorCode is null;
    public string? ContentType { get; init; }
    public Stream Body { get; init; } = Stream.Null;

    public ValueTask DisposeAsync() => Body.DisposeAsync();
}

/// <summary>
/// What a voice session provider may ask of the capabilities: speech to text and text to speech, for its own open
/// session, without leaving the text or the audio in jobs, files or logs. Injected through the provider services and
/// used when a call is made, not when the plugin is built.
/// </summary>
public interface IVoiceConversationModel : IAsyncDisposable
{
    Task<VoiceConversationDecision?> DecideAsync(string system, IReadOnlyList<VoiceHistoryMessage> messages,
        CancellationToken ct);

    Task<VoiceConversationDecision?> ComposeDeliveryAsync(string system, IReadOnlyList<VoiceHistoryMessage> messages,
        CancellationToken ct)
        => DecideAsync(system, messages, ct);
}

public interface IVoiceCapabilityCalls
{
    /// <summary>An ephemeral call whose whole answer is returned in memory.</summary>
    Task<EphemeralResult> InvokeEphemeralAsync(EphemeralInvocation invocation, CancellationToken ct);

    /// <summary>An ephemeral call whose answer is read as the backend produces it.</summary>
    Task<EphemeralStream> InvokeEphemeralStreamAsync(EphemeralInvocation invocation, CancellationToken ct);

    /// <summary>Warm the configured reusable model for this authorized call, if supported.</summary>
    Task<IVoiceConversationModel?> OpenVoiceConversationAsync(VoiceCallAuthorization authorization, CancellationToken ct)
        => Task.FromResult<IVoiceConversationModel?>(null);

    /// <summary>Run the call's pinned tool-free model in memory, using bounded context from its voice provider.</summary>
    Task<VoiceConversationDecision?> DecideVoiceTurnAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
        => Task.FromResult<VoiceConversationDecision?>(null);

    /// <summary>Render a verified written answer through the same authorized tool-free model.</summary>
    Task<VoiceConversationDecision?> ComposeVoiceDeliveryAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
        => DecideVoiceTurnAsync(authorization, system, messages, ct);

    /// <summary>Classify committed speech for work without applying spoken reply instructions.</summary>
    Task<VoiceConversationDecision?> ClassifyVoiceWorkAsync(VoiceCallAuthorization authorization, string system,
        IReadOnlyList<VoiceHistoryMessage> messages, CancellationToken ct)
        => ComposeVoiceDeliveryAsync(authorization, system, messages, ct);
}
