using System.Text.Json.Serialization;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;

namespace RedCompute.PluginSdk;

/// <summary>
/// Optional contract for a provider whose sessions leave a prompt cache that a throwaway fork can read
/// again before it expires. The provider owns the setting, the cache lifetime and the fork itself; the
/// app owns when a refresh runs, how many run at once and what is recorded.
/// </summary>
public interface IPromptCacheKeepWarmProvider
{
    string ProviderId { get; }

    /// <summary>The person's switch, read from the live provider configuration on every call.</summary>
    bool KeepConversationsWarm { get; }

    PromptCacheKeepWarmPolicy KeepWarmPolicy { get; }

    /// <summary>
    /// The sessions whose last real request is not older than <paramref name="since"/> and whose cache the
    /// provider can keep: an unsupported lifetime, an invalidated cache or a dismissed session is left out.
    /// Reads no transcript.
    /// </summary>
    IReadOnlyList<PromptCacheKeepWarmCandidate> GetKeepWarmCandidates(DateTimeOffset since);

    /// <summary>One session as <see cref="GetKeepWarmCandidates"/> would list it now; null when it would not.</summary>
    PromptCacheKeepWarmCandidate? GetKeepWarmCandidate(string sessionId);

    /// <summary>
    /// Reads the session's cache with a fork that leaves nothing in the conversation and cannot run a tool.
    /// The caller's ambient <see cref="SessionScratch.PushExecutionToken"/> scope is the session's authority,
    /// exactly as for a resume.
    /// </summary>
    Task<PromptCacheRefresh> RefreshPromptCacheAsync(PromptCacheRefreshRequest request, CancellationToken ct);

    /// <summary>A real request of a session's main loop read or wrote the cache. Never raised for a refresh.</summary>
    event Action<PromptCacheRequestObservation>? PromptCacheRequestObserved;
}

/// <summary>A provider's keep-warm numbers.</summary>
/// <param name="RefreshBefore">How long before the end of the lifetime a refresh is due.</param>
/// <param name="StopAfter">No refresh is due later than this after the last real request.</param>
/// <param name="WriteMultiplier">The provider's cache write price as a multiple of its input price.</param>
/// <param name="ChanceLost">
/// The chance that a cache left alone would have been gone after this long since the last real request.
/// Null: always gone once the lifetime has passed.
/// </param>
public sealed record PromptCacheKeepWarmPolicy(TimeSpan RefreshBefore, TimeSpan StopAfter, double WriteMultiplier,
    Func<TimeSpan, double>? ChanceLost = null);

/// <summary>A session whose cache may be kept warm, as its provider sees it now.</summary>
/// <param name="Lifetime">The lifetime of the cache the last real request left.</param>
/// <param name="UserTurns">Turns the session was given so far.</param>
/// <param name="ContextTokens">What the last real request sent, cached or not: what a refresh should find in cache. Null when unknown.</param>
public sealed record PromptCacheKeepWarmCandidate(string SessionId, Guid? JobId, string? Model,
    SessionStatus Status, string? StopReason, DateTimeOffset LastRequestAt, TimeSpan Lifetime, int UserTurns,
    long? ContextTokens = null);

/// <param name="Provenance">Who the session last ran for, as a resume would be given it.</param>
/// <param name="ConfirmLaunch">
/// Asked once, right before the provider's process starts. False: nothing is launched and the outcome is
/// <see cref="PromptCacheRefreshOutcome.NotLaunched"/>.
/// </param>
public sealed record PromptCacheRefreshRequest(string SessionId, JobProvenance Provenance, Func<Task<bool>> ConfirmLaunch);

public enum PromptCacheRefreshOutcome
{
    /// <summary>The fork's request completed; the tokens say whether it read the cache.</summary>
    Completed,
    /// <summary>The request wrote a cache entry with a shorter lifetime than the one being kept.</summary>
    ShorterLifetime,
    UsageLimited,
    Failed,
    NotLaunched,
}

/// <summary>What a refresh did.</summary>
/// <param name="InputTokens">Everything the request sent, cached or not.</param>
/// <param name="WrittenTokens">The part of the input that was not read from cache.</param>
/// <param name="CostUsd">What the provider reported this request alone cost; null when it reports none, or a total with more in it.</param>
/// <param name="RetryAfter">When a usage limit resets, if the provider said.</param>
/// <param name="StartupTokens">
/// What the conversation's very first request already read from cache: the start other sessions share and
/// keep warm. Null when the provider could not tell.
/// </param>
public sealed record PromptCacheRefresh(PromptCacheRefreshOutcome Outcome, string? Model = null,
    long? InputTokens = null, long? CachedTokens = null, long? WrittenTokens = null, long? OutputTokens = null,
    double? CostUsd = null, string? Error = null, DateTimeOffset? RetryAfter = null, long? StartupTokens = null);

/// <summary>One real request of a session's main loop.</summary>
/// <param name="PreviousRequestAt">The real request before it, null for the first one known.</param>
public sealed record PromptCacheRequestObservation(string SessionId, DateTimeOffset? PreviousRequestAt,
    DateTimeOffset RequestAt, long CachedTokens, string? Model);

/// <summary>What keeping caches warm did for a provider over the last <paramref name="Days"/> days.</summary>
public sealed record ProviderKeepWarmUsage(
    bool Enabled,
    int Days,
    int Refreshes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? RefreshCostUsd,
    int RewritesAvoided,
    long TokensSaved,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? GrossSavedUsd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? NetSavedUsd);

/// <summary>What every keep-warm provider shares: its setting and the words of the refresh.</summary>
public static class PromptCacheKeepWarmSettings
{
    /// <summary>The provider setting (<c>Extra</c>), a boolean that is on unless it says false.</summary>
    public const string SettingKey = "KeepConversationsWarm";

    public const string Prompt = "Cache keep-alive. Reply with exactly: ok. Do not use any tool.";

    public static bool IsEnabled(ProviderConfig config)
        => !ProviderHelpers.GetExtra(config, SettingKey, "true").Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
}
