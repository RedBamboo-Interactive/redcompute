using RedCompute.Core.Sessions;

namespace RedCompute.App.Services;

/// <summary>
/// The cost a Claude session reports to API consumers: at least the API-equivalent cost of its
/// cumulative tokens. Sessions recorded before costs accumulated across CLI processes kept only the
/// last process's total_cost_usd, often a small part of the session, and a resumed one goes on from
/// that stored cost. Their token counters always accumulated, so the token estimate is a floor.
/// </summary>
/// <remarks>
/// A read-time projection only: the provider's stored cost (the plugin's record and the RedLeaf
/// mirror built from it) is never replaced by an estimate. Every Claude read path applies it, the
/// RedLeaf reader, the endpoints' live overlay, provider responses and the session events, so they
/// agree. Codex and the other providers keep their own rules.
/// </remarks>
internal static class ClaudeCostFloor
{
    public const string ProviderId = "claude-code";

    /// <summary>
    /// max(reported, token estimate); <c>Estimated</c> is true when the estimate is the answer. A
    /// provider other than Claude, or no estimate (no model pricing, no token counts), keeps the
    /// reported cost.
    /// </summary>
    public static (double? Cost, bool Estimated) Floor(QualityModeService? quality, string? provider, double? reported,
        string? model, int? inputTokens, int? cachedInputTokens, int? outputTokens)
    {
        if (!string.Equals(provider, ProviderId, StringComparison.OrdinalIgnoreCase)
            || Estimate(quality, model, inputTokens, cachedInputTokens, outputTokens) is not { } estimate
            || (reported is { } cost && estimate <= cost))
            return (reported, false);
        return (estimate, true);
    }

    /// <summary>
    /// Applies <see cref="Floor"/> to <paramref name="session"/> in place, by its (active) provider,
    /// and returns it. A cost already marked estimated stays marked when it is kept.
    /// </summary>
    public static UnifiedSessionInfo Apply(UnifiedSessionInfo session, QualityModeService? quality)
    {
        var (cost, estimated) = Floor(quality, session.Provider, session.CostUsd, session.Model,
            session.InputTokens, session.CachedInputTokens, session.OutputTokens);
        if (estimated)
        {
            session.CostUsd = cost;
            session.CostEstimated = true;
        }
        return session;
    }

    /// <summary>
    /// The API-equivalent cost of a Claude session's cumulative tokens. Claude's input_tokens leaves
    /// out cached input, while the estimate counts cached input as part of input, so the cached
    /// tokens are added back before they are priced at the cached rate.
    /// </summary>
    /// <remarks>
    /// A lower bound. The RedLeaf row's cached count is cache reads only: cache writes
    /// (cache_creation_input_tokens, recorded apart) are left out, because the model pricing has no
    /// rate for them. The live provider's CachedInputTokens adds the writes to the reads, and they are
    /// priced at the cache-read rate there, still below the rate Anthropic bills them at.
    /// </remarks>
    public static double? Estimate(QualityModeService? quality, string? model,
        int? inputTokens, int? cachedInputTokens, int? outputTokens)
    {
        if (quality is null || !inputTokens.HasValue) return null;
        var cached = Math.Max(0, cachedInputTokens ?? 0);
        var input = (int)Math.Min(int.MaxValue, (long)Math.Max(0, inputTokens.Value) + cached);
        return quality.EstimateCostUsd(model, input, cached, outputTokens);
    }
}
