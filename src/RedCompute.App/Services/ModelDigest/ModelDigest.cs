using System.Text.Json.Serialization;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services.ModelDigest;

// ---- response (GET /ai-session/model-digest) ----------------------------------------------------

internal sealed record ModelDigestResponse(
    DateTimeOffset GeneratedAt, int? TotalRanked, IReadOnlyList<DigestSource> Sources, IReadOnlyList<DigestEntry> Entries);

internal sealed record DigestSource(
    string Id, string Name, string Url,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? License,
    bool Ok, DateTimeOffset? FetchedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error);

internal sealed record DigestEntry(
    string Provider, string QualityTier, string QualityMode, string Model, string ModelLabel, bool Local,
    DigestBenchmark? Benchmark, DigestPrice? Price, DigestPlan? Plan);

internal sealed record DigestBenchmark(
    string Slug, string Url, int Rank, double Score, DigestInterval? Interval, string? Evidence,
    IReadOnlyDictionary<string, DigestCategory> Categories,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BaseModel);

internal sealed record DigestInterval(double Lower, double Upper);

internal sealed record DigestCategory(double Score, int? Rank);

internal sealed record DigestPrice(double InputPerM, double OutputPerM);

internal sealed record DigestPlan(
    string Slug, string Label, double MonthlyUsd, double WeeklyApiValueUsd, double Ratio,
    DigestPrice? Effective, DigestMeasured? Measured, DigestPace? Pace);

internal sealed record DigestMeasured(string? PeriodStart, string? PeriodEnd, int? Accounts);

internal sealed record DigestPace(
    double UsedPercent, double ElapsedFraction, double ProjectedPercent, DateTimeOffset? ResetsAt, DigestPrice? Effective);

// ---- inputs -------------------------------------------------------------------------------------

/// <summary>
/// A configured inference provider as the digest sees it. <see cref="Plan"/> is the plan its tokens
/// are priced on (today <see cref="ModelDigestCatalog.AssumedPlanFor"/>), null for none.
/// </summary>
internal sealed record DigestProvider(
    string Slug, bool Local, PlanDefinition? Plan, IReadOnlyDictionary<string, string> ModelNames, bool Venice = false);

/// <summary>The upstream results of one digest; each degrades on its own.</summary>
internal sealed record DigestUpstreams(
    FetchResult<BenchLmLeaderboard> Leaderboard,
    FetchResult<IReadOnlyList<BenchLmTopRow>> Top,
    FetchResult<IReadOnlyDictionary<string, BenchLmPrice>> Pricing,
    FetchResult<IReadOnlyDictionary<string, WokeyPlanMeasure>> Wokey,
    FetchResult<IReadOnlyDictionary<string, GooglePlanValue>> Antigravity,
    FetchResult<IReadOnlyDictionary<string, DigestPrice>>? Venice = null);

/// <summary>
/// Builds the digest from already fetched inputs. Pure: everything time-dependent comes in as
/// <c>now</c>, everything fetched as <see cref="DigestUpstreams"/>.
/// </summary>
internal static class ModelDigestBuilder
{
    internal const string BenchLmUrl = "https://benchlm.ai";
    internal const string WokeyUrl = "https://wokey.ai/claude-usage-limits";
    internal const string WokeyAntigravityUrl = "https://wokey.ai/antigravity-limits";

    /// <summary>The weekly quota window both Claude (<c>seven_day</c>) and Codex (<c>primary</c>) report.</summary>
    internal const int WeeklyWindowMinutes = 10_080;

    /// <summary>Under this share of the window elapsed, a projection is noise.</summary>
    internal const double MinimumElapsedFraction = 0.15;

    private const double WeeksPerMonth = 52d / 12d;

