using System.Text.RegularExpressions;

namespace RedCompute.Core.Sessions;

/// <summary>
/// The provider failed a request inside the running turn and is waiting to try it again on its own.
/// Live session state, like <see cref="UnifiedSessionInfo.WorkState"/>: overlaid on the session read and
/// carried by every <c>session.updated</c>, never persisted and never a transcript row. It clears on the
/// next model output, when the turn ends, on interrupt and on stop. A retry that runs out ends the turn
/// through the ordinary terminal failure path; this never becomes a turn outcome.
/// </summary>
/// <remarks>
/// 2026-12-12: OpenAI throttled gpt-6.2-sol for over an hour. Codex answered each 429 or "Selected model
/// is at capacity" by sleeping up to ten minutes and retrying, five times, and reported every retry as an
/// app-server <c>error</c> with <c>willRetry: true</c>. RedCompute dropped those, so Nova and Code showed
/// a bare "Responding..." for up to 45 minutes with no reason.
/// </remarks>
public sealed record SessionProviderRetry
{
    /// <summary><see cref="SessionProviderRetryReasons"/>.</summary>
    public required string Reason { get; init; }
    /// <summary>The retry the provider is waiting to make (1-based), when it says.</summary>
    public int? Attempt { get; init; }
    /// <summary>How many retries the provider makes before it gives up, when it says.</summary>
    public int? MaxAttempts { get; init; }
    /// <summary>The upstream HTTP status of the failed request, when known.</summary>
    public int? HttpStatus { get; init; }
    /// <summary>How long the provider waits before this retry, when known.</summary>
    public double? DelaySeconds { get; init; }
    /// <summary>When the provider makes this retry (<see cref="ObservedAt"/> + delay), when known.</summary>
    public DateTimeOffset? RetryAt { get; init; }
    /// <summary>When RedCompute learned of this retry.</summary>
    public required DateTimeOffset ObservedAt { get; init; }
    /// <summary>The provider's own reason, clipped and free of raw JSON; null when it gave none.</summary>
    public string? Message { get; init; }
    /// <summary>The model the turn runs on, so the status can name it.</summary>
    public string? Model { get; init; }
    /// <summary>The service the provider was calling (OpenAI, Anthropic), when the provider knows it.</summary>
    public string? Service { get; init; }
    /// <summary>The provider's native turn id, when it has one.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ProviderTurnId { get; init; }
}

/// <summary>The reason classes of <see cref="SessionProviderRetry.Reason"/>.</summary>
public static partial class SessionProviderRetryReasons
{
    /// <summary>The provider refused the request for its rate limit (HTTP 429).</summary>
    public const string RateLimited = "rate_limited";
    /// <summary>The model or service is overloaded or at capacity (503, 529, "at capacity").</summary>
    public const string AtCapacity = "at_capacity";
    /// <summary>The request never got an answer: network, connection or stream failure, or a 5xx.</summary>
    public const string Transport = "transport";
    public const string Other = "other";

    /// <summary>
    /// Classifies a retry from its HTTP status, a provider-native error kind and its text, in that order:
    /// a status the provider reported outranks words that happen to appear in a message.
    /// </summary>
    public static string Classify(int? httpStatus, string? nativeKind, string? text)
    {
        switch (httpStatus)
        {
            case 429: return RateLimited;
            case 503 or 529: return AtCapacity;
            case 408 or >= 500 and < 600: return Transport;
        }
        switch (nativeKind)
        {
            case "rateLimitExceeded" or "rate_limit" or "rate_limit_error": return RateLimited;
            case "serverOverloaded" or "policyCapacityUnavailable" or "flexUnavailable"
                or "overloaded" or "overloaded_error": return AtCapacity;
            case "internalServerError" or "server_error" or "api_error": return Transport;
        }
        if (string.IsNullOrWhiteSpace(text)) return Other;
        if (RateLimitedText().IsMatch(text)) return RateLimited;
        if (AtCapacityText().IsMatch(text)) return AtCapacity;
        if (TransportText().IsMatch(text)) return Transport;
        return Other;
    }

    /// <summary>
    /// A provider's retry text as something safe to show: trimmed, clipped, and never a raw JSON body,
    /// which can carry request ids and account details nobody needs on a status line.
    /// </summary>
    public static string? SafeMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('[')) return null;
        var brace = trimmed.IndexOf('{');
        if (brace > 0) trimmed = trimmed[..brace].TrimEnd(' ', ':', ',', '-');
        if (trimmed.Length == 0) return null;
        return trimmed.Length <= 240 ? trimmed : trimmed[..237] + "...";
    }

    [GeneratedRegex(@"\b429\b|too many requests|rate[ _-]?limit", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RateLimitedText();

    [GeneratedRegex(@"at capacity|overloaded|\b(?:503|529)\b|service unavailable|capacity (?:is )?unavailable",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AtCapacityText();

    [GeneratedRegex(@"\b(ENOTFOUND|EAI_AGAIN|ECONNREFUSED|ECONNRESET|ECONNABORTED|ETIMEDOUT|ENETUNREACH|ENETDOWN|EHOSTUNREACH)\b|network|connection|stream disconnected|timed? ?out|\b50[0-9]\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransportText();
}
