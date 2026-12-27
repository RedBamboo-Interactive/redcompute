using System.Text.Json.Serialization;

namespace RedCompute.Core.Sessions;

/// <summary>
/// What keeping a session's prompt cache warm did and saved. Money is US dollars at API list prices, an
/// estimate; a number that cannot be known is null, never 0.
/// </summary>
/// <param name="LastRefreshedAt">The start of the last refresh that read the cache.</param>
/// <param name="WarmUntil"><paramref name="LastRefreshedAt"/> plus the cache lifetime the refresh relied on.</param>
/// <param name="NextRefreshAt">When the next refresh is planned; null when none will come as things are now.</param>
/// <param name="Refreshes">Refreshes that read the cache.</param>
/// <param name="RefreshCostUsd">What every refresh cost, the cold and failed ones included.</param>
/// <param name="RewritesAvoided">Real requests that found a cache only a refresh had kept alive.</param>
/// <param name="TokensSaved">Tokens those requests read that would have been written again.</param>
/// <param name="GrossSavedUsd">Those tokens at the cache write price less the cache read price.</param>
/// <param name="NetSavedUsd"><paramref name="GrossSavedUsd"/> less <paramref name="RefreshCostUsd"/>; can be negative.</param>
public sealed record PromptCacheKeepWarm(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? LastRefreshedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? WarmUntil,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? NextRefreshAt,
    int Refreshes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? RefreshCostUsd,
    int RewritesAvoided,
    long TokensSaved,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? GrossSavedUsd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? NetSavedUsd);
