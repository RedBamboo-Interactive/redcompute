using System.Globalization;
using System.Text.RegularExpressions;
using RedCompute.PluginSdk;

namespace RedCompute.Plugin.Codex;

/// <summary>What is known of Codex's prompt cache, which its app-server says nothing about.</summary>
internal static partial class CodexPromptCache
{
    /// <summary>
    /// OpenAI documents that a cached prefix of GPT-5.6 and later lives at least 30 minutes after its last use. The
    /// app-server cannot ask for the 12-hour option (it always sends no prompt_cache_ttl), so this is the one lifetime
    /// used: published as guaranteedSeconds, and what a refresh is timed by.
    /// </summary>
    internal const int GuaranteedSeconds = 1800;

    /// <summary>
    /// Refreshed about 25 minutes after the last use, until 50 minutes after the last real request, so twice. Two weeks
    /// of sessions, replayed on 2026-12-27, gained about $26 this way and next to nothing at 3 hours. A cache write
    /// costs 1.25 times the input price (OpenAI's model pages, GPT-5.6 and later).
    /// </summary>
    internal static readonly PromptCacheKeepWarmPolicy KeepWarmPolicy = new(RefreshBefore: TimeSpan.FromMinutes(5),
        StopAfter: TimeSpan.FromMinutes(50), WriteMultiplier: 1.25, ChanceLost);

    /// <summary>
    /// The chance that a Codex cache nobody touched is gone after <paramref name="gap"/>: it often outlives its 30
    /// minutes, so a refresh saved only this share. Measured on the two weeks of real Codex requests to 2026-12-27:
    /// still cached after 30-45 min 66%, 45-60 min 40%, 60-90 min about 36-38%, later about 25%.
    /// </summary>
    internal static double ChanceLost(TimeSpan gap) => gap.TotalMinutes switch
    {
        <= 30 => 0,
        <= 45 => 0.34,
        <= 60 => 0.60,
        <= 90 => 0.62,
        _ => 0.75,
    };

    /// <summary><see cref="GuaranteedSeconds"/> for GPT-5.6 and later; null for any other or an unknown model.</summary>
    internal static int? GuaranteedSecondsFor(string? model)
    {
        if (model is null || GptVersion().Match(model) is not { Success: true } match) return null;
        var major = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minor = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        return major > 5 || major == 5 && minor >= 6 ? GuaranteedSeconds : null;
    }

    [GeneratedRegex(@"^gpt-(\d{1,3})(?:\.(\d{1,3}))?(?![\w.])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GptVersion();
}
