using System.Text.Json;
using RedCompute.Core.Sessions;

namespace RedCompute.Plugin.ClaudeCode;

/// <summary>
/// The API-equivalent cost of a Claude session from the CLI's own transcripts: every reply's usage,
/// priced at the inference-model rates, cache writes included.
/// </summary>
/// <remarks>
/// Recovers what sessions recorded before costs accumulated across CLI processes (810f238, 18 Dec)
/// lost at each restart. A streamed reply repeats its <c>message.id</c> on several lines with growing
/// usage, so the last usage of each id counts once. Cache writes are priced with Anthropic's
/// multipliers of the input rate (pricing page, checked 2026-12-19): 1.25 for a 5-minute write, 2 for
/// a 1-hour write; a usage without the <c>cache_creation</c> split is a 5-minute write, the API's
/// default.
/// </remarks>
internal static class ClaudeTranscriptCost
{
    private const double FiveMinuteWriteMultiplier = 1.25;
    private const double OneHourWriteMultiplier = 2.0;

    private readonly record struct Usage(string? Model, long Input, long CacheRead, long Write5m, long Write1h, long Output);

    /// <summary>
    /// The cost of the replies in <paramref name="transcripts"/> (the session's file and its
    /// subagents'), each priced at its own model's rates, else at <paramref name="fallback"/>'s. A reply
    /// with neither is left out. Null when no reply was priced.
    /// </summary>
    public static double? Compute(IEnumerable<IEnumerable<string>> transcripts,
        Func<string, ModelTokenPricing?> pricing, ModelTokenPricing? fallback)
    {
        var replies = new Dictionary<string, Usage>(StringComparer.Ordinal);
        foreach (var lines in transcripts)
            foreach (var line in lines)
                if (line.Contains("\"assistant\"", StringComparison.Ordinal) && Read(line) is { } reply)
                    replies[reply.Id] = reply.Usage;

        double? total = null;
        foreach (var usage in replies.Values)
        {
            var rates = (usage.Model is { Length: > 0 } model ? pricing(model) : null) ?? fallback;
            if (rates is null) continue;
            total = (total ?? 0) + (usage.Input * rates.InputUsdPerMillion
                + usage.CacheRead * rates.CachedInputUsdPerMillion
                + usage.Write5m * rates.InputUsdPerMillion * FiveMinuteWriteMultiplier
                + usage.Write1h * rates.InputUsdPerMillion * OneHourWriteMultiplier
                + usage.Output * rates.OutputUsdPerMillion) / 1_000_000d;
        }
        return total;
    }

    private static (string Id, Usage Usage)? Read(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || type.GetString() != "assistant"
                || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                || id.GetString() is not { Length: > 0 } messageId
                || !message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                return null;

            long write5m, write1h;
            if (usage.TryGetProperty("cache_creation", out var split) && split.ValueKind == JsonValueKind.Object)
            {
                write5m = Count(split, "ephemeral_5m_input_tokens");
                write1h = Count(split, "ephemeral_1h_input_tokens");
            }
            else
            {
                write5m = Count(usage, "cache_creation_input_tokens");
                write1h = 0;
            }
            var model = message.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() : null;
            return (messageId, new Usage(model, Count(usage, "input_tokens"), Count(usage, "cache_read_input_tokens"),
                write5m, write1h, Count(usage, "output_tokens")));
        }
        catch (JsonException) { return null; }
    }

    private static long Count(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt64(out var n) && n > 0 ? n : 0;
}