    internal static ModelDigestResponse Build(
        IReadOnlyList<QualityTier> tiers,
        IReadOnlyList<QualityMode> modes,
        IReadOnlyList<DigestProvider> providers,
        DigestUpstreams upstreams,
        IReadOnlyDictionary<string, ProviderUsageSnapshot?> usage,
        DateTimeOffset now)
    {
        var leaderboard = upstreams.Leaderboard.Value is { } full
            ? BenchLmFeed.Join(full, upstreams.Top.Value)
            : null;
        var prices = upstreams.Pricing.Value;

        var entries = new List<DigestEntry>();
        foreach (var provider in providers)
        {
            foreach (var tier in tiers)
            {
                // The mode a tier resolves to on this provider: QualityModeService.Resolve's first match.
                var mode = modes.FirstOrDefault(m =>
                    string.Equals(m.QualityTier, tier.Slug, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.Provider, provider.Slug, StringComparison.OrdinalIgnoreCase));
                if (mode is null || string.IsNullOrWhiteSpace(mode.Model)) continue;

                // OpenCode qualifies the model with its profile id. The endpoint identifies the vendor.
                var id = provider.Venice ? mode.Model[(mode.Model.IndexOf('/') + 1)..] : mode.Model;
                var mapped = ModelDigestCatalog.Find(id);
                var baseSlug = provider.Venice ? ModelDigestCatalog.VeniceBaseSlug(id) : null;
                var slug = mapped?.BenchLmSlug ?? baseSlug;
                var benchmark = slug is not null && leaderboard?.Models.TryGetValue(slug, out var ranked) == true
                    ? Benchmark(ranked, mapped is null) : null;

                // A variant never inherits the original model's price.
                DigestPrice? price = null;
                if (!provider.Local)
                {
                    if (provider.Venice)
                        price = upstreams.Venice?.Value?.GetValueOrDefault(id);
                    else if (mapped is not null && prices?.TryGetValue(mapped.BenchLmSlug, out var listed) == true)
                        price = new DigestPrice(listed.InputPerM, listed.OutputPerM);
                }
                var plan = provider.Local ? null
                    : Plan(provider, mapped, price, upstreams,
                        usage.TryGetValue(provider.Slug, out var snapshot) ? snapshot : null, now);

                entries.Add(new DigestEntry(provider.Slug, tier.Slug, mode.Slug, mode.Model,
                    ModelLabel(mode.Model, mapped, provider.ModelNames), provider.Local, benchmark, price, plan));
            }
        }

        return new ModelDigestResponse(now, leaderboard?.TotalRanked, Sources(upstreams), entries);
    }

    internal static IReadOnlyList<DigestSource> Sources(DigestUpstreams upstreams)
    {
        // BenchLM is one credited source fed by three files; it is ok only when all three answered.
        var benchLmParts = new (string Name, string? Error, bool Ok, DateTimeOffset At)[]
        {
            ("leaderboard.json", upstreams.Leaderboard.Error, upstreams.Leaderboard.Ok, upstreams.Leaderboard.FetchedAt),
            ("leaderboard API", upstreams.Top.Error, upstreams.Top.Ok, upstreams.Top.FetchedAt),
            ("pricing.json", upstreams.Pricing.Error, upstreams.Pricing.Ok, upstreams.Pricing.FetchedAt),
        };
        var benchLmFailures = benchLmParts.Where(part => !part.Ok).Select(part => $"{part.Name}: {part.Error}").ToArray();
        var benchLmFetched = benchLmParts.Where(part => part.Ok).Select(part => (DateTimeOffset?)part.At).Min();

        List<DigestSource> sources =
        [
            new DigestSource("benchlm", "BenchLM.ai", BenchLmUrl, "CC BY-NC 4.0", benchLmFailures.Length == 0,
                benchLmFetched, benchLmFailures.Length == 0 ? null : string.Join("; ", benchLmFailures)),
            new DigestSource("wokey", "Wokey", WokeyUrl, null, upstreams.Wokey.Ok,
                upstreams.Wokey.Ok ? upstreams.Wokey.FetchedAt : null, upstreams.Wokey.Error),
            new DigestSource("wokey-antigravity", "Wokey", WokeyAntigravityUrl, null, upstreams.Antigravity.Ok,
                upstreams.Antigravity.Ok ? upstreams.Antigravity.FetchedAt : null, upstreams.Antigravity.Error),
        ];
        if (upstreams.Venice is { } venice)
            sources.Add(new DigestSource("venice", "Venice", "https://docs.venice.ai/models", null,
                venice.Ok, venice.Ok ? venice.FetchedAt : null, venice.Error));
        return sources;
    }

