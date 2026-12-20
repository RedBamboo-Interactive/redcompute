using System.Text.Json;

namespace RedCompute.App.Services.ModelDigest;

internal static class VeniceFeed
{
    // Venice quotes USD per million tokens. The shared digest compares uncached input and output.
    internal static IReadOnlyDictionary<string, DigestPrice> ParsePricing(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var prices = new Dictionary<string, DigestPrice>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("id", out var key) && key.ValueKind == JsonValueKind.String
                && key.GetString() is { Length: > 0 } id
                && item.TryGetProperty("model_spec", out var spec) && spec.ValueKind == JsonValueKind.Object
                && spec.TryGetProperty("pricing", out var rates) && rates.ValueKind == JsonValueKind.Object
                && Usd(rates, "input") is double input && Usd(rates, "output") is double output)
                prices[id] = new DigestPrice(input, output);
        }
        return prices.Count > 0 ? prices : throw new JsonException("No Venice text model prices found.");
    }

    private static double? Usd(JsonElement rates, string field)
        => rates.TryGetProperty(field, out var rate) && rate.ValueKind == JsonValueKind.Object
            && rate.TryGetProperty("usd", out var usd) && usd.ValueKind == JsonValueKind.Number
            && usd.TryGetDouble(out var value) && double.IsFinite(value) && value >= 0 ? value : null;
}
