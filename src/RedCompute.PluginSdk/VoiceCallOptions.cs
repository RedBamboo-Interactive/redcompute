namespace RedCompute.PluginSdk;

/// <summary>A TTS engine that explicitly supports signed, cancellable live speech calls.</summary>
public interface ILiveSpeechSynthesis
{
    bool LiveSpeechConfigured { get; }
    Task<HttpResponseMessage> OpenLiveSpeechAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken ct);
}

public interface IVoicePipelineOptions
{
    string SpeechToTextProvider { get; }
    string DefaultSpeechProvider { get; }
    string? DefaultListeningLanguage => null;
    bool AllowsSpeechProvider(string provider);
    Task SetNextVoiceAsync(string providerSessionId, string voice, CancellationToken ct);
    Task SetCallSettingsAsync(string providerSessionId, VoiceCallSettingsUpdate update, CancellationToken ct)
        => throw new NotSupportedException();
}

/// <summary>Null leaves a field unchanged. An empty language restores the provider default.</summary>
public sealed record VoiceCallSettingsUpdate(string? Voice, string? ListeningLanguage, string? ReplyLanguage, string? AvatarMode)
{
    public bool IsValid =>
        (Voice is null || VoiceId.IsValid(Voice))
        && (ListeningLanguage is null or "" || VoiceSessionLanguages.CanListen(ListeningLanguage))
        && (ReplyLanguage is null or "" || VoiceSessionLanguages.ReplyName(ReplyLanguage) is not null)
        && (AvatarMode is null || IsAvatarMode(AvatarMode));

    public static bool IsAvatarMode(string? value) => value is "portrait" or "liveportrait" or "locavatar";
}

public static class VoiceId
{
    public static bool IsValid(string? value) => value is { Length: > 0 and <= 160 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');
}
