namespace RedCompute.PluginSdk;

/// <summary>A cloud TTS engine that explicitly supports signed, cancellable live speech calls.</summary>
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
}

public static class VoiceId
{
    public static bool IsValid(string? value) => value is { Length: > 0 and <= 160 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');
}
