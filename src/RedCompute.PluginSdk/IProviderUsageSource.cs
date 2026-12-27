using System.Text.Json.Serialization;

namespace RedCompute.PluginSdk;

/// <summary>
/// Optional provider-wide subscription or quota information. This data is account-scoped rather
/// than session-scoped; session products consume it only as a convenient presentation surface.
/// </summary>
public interface IProviderUsageSource
{
    string ProviderId { get; }
    Task<ProviderUsageSnapshot?> GetProviderUsageAsync(
        bool forceRefresh = false,
        CancellationToken ct = default);
}

public sealed record ProviderUsageSnapshot(
    string Provider,
    string DisplayName,
    string? PlanType,
    DateTimeOffset FetchedAt,
    IReadOnlyList<ProviderUsageBucket> Buckets,
    int? ResetCreditsAvailable = null)
{
    // Details can be capped. The count is authoritative. Null in a supplied list means no expiry.
    public IReadOnlyList<DateTimeOffset?>? ResetCreditExpirations { get; init; }
    public Guid? ResetOffer { get; init; }
    /// <summary>What keeping conversations warm did lately, filled in by RedCompute; null when the provider has no keep-warm.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public ProviderKeepWarmUsage? KeepWarm { get; init; }
}

/// <summary>Optional account action. The offer binds confirmation to the first displayed credit.</summary>
public interface IProviderUsageReset : IProviderUsageSource
{
    Task<ProviderResetOutcome> ResetUsageAsync(Guid offer, Guid idempotencyKey, CancellationToken ct);
}

public enum ProviderResetOutcome { Reset, NothingToReset, NoCredit, AlreadyRedeemed, OfferChanged }

public sealed record ProviderUsageBucket(
    string Id,
    string Name,
    IReadOnlyList<ProviderUsageWindow> Windows,
    ProviderUsageCredits? Credits = null,
    string? LimitReachedType = null);

public sealed record ProviderUsageWindow(
    string Id,
    double UsedPercent,
    int WindowDurationMinutes,
    DateTimeOffset? ResetsAt);

public sealed record ProviderUsageCredits(
    bool? HasCredits,
    bool? Unlimited,
    string? Balance);
