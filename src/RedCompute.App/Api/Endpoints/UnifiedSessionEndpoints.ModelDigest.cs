using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.App.Services.ModelDigest;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

public static partial class UnifiedSessionEndpoints
{
    private static readonly JsonSerializerOptions ModelDigestJson = new(JsonSerializerDefaults.Web);

    /// <summary>One digest service per process: its caches are memory only and shared by every caller.</summary>
    private static readonly Lazy<ModelDigestService> SharedModelDigest = new(() => new ModelDigestService());

    internal static void MapModelDigest(EndpointRegistry endpoints, CapabilityRegistry registry,
        Action<string, Guid?> log, Func<ProviderConfigService?> providerConfig, Func<QualityModeService?> quality,
        ModelDigestService? digest = null)
    {
        endpoints.MapGet("/ai-session/model-digest",
            "Approximate rank and per-token value of every configured provider's quality tiers, one entry per provider and tier that has a quality mode: " +
            "the BenchLM.ai benchmark (rank, score, 90% interval, coding/agentic/reasoning; CC BY-NC 4.0, credit BenchLM.ai with a link) for explicitly mapped models only, " +
            "benchmark.baseModel names the original model when the benchmark belongs to it. " +
            "API prices per million tokens come from Venice for Venice endpoints and BenchLM otherwise. For subscription providers, the plan assumed for every user (the $200 tier: Claude Ultra for Claude Code, ChatGPT Pro for Codex, Google AI Ultra for Antigravity; plan.label names it), " +
            "its measured weekly API value from Wokey, the effective price on the plan for a full week used and, from the provider's weekly usage window, the price at the current pace. " +
            "Upstream data is fetched live and held in memory for at most an hour; a source that fails reports ok:false and the fields it feeds are null.",
            async (HttpContext ctx) =>
        {
            if (providerConfig() is not { } providerCatalog || quality() is not { } qualityModes)
                return Error(503, "not_configured", "Provider and quality mode services are not available");

            var entry = registry.Get("ai-session");
            var providers = FilterInferenceProviders(providerCatalog.GetAll(), qualityModes.GetAll())
                .Where(provider => providerCatalog.FindAcp(provider.Slug) is not { } local || local.Owner == ResolveUserId(ctx))
                .Select(provider => DigestProviderFor(provider, entry, log, providerCatalog))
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

    internal static DigestProvider DigestProviderFor(ProviderEntityConfig provider, CapabilityEntry? entry, Action<string, Guid?> log, ProviderConfigService? catalog = null)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var runtime = entry == null ? null : FindRegisteredSessionProvider(entry, provider.Slug, provider.Backend);
            var models = catalog?.ProfileModels(provider) ?? ProviderConfigService.GetSharedOpenCodeModels(provider) ?? runtime?.GetAvailableModels() ?? [];
            foreach (var model in models)
                if (!string.IsNullOrWhiteSpace(model.Id) && !string.IsNullOrWhiteSpace(model.Name))
                    names.TryAdd(model.Id, model.Name);
        }
        catch (Exception ex)
        {
            log($"[ModelDigest] Model names unavailable for provider '{provider.Slug}': {ex.Message}", null);
        }

        return new DigestProvider(provider.Slug, IsLocalEndpoint(provider.EndpointUrl),
            ModelDigestCatalog.AssumedPlanFor(provider.ProviderType), names,
            Uri.TryCreate(provider.EndpointUrl, UriKind.Absolute, out var endpoint) && endpoint.Host == "api.venice.ai");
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
