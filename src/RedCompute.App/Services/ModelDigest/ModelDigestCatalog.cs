namespace RedCompute.App.Services.ModelDigest;

/// <summary>Which Antigravity quota a Gemini model draws on: Google charges Carbon at 3x list inside Antigravity.</summary>
internal enum GoogleQuotaClass { NeonHydrogen, Carbon }

internal sealed record MappedModel(string BenchLmSlug, string Label, GoogleQuotaClass? GoogleQuota = null);

/// <summary>Where a plan's measured weekly API value comes from.</summary>
internal enum PlanMeasure { WokeyUsageLimits, WokeyAntigravity }

/// <summary>
/// A subscription plan the owner can set on a provider (<c>settings.extra.subscriptionPlan</c>).
/// <see cref="MonthlyUsd"/> is the plan's published fee (as Wokey lists it) for plans whose
/// measurement feed carries no price; the Google plans take theirs from the parsed Wokey table.
/// </summary>
internal sealed record PlanDefinition(string Slug, string Label, double? MonthlyUsd, PlanMeasure Measure);

/// <summary>
/// The explicit model and plan vocabulary of the model digest. Nothing here is matched fuzzily:
/// a model id outside <see cref="Models"/> has no benchmark, a plan slug outside
/// <see cref="Plans"/> is no plan.
/// </summary>
internal static class ModelDigestCatalog
{
    /// <summary>
    /// Model id (as a quality mode runs it) to BenchLM slug. Extend only with exact ids whose slug
    /// was verified in the live BenchLM feed; fine-tunes and local builds stay unmapped.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, MappedModel> Models =
        new Dictionary<string, MappedModel>(StringComparer.Ordinal)
        {
            ["claude-opus-5-5"] = new("claude-opus-5-5", "Opus 5.5"),
            ["claude-sonnet-5-5"] = new("claude-sonnet-5-5", "Sonnet 5.5"),
            ["claude-haiku-5-5"] = new("claude-haiku-5-5", "Haiku 5.5"),
            ["claude-fable-5-2"] = new("claude-fable-5-2", "Fable 5.2"),
            ["gpt-6.3-astra"] = new("gpt-6-3-astra", "GPT-6.3 Astra"),
            ["gpt-6.2-sol"] = new("gpt-6-2-sol", "GPT-6.2 Sol"),
            ["gpt-6-luna"] = new("gpt-6-luna", "GPT-6 Luna"),
            ["gemini-4-neon"] = new("gemini-4-neon", "Gemini 4 Neon", GoogleQuotaClass.NeonHydrogen),
            ["gemini-4-hydrogen"] = new("gemini-4-hydrogen", "Gemini 4 Hydrogen", GoogleQuotaClass.NeonHydrogen),
            ["gemini-4-carbon"] = new("gemini-4-carbon", "Gemini 4 Carbon", GoogleQuotaClass.Carbon),
        };

    internal const string GoogleAiPro = "google-ai-pro";
    internal const string GoogleAiUltra = "google-ai-ultra";

    internal static readonly IReadOnlyDictionary<string, PlanDefinition> Plans =
        new[]
        {
            new PlanDefinition("claude-pro", "Claude Pro", 20, PlanMeasure.WokeyUsageLimits),
            new PlanDefinition("claude-team-standard", "Claude Team Standard", 25, PlanMeasure.WokeyUsageLimits),
            new PlanDefinition("claude-max-5x", "Claude Max", 100, PlanMeasure.WokeyUsageLimits),
            new PlanDefinition("claude-team-premium", "Claude Team Premium", 125, PlanMeasure.WokeyUsageLimits),
            new PlanDefinition("claude-max-20x", "Claude Ultra", 200, PlanMeasure.WokeyUsageLimits),
            new PlanDefinition("chatgpt-plus-codex", "ChatGPT Plus", 20, PlanMeasure.WokeyUsageLimits),
            new PlanDefinition("chatgpt-pro-100-codex", "ChatGPT Pro $100", 100, PlanMeasure.WokeyUsageLimits),
            new PlanDefinition("chatgpt-pro-200-codex", "ChatGPT Pro $200", 200, PlanMeasure.WokeyUsageLimits),
            new PlanDefinition(GoogleAiPro, "Google AI Pro", null, PlanMeasure.WokeyAntigravity),
            new PlanDefinition(GoogleAiUltra, "Google AI Ultra", null, PlanMeasure.WokeyAntigravity),
        }.ToDictionary(plan => plan.Slug, StringComparer.Ordinal);

    /// <summary>The provider setting key (inside <c>settings.extra</c>) that names the plan.</summary>
    internal const string SubscriptionPlanSetting = "subscriptionPlan";

    internal static MappedModel? Find(string? modelId)
        => modelId is not null && Models.TryGetValue(modelId, out var mapped) ? mapped : null;

    /// <summary>The plan a setting names, or null for empty ("API key / none") and unknown values.</summary>
    internal static PlanDefinition? FindPlan(string? setting)
        => string.IsNullOrWhiteSpace(setting) ? null
            : Plans.TryGetValue(setting.Trim(), out var plan) ? plan : null;
}
