using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.App.Services.ModelDigest;
using RedCompute.Core.Configuration;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

public static partial class UnifiedSessionEndpoints
{
    private static readonly JsonSerializerOptions ModelDigestJson = new(JsonSerializerDefaults.Web);

    /// <summary>One digest service per process: its caches are memory only and shared by every caller.</summary>
    private static readonly Lazy<ModelDigestService> SharedModelDigest = new(() => new ModelDigestService());

    internal static void MapModelDigest(EndpointRegistry endpoints, CapabilityRegistry registry, RedComputeConfig config,
        Action<string, Guid?> log, Func<ProviderConfigService?> providerConfig, Func<QualityModeService?> quality,
        ModelDigestService? digest = null)
    {
        endpoints.MapGet("/ai-session/model-digest",
            "Approximate rank and per-token value of every configured provider's quality tiers, one entry per provider and tier that has a quality mode: " +
            "the BenchLM.ai benchmark (rank, score, 90% interval, coding/agentic/reasoning; CC BY-NC 4.0, credit BenchLM.ai with a link) for explicitly mapped models only, " +
            "the API list price per million tokens, and, when the provider's settings name a subscription plan (extra.subscriptionPlan), the plan's measured weekly API value from Wokey, " +
            "the effective price on the plan for a full week used and, from the provider's weekly usage window, the price at the current pace. " +
            "Upstream data is fetched live and held in memory for at most an hour; a source that fails reports ok:false and the fields it feeds are null.",
            async (HttpContext ctx) =>
        {
            if (providerConfig() is not { } providerCatalog || quality() is not { } qualityModes)
                return Error(503, "not_configured", "Provider and quality mode services are not available");

            var entry = registry.Get("ai-session");
            config.Capabilities.TryGetValue("ai-session", out var sessionCapability);
            var providers = FilterInferenceProviders(providerCatalog.GetAll(), qualityModes.GetAll())
                .Select(provider => DigestProviderFor(providerCatalog, provider, entry, sessionCapability, log))
                .ToArray();

            // Account usage is answered only to a resolved user, as /ai-session/providers/{provider}/usage is.
            var usageSources = new Dictionary<string, IProviderUsageSource>(StringComparer.OrdinalIgnoreCase);
            if (ResolveUserId(ctx) is not null)
            {
                var sources = registry.FindProviders<IProviderUsageSource>().ToArray();
                foreach (var provider in providerCatalog.GetAll())
                    if (FindProviderUsageSource(sources, provider.Slug, provider.Backend) is { } source)
                        usageSources[provider.Slug] = source;
            }

            try
            {
                var response = await (digest ?? SharedModelDigest.Value).BuildAsync(
                    qualityModes.GetTiers(), qualityModes.GetAll(), providers, usageSources, ctx.RequestAborted);
                return Results.Json(response, ModelDigestJson);
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
        });
    }

    private static DigestProvider DigestProviderFor(ProviderConfigService providerCatalog, ProviderEntityConfig provider, CapabilityEntry? entry,
        CapabilityConfig? sessionCapability, Action<string, Guid?> log)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var runtime = entry == null ? null : FindRegisteredSessionProvider(entry, provider.Slug, provider.Backend);
            var models = ProviderConfigService.GetSharedOpenCodeModels(provider) ?? runtime?.GetAvailableModels() ?? [];
            foreach (var model in models)
                if (!string.IsNullOrWhiteSpace(model.Id) && !string.IsNullOrWhiteSpace(model.Name))
                    names.TryAdd(model.Id, model.Name);
        }
        catch (Exception ex)
        {
            log($"[ModelDigest] Model names unavailable for provider '{provider.Slug}': {ex.Message}", null);
        }

        // The live runtime settings first (RedLeaf's settings relay updates them at once), then the entity snapshot.
        ProviderConfig? runtimeConfig = null;
        if (sessionCapability is not null && providerCatalog.ResolveProviderName(sessionCapability, provider.Slug) is { } name)
            sessionCapability.Providers.TryGetValue(name, out runtimeConfig);

        return new DigestProvider(provider.Slug, IsLocalEndpoint(provider.EndpointUrl),
            SubscriptionPlanSetting(runtimeConfig?.Extra, provider.Settings), names);
    }

    /// <summary>
    /// The provider's <c>subscriptionPlan</c> setting: <c>settings.extra.subscriptionPlan</c> on the
    /// Provider entity, which RedCompute holds as the provider config's <c>Extra</c> (key compared
    /// without case). The runtime value wins when present; an empty value means none.
    /// </summary>
    internal static string? SubscriptionPlanSetting(IReadOnlyDictionary<string, object?>? runtimeExtra, JsonElement? entitySettings)
    {
        const string key = ModelDigestCatalog.SubscriptionPlanSetting;
        if (runtimeExtra is not null)
        {
            foreach (var (name, value) in runtimeExtra)
            {
                if (!string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) continue;
                // config.json and the settings relay hand Extra values over as JsonElement.
                var text = value switch
                {
                    string s => s,
                    JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                    _ => null,
                };
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
        }

        if (entitySettings is { ValueKind: JsonValueKind.Object } settings
            && settings.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in extra.EnumerateObject())
                if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.Value.GetString())
                        ? property.Value.GetString()!.Trim() : null;
        }
        return null;
    }

    /// <summary>A provider whose endpoint is this machine (Ollama on localhost) runs locally and costs nothing per token.</summary>
    internal static bool IsLocalEndpoint(string? endpointUrl)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl) || !Uri.TryCreate(endpointUrl, UriKind.Absolute, out var uri))
            return false;
        return uri.IsLoopback
            || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }
}
