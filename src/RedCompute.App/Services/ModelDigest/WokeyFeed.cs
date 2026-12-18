using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RedCompute.App.Services.ModelDigest;

/// <summary>One published Wokey measurement: the median weekly API value of a plan's real accounts.</summary>
internal sealed record WokeyPlanMeasure(double WeeklyApiValueUsd, int? Accounts, string? PeriodStart, string? PeriodEnd);

/// <summary>A Google plan's fee and weekly API value per Antigravity quota class.</summary>
internal sealed record GooglePlanValue(double MonthlyUsd, double WeeklyNeonHydrogenUsd, double WeeklyCarbonUsd);

internal static partial class WokeyFeed
{
    /// <summary>
    /// Parses <c>https://wokey.ai/api/usage-limits</c>: only plans whose status is "published"
    /// and whose current period has a numeric <c>apiUsd.p50</c>.
    /// </summary>
    internal static IReadOnlyDictionary<string, WokeyPlanMeasure> ParseUsageLimits(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("plans", out var plans) || plans.ValueKind != JsonValueKind.Array)
            throw new JsonException("Wokey usage-limits has no data.plans array.");

        var result = new Dictionary<string, WokeyPlanMeasure>(StringComparer.Ordinal);
        foreach (var plan in plans.EnumerateArray())
        {
            if (BenchLmFeed.String(plan, "slug") is not { Length: > 0 } slug
                || BenchLmFeed.String(plan, "status") != "published"
                || !plan.TryGetProperty("current", out var current) || current.ValueKind != JsonValueKind.Object
                || !current.TryGetProperty("apiUsd", out var apiUsd)
                || BenchLmFeed.Number(apiUsd, "p50") is not { } p50 || p50 <= 0)
                continue;

            result[slug] = new WokeyPlanMeasure(p50, BenchLmFeed.Integer(current, "accounts"),
                Day(BenchLmFeed.String(current, "periodStart")), Day(BenchLmFeed.String(current, "periodEnd")));
        }
        return result;
    }

    private static string? Day(string? timestamp)
        => DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value)
            ? value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    private const string ValueHeading = "What the Gemini quota is worth in API dollars";

    private static readonly string[] ValueColumns =
    [
        "Plan & model mix", "Per month", "Per 5 hours", "Per week (middle half)",
        "Full windows per week", "Per month, at list price", "Multiple of the fee",
    ];

    /// <summary>
    /// Parses the "What the Gemini quota is worth in API dollars" table of
    /// <c>https://wokey.ai/antigravity-limits</c> strictly: the heading once, the table right
    /// after it with exactly the expected columns, and exactly the four rows Google AI Pro and
    /// Google AI Ultra × (Neon / Hydrogen, all Carbon), each with a "$fee" and a
    /// "$value ($low–$high)" weekly cell. Anything else returns null: no Google plan is better
    /// than a guessed one.
    /// </summary>
    internal static IReadOnlyDictionary<string, GooglePlanValue>? ParseAntigravity(string html)
    {
        var heading = HeadingPattern().Matches(html);
        if (heading.Count != 1) return null;

        var tableStart = html.IndexOf("<table", heading[0].Index + heading[0].Length, StringComparison.Ordinal);
        var nextSection = html.IndexOf("<h2", heading[0].Index + heading[0].Length, StringComparison.Ordinal);
        if (tableStart < 0 || nextSection >= 0 && nextSection < tableStart) return null;
        var tableEnd = html.IndexOf("</table>", tableStart, StringComparison.Ordinal);
        if (tableEnd < 0) return null;
        var table = BetweenTags().Replace(html[tableStart..tableEnd], "><");

        var head = HeadPattern().Match(table);
        var body = BodyPattern().Match(table);
        if (!head.Success || !body.Success) return null;

        var columns = HeaderCell().Matches(head.Groups[1].Value).Select(m => Text(m.Groups[1].Value)).ToArray();
        if (!columns.SequenceEqual(ValueColumns, StringComparer.Ordinal)) return null;

        var rows = RowPattern().Matches(body.Groups[1].Value);
        // Everything in the body must be one of the matched rows.
        if (rows.Sum(row => row.Length) != body.Groups[1].Value.Length || rows.Count != 4) return null;

        var cells = new Dictionary<(string Plan, GoogleQuotaClass Quota), (double Monthly, double Weekly)>();
        foreach (Match row in rows)
        {
            var label = RowLabel().Match(Text(row.Groups[1].Value));
            if (!label.Success) return null;
            var plan = label.Groups[1].Value == "Pro" ? ModelDigestCatalog.GoogleAiPro : ModelDigestCatalog.GoogleAiUltra;
            var quota = label.Groups[3].Value == "all Carbon" ? GoogleQuotaClass.Carbon : GoogleQuotaClass.NeonHydrogen;

            var values = row.Groups[2].Captures.Select(capture => Text(capture.Value)).ToArray();
            var monthly = MonthlyCell().Match(values[0]);
            var weekly = WeeklyCell().Match(values[2]);
            if (!monthly.Success || !weekly.Success
                || !TryDollars(monthly.Groups[1].Value, out var fee)
                || !TryDollars(weekly.Groups[1].Value, out var week)
                || !TryDollars(weekly.Groups[2].Value, out var low)
                || !TryDollars(weekly.Groups[3].Value, out var high)
                || fee <= 0 || week <= 0 || low > week || week > high)
                return null;
            // A price named in the label must be the row's fee.
            if (label.Groups[2].Success && (!TryDollars(label.Groups[2].Value, out var named) || named != fee))
                return null;
            if (!cells.TryAdd((plan, quota), (fee, week))) return null;
        }

        var result = new Dictionary<string, GooglePlanValue>(StringComparer.Ordinal);
        foreach (var plan in new[] { ModelDigestCatalog.GoogleAiPro, ModelDigestCatalog.GoogleAiUltra })
        {
            if (!cells.TryGetValue((plan, GoogleQuotaClass.NeonHydrogen), out var neon)
                || !cells.TryGetValue((plan, GoogleQuotaClass.Carbon), out var carbon)
                || neon.Monthly != carbon.Monthly)
                return null;
            result[plan] = new GooglePlanValue(neon.Monthly, neon.Weekly, carbon.Weekly);
        }
        return result;
    }

    private static string Text(string cell) => WebUtility.HtmlDecode(cell).Trim();

    private static bool TryDollars(string text, out double value)
        => double.TryParse(text.Replace(",", "", StringComparison.Ordinal), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out value);

    [GeneratedRegex("<h2[^>]*>" + ValueHeading + "</h2>")]
    private static partial Regex HeadingPattern();

    [GeneratedRegex(@">\s+<")]
    private static partial Regex BetweenTags();

    [GeneratedRegex("^<table[^>]*><thead><tr>(.*?)</tr></thead>", RegexOptions.Singleline)]
    private static partial Regex HeadPattern();

    [GeneratedRegex("<tbody>(.*?)</tbody>$", RegexOptions.Singleline)]
    private static partial Regex BodyPattern();

    [GeneratedRegex("<th scope=\"col\">([^<]*)</th>")]
    private static partial Regex HeaderCell();

    [GeneratedRegex("<tr><th scope=\"row\">([^<]*)</th>(?:<td>([^<]*)</td>){6}</tr>")]
    private static partial Regex RowPattern();

    [GeneratedRegex(@"^Google AI (Pro|Ultra)(?: \$(\d+(?:\.\d{2})?))? \((Neon / Hydrogen|all Carbon)\)$")]
    private static partial Regex RowLabel();

    [GeneratedRegex(@"^\$(\d+(?:\.\d{2})?)$")]
    private static partial Regex MonthlyCell();

    [GeneratedRegex(@"^\$(\d{1,3}(?:,\d{3})*) \(\$(\d{1,3}(?:,\d{3})*)–\$(\d{1,3}(?:,\d{3})*)\)$")]
    private static partial Regex WeeklyCell();
}
