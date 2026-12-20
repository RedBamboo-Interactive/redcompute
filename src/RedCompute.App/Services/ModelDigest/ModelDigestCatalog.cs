namespace RedCompute.App.Services.ModelDigest;

/// <summary>Which Antigravity quota a Gemini model draws on: Google charges Carbon at 3x list inside Antigravity.</summary>
internal enum GoogleQuotaClass { NeonHydrogen, Carbon }

internal sealed record MappedModel(string BenchLmSlug, string Label, GoogleQuotaClass? GoogleQuota = null);

/// <summary>Where a plan's measured weekly API value comes from.</summary>
internal enum PlanMeasure { WokeyUsageLimits, WokeyAntigravity }

/// <summary>
/// A subscription plan the digest prices a provider's tokens on: its Wokey slug, the name the UI
/// shows ("On Claude Ultra") and its monthly fee.
/// </summary>
internal sealed record PlanDefinition(string Slug, string Label, double MonthlyUsd, PlanMeasure Measure);

/// <summary>
/// The explicit model and plan vocabulary of the model digest. Nothing here is matched fuzzily:
/// only explicitly mapped models or variants have a benchmark, a provider type outside
/// <see cref="AssumedPlanByProviderType"/> has no plan.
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

    // Venice lists these two variants as derivatives. Never infer a base by stripping a suffix.
    internal static string? VeniceBaseSlug(string modelId) => modelId switch
    {
        "deepseek-v4-1-flash-uncensored" => "deepseek-v4-1-flash", // October original, not 1214
        "glm-5-3-flash-uncensored" => "glm-5-3-flash",
        _ => null,
    };

    internal const string GoogleAiPro = "google-ai-pro";
    internal const string GoogleAiUltra = "google-ai-ultra";

    /// <summary>
    /// The plan each subscription provider is ASSUMED to be on, for every user, until a per-provider
    /// setting replaces it: the $200 tier of each. Keyed by provider type (the plugin's
    /// <c>ProviderType</c>, the Provider entity's <c>provider_type</c>), never by an installation's
    /// slugs. Every other provider type (OpenCode profiles such as Venice, Muse Spark or Ollama, and
    /// API-key providers) has no plan. Only this map decides the plan; the math reads the
    /// <see cref="PlanDefinition"/> it returns.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, PlanDefinition> AssumedPlanByProviderType =
        new Dictionary<string, PlanDefinition>(StringComparer.Ordinal)
        {
            ["ClaudeCode"] = new("claude-max-20x", "Claude Ultra", 200, PlanMeasure.WokeyUsageLimits),
            ["Codex"] = new("chatgpt-pro-200-codex", "ChatGPT Pro", 200, PlanMeasure.WokeyUsageLimits),
            ["Antigravity"] = new(GoogleAiUltra, "Google AI Ultra", 199.99, PlanMeasure.WokeyAntigravity),
        };

    /// <summary>The plan assumed for a provider of <paramref name="providerType"/>, or null when it has none.</summary>
    internal static PlanDefinition? AssumedPlanFor(string? providerType)
        => providerType is not null && AssumedPlanByProviderType.TryGetValue(providerType, out var plan) ? plan : null;

    internal static MappedModel? Find(string? modelId)
        => modelId is not null && Models.TryGetValue(modelId, out var mapped) ? mapped : null;
}
