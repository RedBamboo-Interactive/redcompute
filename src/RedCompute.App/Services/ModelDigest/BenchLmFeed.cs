using System.Text.Json;

namespace RedCompute.App.Services.ModelDigest;

internal sealed record BenchLmCategory(double Score, int? Rank);

internal sealed record BenchLmModel(
    string Slug, string Name, string Url, int Rank, double Score,
    double? IntervalLower, double? IntervalUpper, string? Evidence,
    IReadOnlyDictionary<string, BenchLmCategory> Categories);

internal sealed record BenchLmPrice(double InputPerM, double OutputPerM);

/// <summary>The overall leaderboard by slug: every ranked model, its categories and the leaderboard size.</summary>
internal sealed record BenchLmLeaderboard(
    int? TotalRanked, IReadOnlyDictionary<string, BenchLmModel> Models, IReadOnlyDictionary<string, string> SlugByName);

/// <summary>One row of the top-50 feed, which names its model but carries no slug.</summary>
internal sealed record BenchLmTopRow(
    string Name, int Rank, double Score, double? IntervalLower, double? IntervalUpper, string? Evidence,
    IReadOnlyDictionary<string, BenchLmCategory> Categories);

/// <summary>
/// Parses BenchLM's public feeds. <c>/data/leaderboard.json</c> lists every ranked model by slug
/// with per-category lists; <c>/api/data/leaderboard</c> is the top 50 with category scores but
/// no slug, so its rows join the full list on BenchLM's exact display name (unique there) and,
/// where they join, their values win: it is the feed BenchLM's own leaderboard page reads.
/// </summary>
internal static class BenchLmFeed
{
    internal static readonly string[] Categories = ["coding", "agentic", "reasoning"];

    internal static BenchLmLeaderboard ParseFull(string json)
    {
        using var full = JsonDocument.Parse(json);
        var root = full.RootElement;
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new JsonException("BenchLM leaderboard.json has no items array.");

        int? total = root.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object
            && counts.TryGetProperty("overall", out var overall) && overall.TryGetInt32(out var count) ? count : null;

        // Per-category score and rank by slug.
        var categoryBySlug = new Dictionary<string, Dictionary<string, BenchLmCategory>>(StringComparer.Ordinal);
        if (root.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Object)
        {
            foreach (var category in Categories)
            {
                if (!categories.TryGetProperty(category, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var row in list.EnumerateArray())
                {
                    if (String(row, "slug") is not { } slug || Number(row, "score") is not { } score) continue;
                    if (!categoryBySlug.TryGetValue(slug, out var byCategory))
                        categoryBySlug[slug] = byCategory = new(StringComparer.Ordinal);
                    byCategory[category] = new BenchLmCategory(score, Integer(row, "rank"));
                }
            }
        }

        var models = new Dictionary<string, BenchLmModel>(StringComparer.Ordinal);
        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (String(item, "slug") is not { Length: > 0 } slug
                || Integer(item, "rank") is not { } rank
                || Number(item, "displayScore") is not { } score)
                continue;
            var name = String(item, "model") ?? slug;
            var (lower, upper) = Interval(item, "scoreInterval90");
            models[slug] = new BenchLmModel(slug, name, ModelUrl(slug, String(item, "url")), rank, score, lower, upper,
                Evidence(String(item, "evidenceStatus")),
                categoryBySlug.TryGetValue(slug, out var byCategory) ? byCategory : new Dictionary<string, BenchLmCategory>());
            // A name listed twice joins nothing: the top-50 feed is matched only on a unique name.
            names[name] = names.ContainsKey(name) ? null : slug;
        }

        var slugByName = names.Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal);
        return new BenchLmLeaderboard(total, models, slugByName);
    }

    internal static IReadOnlyList<BenchLmTopRow> ParseTop(string json)
    {
        using var top = JsonDocument.Parse(json);
        if (!top.RootElement.TryGetProperty("models", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new JsonException("BenchLM leaderboard API has no models array.");

        var result = new List<BenchLmTopRow>();
        foreach (var row in rows.EnumerateArray())
        {
            if (String(row, "model") is not { } name
                || Integer(row, "rank") is not { } rank
                || Number(row, "overallScore") is not { } score)
                continue;

            var categories = new Dictionary<string, BenchLmCategory>(StringComparer.Ordinal);
            row.TryGetProperty("categoryScores", out var scores);
            row.TryGetProperty("categoryRanks", out var ranks);
            foreach (var category in Categories)
                if (Number(scores, category) is { } categoryScore)
                    categories[category] = new BenchLmCategory(categoryScore, Integer(ranks, category));

            var (lower, upper) = Interval(row, "interval90");
            result.Add(new BenchLmTopRow(name, rank, score, lower, upper, Evidence(String(row, "evidenceStatus")), categories));
        }
        return result;
    }

    /// <summary>The full leaderboard with each top-50 row that joins by exact name laid over its model.</summary>
    internal static BenchLmLeaderboard Join(BenchLmLeaderboard full, IReadOnlyList<BenchLmTopRow>? top)
    {
        if (top is null || top.Count == 0) return full;
        var models = new Dictionary<string, BenchLmModel>(full.Models, StringComparer.Ordinal);
        foreach (var row in top)
        {
            if (!full.SlugByName.TryGetValue(row.Name, out var slug) || !models.TryGetValue(slug, out var model))
                continue;
            models[slug] = model with
            {
                Rank = row.Rank,
                Score = row.Score,
                IntervalLower = row.IntervalLower,
                IntervalUpper = row.IntervalUpper,
                Evidence = row.Evidence ?? model.Evidence,
                Categories = row.Categories,
            };
        }
        return full with { Models = models };
    }

    internal static IReadOnlyDictionary<string, BenchLmPrice> ParsePricing(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new JsonException("BenchLM pricing.json has no items array.");

        var prices = new Dictionary<string, BenchLmPrice>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (String(item, "slug") is { Length: > 0 } slug
                && Number(item, "inputPrice") is { } input && Number(item, "outputPrice") is { } output
                && input >= 0 && output >= 0)
                prices[slug] = new BenchLmPrice(input, output);
        }
        return prices;
    }

    private static string ModelUrl(string slug, string? url)
        => url is not null && url.StartsWith("https://benchlm.ai/", StringComparison.Ordinal)
            ? url
            : "https://benchlm.ai/models/" + Uri.EscapeDataString(slug);

    private static string? Evidence(string? value) => value?.ToLowerInvariant() switch
    {
        "supported" => "supported",
        "estimated" => "estimated",
        _ => null,
    };

    private static (double? Lower, double? Upper) Interval(JsonElement item, string property)
        => item.TryGetProperty(property, out var interval) && interval.ValueKind == JsonValueKind.Object
            ? (Number(interval, "lower"), Number(interval, "upper"))
            : (null, null);

    internal static string? String(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static double? Number(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
                ? number : null;

    internal static int? Integer(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
}
