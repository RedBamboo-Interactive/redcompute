using System.Text.Json.Serialization;

namespace RedCompute.Core.Sessions;

/// <summary>Input traffic and the subset served from cache, in comparable provider-reported tokens.</summary>
public sealed record PromptCacheCounts(long InputTokens, long CachedInputTokens)
{
    public static PromptCacheCounts? From(long? input, long? cached) =>
        input is > 0 && cached is >= 0 && cached <= input
            ? new(input.Value, cached.Value)
            : null;
}

/// <summary>Measured session totals and, when available, a single latest provider request.</summary>
/// <param name="Session">Cumulative counts for requests with comparable input and cache-read counts.</param>
/// <param name="Partial">The measured counts do not cover the whole session.</param>
/// <param name="LatestRequest">One provider request, which may be part of a user turn.</param>
/// <param name="LastRequestAt">
/// When the latest provider request of the session's main loop that read or wrote the cache started
/// (UTC), not when its turn ended. Null until one is observed.
/// </param>
/// <param name="TtlSeconds">
/// The lifetime of the cache entry that request left, as the provider reported it; null when the
/// provider reports none. Clients derive warm/expiring/cold from <paramref name="LastRequestAt"/> plus this.
/// </param>
/// <param name="InvalidatedBy">
/// An observed event since <paramref name="LastRequestAt"/> that guarantees the next request misses the
/// cache (<see cref="PromptCacheInvalidations"/>); cleared when the next request is observed.
/// </param>
// The three later members are written even when null: the session contract is `value | null`,
// and the HTTP API otherwise omits nulls.
public sealed record PromptCacheUsage(
    PromptCacheCounts? Session,
    bool Partial = false,
    PromptCacheCounts? LatestRequest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? LastRequestAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? TtlSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? InvalidatedBy = null)
{
    /// <summary>
    /// This usage after an observed main-loop request: the time it started when it read or wrote the
    /// cache, the TTL it reported (null keeps the previous one, e.g. a request that only read), and
    /// any pending invalidation cleared.
    /// </summary>
    public PromptCacheUsage ObserveRequest(DateTimeOffset startedAt, bool touchedCache, int? ttlSeconds) => this with
    {
        LastRequestAt = touchedCache ? startedAt.ToUniversalTime() : LastRequestAt,
        TtlSeconds = ttlSeconds ?? TtlSeconds,
        InvalidatedBy = null,
    };
}

/// <summary>Values of <see cref="PromptCacheUsage.InvalidatedBy"/>.</summary>
public static class PromptCacheInvalidations
{
    public const string ModelChanged = "model-changed";
    public const string ToolsChanged = "tools-changed";
    public const string SystemPromptChanged = "system-prompt-changed";
    public const string Compacted = "compacted";

    /// <summary>
    /// <paramref name="cache"/> marked invalidated by <paramref name="reason"/>. A session with no
    /// cache usage yet has no entry to lose, so it stays null.
    /// </summary>
    public static PromptCacheUsage? Mark(PromptCacheUsage? cache, string reason)
        => cache is null ? null : cache with { InvalidatedBy = reason };
}
