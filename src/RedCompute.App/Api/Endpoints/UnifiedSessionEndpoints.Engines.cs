using Microsoft.AspNetCore.Http;
using RedCompute.App.Services;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

/// <summary>An engine a caller can use. <see cref="Agent"/> is what its owner set up when an extension brought it.</summary>
internal sealed record UsableEngine(ProviderEntityConfig Provider, NamedAcpSettings? Agent = null);

/// <summary>A caller's engines, and one mode per quality tier that has a model on an engine.</summary>
internal sealed record UsableEngines(IReadOnlyList<UsableEngine> All, IReadOnlyList<QualityMode> Modes)
{
    /// <summary>The model each quality tier runs on <paramref name="provider"/>: the tier's first mode, as resolution picks it.</summary>
    internal Dictionary<string, string> ModelsByTier(string provider) => Modes
        .Where(mode => string.Equals(mode.Provider, provider, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(mode.Model))
        .DistinctBy(mode => mode.QualityTier, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(mode => mode.QualityTier, mode => mode.Model);
}

public static partial class UnifiedSessionEndpoints
{
    /// <summary>
    /// The engines this caller can use, for every list that shows them: provider entities, the local ACP
    /// profiles they own, and the ACP agents of extensions they own. An agent that is off, untested or
    /// broken is listed without modes, so it can be set up but not picked.
    /// </summary>
    internal static async Task<UsableEngines> UsableEnginesAsync(HttpContext ctx, ProviderConfigService catalog, QualityModeService quality)
    {
        // The default and the ACP agents can change in RedLeaf after this process loaded them.
        // Stale-while-revalidate: never waits on RedLeaf once state has loaded.
        await catalog.RefreshForListingAsync(ctx.RequestAborted);

        var user = ResolveUserId(ctx);
        bool Usable(string provider) => catalog.FindAcp(provider) is not { } profile || profile.Owner == user;
        var modes = quality.GetAll().Where(mode => Usable(mode.Provider)).ToList();
        var engines = FilterInferenceProviders(catalog.GetAll(), modes)
            .Where(provider => Usable(provider.Slug)).Select(provider => new UsableEngine(provider)).ToList();

        if (NamedAcpEndpoints.InteractiveOwner(ctx) is { } owner && catalog.NamedAcp is { } runtime
            && catalog.NamedAcpSnapshot is { } agents && agents.OwnerId == owner)
        {
            var tiers = quality.GetTiers();
            foreach (var agent in agents.Agents.Where(agent => catalog.CouldBeNamedAcp(agent.Launch.Provider)))
            {
                var slug = agent.Launch.Provider;
                var settings = runtime.GetSettings(agent.Launch);
                engines.Add(new(new ProviderEntityConfig(agent.Launch.ExtensionId, slug, agent.Name, "acp",
                    "ph-bold ph-waveform", null, null, null, "active", "Local ACP agent")
                { ProviderType = "Acp", Capabilities = ["ai-inference"], Color = "var(--color-accent-gold)" }, settings));
                if (settings is not { Enabled: true, State: "ready" }) continue;
                modes.AddRange(tiers
                    .Where(tier => settings.Modes.TryGetValue(tier.Slug, out var model) && settings.Models.Any(m => m.Id == model))
                    .Select(tier => new QualityMode($"{tier.Slug}-{slug}", $"{tier.Slug}-{slug}", tier.Slug, slug,
                        settings.Modes[tier.Slug], null, null, null, null, false, null)));
            }
        }
        return new(engines, modes);
    }

    /// <summary>The models an engine offers: an ACP agent's or profile's own, else what its settings or runtime declare.</summary>
    private static IReadOnlyList<ModelInfo> EngineModels(UsableEngine engine, ISessionProvider? runtime, ProviderConfigService? catalog)
        => engine.Agent?.Models.Select(model => new ModelInfo { Id = model.Id, Name = model.Name }).ToList()
            ?? catalog?.ProfileModels(engine.Provider) ?? ProviderConfigService.GetSharedOpenCodeModels(engine.Provider)
            ?? runtime?.GetAvailableModels() ?? [];
}
