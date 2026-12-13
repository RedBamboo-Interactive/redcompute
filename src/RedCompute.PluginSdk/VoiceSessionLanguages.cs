namespace RedCompute.PluginSdk;

public static class VoiceSessionLanguages
{
    public static string? ReplyName(string? code) => code?.ToLowerInvariant() switch
    {
        "en" => "English",
        "fr" => "French",
        "de" => "German",
        "es" => "Spanish",
        "it" => "Italian",
        "zh" => "Chinese",
        "ja" => "Japanese",
        "ko" => "Korean",
        _ => null,
    };

    public static bool CanListen(string? code) =>
        string.Equals(code, "auto", StringComparison.OrdinalIgnoreCase) || ReplyName(code) is not null;
}