    private static DigestBenchmark Benchmark(BenchLmModel model, bool isBaseModel) => new(
        model.Slug, model.Url, model.Rank, model.Score,
        model is { IntervalLower: { } lower, IntervalUpper: { } upper } ? new DigestInterval(lower, upper) : null,
        model.Evidence,
        model.Categories.ToDictionary(pair => pair.Key, pair => new DigestCategory(pair.Value.Score, pair.Value.Rank),
            StringComparer.Ordinal), isBaseModel ? model.Name : null);

    private static string ModelLabel(string model, MappedModel? mapped, IReadOnlyDictionary<string, string> names)
    {
        if (mapped is not null) return mapped.Label;
        if (names.TryGetValue(model, out var name) && !string.IsNullOrWhiteSpace(name)) return name;
        var slash = model.LastIndexOf('/');
        return slash >= 0 && slash < model.Length - 1 ? model[(slash + 1)..] : model;
    }

    internal static DigestPlan? Plan(DigestProvider provider, MappedModel? mapped, DigestPrice? price,
        DigestUpstreams upstreams, ProviderUsageSnapshot? usage, DateTimeOffset now)
    {
        if (provider.Plan is not { } definition) return null;

        double weekly;
        DigestMeasured? measured;
        switch (definition.Measure)
        {
            case PlanMeasure.WokeyUsageLimits:
                if (upstreams.Wokey.Value?.TryGetValue(definition.Slug, out var measure) != true)
                    return null;
                weekly = measure!.WeeklyApiValueUsd;
                measured = new DigestMeasured(measure.PeriodStart, measure.PeriodEnd, measure.Accounts);
                break;

            case PlanMeasure.WokeyAntigravity:
                // The Google quota is worth a different amount per model class; outside the classes, no measurement.
                if (mapped?.GoogleQuota is not { } quota
                    || upstreams.Antigravity.Value?.TryGetValue(definition.Slug, out var google) != true)
                    return null;
                weekly = quota == GoogleQuotaClass.Carbon ? google!.WeeklyCarbonUsd : google!.WeeklyNeonHydrogenUsd;
                measured = null;
                break;

            default:
                return null;
        }

        var monthly = definition.MonthlyUsd;
        var ratio = Ratio(monthly, weekly);
        var effective = price is null ? null : Scale(price, ratio);
        return new DigestPlan(definition.Slug, definition.Label, monthly, Math.Round(weekly, 2), Math.Round(ratio, 6),
            effective is null ? null : Rounded(effective), measured, Pace(usage, effective, now));
    }

    /// <summary>The share of the plan's measured API value its fee pays for: fee / (weekly value × 52/12).</summary>
    internal static double Ratio(double monthlyUsd, double weeklyApiValueUsd) => monthlyUsd / (weeklyApiValueUsd * WeeksPerMonth);

    internal static DigestPace? Pace(ProviderUsageSnapshot? usage, DigestPrice? effective, DateTimeOffset now)
    {
        var window = usage?.Buckets
            .SelectMany(bucket => bucket.Windows)
            .FirstOrDefault(w => w.WindowDurationMinutes == WeeklyWindowMinutes && w.ResetsAt is not null);
        if (window?.ResetsAt is not { } resetsAt || resetsAt <= now || !double.IsFinite(window.UsedPercent)) return null;

        var duration = TimeSpan.FromMinutes(window.WindowDurationMinutes);
        var remaining = resetsAt - now;
        if (remaining > duration) return null;
        var elapsed = 1 - remaining / duration;
        if (elapsed < MinimumElapsedFraction) return null;

        var used = Math.Max(0, window.UsedPercent);
        var projected = Math.Min(100, used / elapsed);
        var paced = effective is not null && projected > 0 ? Scale(effective, 100 / projected) : null;
        return new DigestPace(Math.Round(used, 1), Math.Round(elapsed, 4), Math.Round(projected, 1), resetsAt,
            paced is null ? null : Rounded(paced));
    }

    private static DigestPrice Scale(DigestPrice price, double factor) => new(price.InputPerM * factor, price.OutputPerM * factor);

    private static DigestPrice Rounded(DigestPrice price) => new(Math.Round(price.InputPerM, 4), Math.Round(price.OutputPerM, 4));
}
