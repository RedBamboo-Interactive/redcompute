using System.IO;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Core.Nodes;
using RedCompute.PluginSdk.Hosting;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

// Tunnel and autostart settings are gone: RedCompute runs headless under the Leaf
// kernel, which owns both. What remains is what the compute plane actually owns —
// port, log level, and capability/provider configuration.
public static class SettingsEndpoints
{
    private static CapabilityRegistry _registry = null!;
    private static ProviderConfigService _providerConfig = null!;

    public static void Map(EndpointRegistry endpoints, ConfigManager configManager, CapabilityRegistry registry,
        ProviderConfigService providerConfig, INodeRegistry? nodes = null)
    {
        _registry = registry;
        _providerConfig = providerConfig;
        MapAcpProfiles(endpoints, providerConfig);
        NamedAcpEndpoints.Map(endpoints, providerConfig);

        endpoints.MapGet("/settings", "Current settings including capability/provider config", (HttpContext ctx) =>
        {
            var config = configManager.Config;
            var candidates = nodes is not null && CanSetDefaultNode(ctx.User)
                ? NodeAccess.AutomaticCandidates(ctx.User, nodes)
                : [];
            var sanitized = new
            {
                config.ApiPort,
                config.LogLevel,
                configPath = GetConfigPath(),
                capabilities = config.Capabilities.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new
                    {
                        kvp.Value.ActiveProvider,
                        defaultNodeId = candidates.Count == 0 ? null : kvp.Key == UnifiedSessionEndpoints.SessionCapability
                            ? candidates.FirstOrDefault(node => node.Id == kvp.Value.DefaultNodeId
                                && node.Status is not NodeStatus.Revoked)?.Id ?? nodes!.LocalNodeId
                            : candidates.Any(node => node.Id == kvp.Value.DefaultNodeId)
                                || kvp.Value.DefaultNodeId == INodeRegistry.LocalAlias
                                ? kvp.Value.DefaultNodeId : null,
                        defaultNodeOptions = candidates.Count == 0 ? null : candidates.Where(node =>
                            node.Kind == NodeKind.Local || (kvp.Key == UnifiedSessionEndpoints.SessionCapability
                                ? nodes is NodeRegistry sessionNodes && NodeAccess.SessionUnavailableReason(ctx.User, sessionNodes, node) is null
                                : registry.Get(kvp.Key)?.NodeProviders.Keys.Any(key => key.NodeId == node.Id) == true))
                            .Select(node => new { node.Id, node.Name }),
                        providers = kvp.Value.Providers.ToDictionary(
                            p => p.Key,
                            p => SanitizeProvider(p.Value)
                        )
                    }
                )
            };
            return Results.Ok(sanitized);
        });

        endpoints.MapPut("/settings/general", "Update general settings", async (HttpContext ctx) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<GeneralSettingsUpdate>();
            if (body == null)
                return Results.BadRequest(new { error = "invalid_body", message = "Expected JSON body" });

            var config = configManager.Config;
            if (body.ApiPort.HasValue) config.ApiPort = body.ApiPort.Value;
            if (body.LogLevel != null) config.LogLevel = body.LogLevel;

            configManager.Save();
            return Results.Ok(new { message = "Settings updated", config.ApiPort, config.LogLevel });
        })
            .WithParam("apiPort", "integer", description: "HTTP port the service listens on (applies after restart)", location: ParamLocation.Body)
            .WithParam("logLevel", "string", description: "Minimum application log level; successful ASP.NET request diagnostics remain suppressed", location: ParamLocation.Body);

        endpoints.MapPost("/settings/provider-secrets/refresh",
            "Reload vaulted provider credentials from RedLeaf and recreate only providers whose runtime credential changed.",
            async (HttpContext ctx) =>
            {
                if (!IsRedLeafService(ctx.User))
                    return Results.Json(new { error = "forbidden" }, statusCode: 403);
                var changed = await RedComputeHost.RefreshProviderSecretsAsync(ctx.RequestAborted);
                return Results.Ok(new { changed });
            });

        endpoints.MapPut("/settings/capability/{slug}", "Update capability settings", async (HttpContext ctx, string slug) =>
        {
            var config = configManager.Config;
            if (!config.Capabilities.ContainsKey(slug))
                return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found in config" });

            var body = await ctx.Request.ReadFromJsonAsync<CapabilitySettingsUpdate>();
            if (body == null)
                return Results.BadRequest(new { error = "invalid_body", message = "Expected JSON body" });

            var cap = config.Capabilities[slug];
            if (body.DefaultNodeId.ValueKind != JsonValueKind.Undefined)
            {
                if (nodes is null || !CanSetDefaultNode(ctx.User))
                    return Results.Json(new { error = "forbidden", message = "Only a signed-in administrator can change a capability's default node." }, statusCode: 403);
                if (body.DefaultNodeId.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    return Results.BadRequest(new { error = "invalid_default_node", message = "Expected a node ID or null." });

                var requested = body.DefaultNodeId.ValueKind == JsonValueKind.String ? body.DefaultNodeId.GetString() : null;
                var session = slug == UnifiedSessionEndpoints.SessionCapability;
                if (session && (requested is null || string.Equals(requested, "automatic", StringComparison.OrdinalIgnoreCase)))
                    requested = nodes.LocalNodeId;
                var node = requested is null ? null : nodes.Find(requested);
                if (requested is not null
                    && (node is null || node.Status == NodeStatus.Revoked
                        || !NodeAccess.AutomaticCandidates(ctx.User, nodes).Any(candidate => candidate.Id == node.Id)))
                    return Results.NotFound(new { error = "node_not_found", message = "The node is unavailable for placement." });
                if (session && node!.Id != NodeAccess.SessionDefault(ctx.User, nodes, node.Id))
                    return Results.Json(new { error = "provider_unavailable_on_node", message = "This node cannot run AI sessions." }, statusCode: 422);

                cap.DefaultNodeId = node?.Id;
            }

            if (body.ActiveProvider != null)
            {
                cap.ActiveProvider = body.ActiveProvider;
                var entry = _registry.Get(slug);
                if (entry != null)
                    entry.DefaultProviderName = body.ActiveProvider;
            }

            configManager.Save();
            if (body.ActiveProvider != null) _ = _providerConfig.RefreshAsync();
            return Results.Ok(new
            {
                message = $"Capability '{slug}' settings updated", slug, cap.ActiveProvider,
                defaultNodeId = body.DefaultNodeId.ValueKind != JsonValueKind.Undefined ? cap.DefaultNodeId : null,
            });
        })
            .WithParam("activeProvider", "string", description: "Provider name to make the capability's default", location: ParamLocation.Body)
            .WithParam("defaultNodeId", "string", description: "Preferred node for work without a node. Null restores node zero for AI sessions and Automatic for jobs.", location: ParamLocation.Body);

        endpoints.MapGet("/settings/capability/{slug}/provider/{providerName}", "Current settings for one provider of a capability (secrets redacted). Accepts the config provider name or a provider entity slug", (string slug, string providerName) =>
        {
            var config = configManager.Config;
            if (!config.Capabilities.TryGetValue(slug, out var cap))
                return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found" });

            var resolved = _providerConfig.ResolveProviderName(cap, providerName);
            if (resolved == null || !cap.Providers.TryGetValue(resolved, out var provider))
                return Results.NotFound(new { error = "not_found", message = $"Provider '{providerName}' not found in capability '{slug}'" });

            return Results.Ok(new { slug, providerName = resolved, values = SanitizeProvider(provider) });
        });

        endpoints.MapPut("/settings/capability/{slug}/provider/{providerName}", "Update provider settings for a capability", async (HttpContext ctx, string slug, string providerName) =>
        {
            var config = configManager.Config;
            if (!config.Capabilities.TryGetValue(slug, out var cap))
                return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found" });

            // The kernel relays by provider ENTITY slug (tts-local), which need not
            // match the config provider name (local-wsl) -- resolve via entities.
            var resolvedName = _providerConfig.ResolveProviderName(cap, providerName);
            if (resolvedName == null || !cap.Providers.TryGetValue(resolvedName, out var provider))
                return Results.NotFound(new { error = "not_found", message = $"Provider '{providerName}' not found in capability '{slug}'" });
            providerName = resolvedName;

            var body = await ctx.Request.ReadFromJsonAsync<ProviderSettingsUpdate>();
            if (body == null)
                return Results.BadRequest(new { error = "invalid_body", message = "Expected JSON body" });
            if (body.ApiKey != null)
                return Results.Conflict(new
                {
                    error = "secret_owned_by_redleaf",
                    message = "Provider API keys must be replaced through the provider entity secret endpoint.",
                });

            if (body.WslDistro != null) provider.WslDistro = body.WslDistro;
            if (body.VenvPath != null) provider.VenvPath = body.VenvPath;
            if (body.ServerPath != null) provider.ServerPath = body.ServerPath;
            if (body.BackendPort.HasValue) provider.BackendPort = body.BackendPort.Value;
            if (body.Model != null) provider.Model = body.Model;
            if (body.Endpoint != null) provider.Endpoint = body.Endpoint;
            if (body.ModelRevision != null) provider.ModelRevision = body.ModelRevision;
            if (body.CalibrationRevision != null) provider.CalibrationRevision = body.CalibrationRevision;
            if (body.TimeoutSeconds.HasValue) provider.TimeoutSeconds = body.TimeoutSeconds.Value;
            if (body.LaunchCommand != null) provider.LaunchCommand = body.LaunchCommand;
            if (body.VoicesBasePath != null) provider.VoicesBasePath = body.VoicesBasePath;
            if (body.HealthEndpoint != null) provider.HealthEndpoint = body.HealthEndpoint;
            if (body.StartupTimeoutSeconds.HasValue) provider.StartupTimeoutSeconds = body.StartupTimeoutSeconds.Value;
            if (body.PodId != null) provider.PodId = body.PodId;
            if (body.GpuCount.HasValue) provider.GpuCount = body.GpuCount.Value;
            if (body.AutoStopOnExit.HasValue) provider.AutoStopOnExit = body.AutoStopOnExit.Value;

            if (body.Extra != null)
            {
                provider.Extra ??= new Dictionary<string, object?>();
                foreach (var kvp in body.Extra)
                    provider.Extra[kvp.Key] = kvp.Value;
            }

            // The settings UI writes through this endpoint (via the kernel proxy)
            // without touching entities, so config.json must keep persisting edits or
            // they evaporate on restart. The entity sync overlays on the next boot.
            configManager.Save();
            _ = _providerConfig.RefreshAsync();
            return Results.Ok(new { message = $"Provider '{providerName}' settings updated", slug, providerName, provider = SanitizeProvider(provider) });
        })
            .WithParam("wslDistro", "string", description: "WSL distribution to run the backend in", location: ParamLocation.Body)
            .WithParam("venvPath", "string", description: "Python virtualenv path", location: ParamLocation.Body)
            .WithParam("serverPath", "string", description: "Backend server path", location: ParamLocation.Body)
            .WithParam("backendPort", "integer", description: "Port the backend listens on", location: ParamLocation.Body)
            .WithParam("model", "string", description: "Default model for the provider", location: ParamLocation.Body)
            .WithParam("endpoint", "string", description: "Private-local endpoint for a structured inference provider", location: ParamLocation.Body)
            .WithParam("modelRevision", "string", description: "Immutable model revision", location: ParamLocation.Body)
            .WithParam("calibrationRevision", "string", description: "Calibration identity for model output", location: ParamLocation.Body)
            .WithParam("timeoutSeconds", "integer", description: "Provider request timeout in seconds", location: ParamLocation.Body)
            .WithParam("launchCommand", "string", description: "Managed local provider launch command", location: ParamLocation.Body)
            .WithParam("voicesBasePath", "string", description: "Base path for TTS voice files", location: ParamLocation.Body)
            .WithParam("healthEndpoint", "string", description: "Health-check endpoint path", location: ParamLocation.Body)
            .WithParam("startupTimeoutSeconds", "integer", description: "Seconds to wait for the backend to become healthy", location: ParamLocation.Body)
            .WithParam("podId", "string", description: "RunPod pod ID", location: ParamLocation.Body)
            .WithParam("gpuCount", "integer", description: "Number of GPUs to request (RunPod)", location: ParamLocation.Body)
            .WithParam("autoStopOnExit", "boolean", description: "Stop the pod when RedCompute exits (RunPod)", location: ParamLocation.Body)
            .WithParam("extra", "object", description: "Provider-specific key/value settings merged into the provider's Extra map", location: ParamLocation.Body);
    }

    private static object SanitizeProvider(ProviderConfig p)
    {
        return new
        {
            p.Type,
            p.WslDistro,
            p.VenvPath,
            p.ServerPath,
            p.BackendPort,
            p.Model,
            p.Endpoint,
            p.ModelRevision,
            p.CalibrationRevision,
            p.TimeoutSeconds,
            p.LaunchCommand,
            p.VoicesBasePath,
            p.HealthEndpoint,
            p.StartupTimeoutSeconds,
            apiKey = string.IsNullOrEmpty(p.ApiKey) ? null : "***",
            p.PodId,
            p.GpuCount,
            p.AutoStopOnExit,
            p.Extra
        };
    }

    private static string GetConfigPath() => ComputeStorage.Current.ConfigFile;

    internal static bool IsRedLeafService(ClaimsPrincipal user)
        => user.Identity?.IsAuthenticated == true
            && string.Equals(user.FindFirst("sub")?.Value, "service:redleaf", StringComparison.Ordinal)
            && string.Equals(user.FindFirst("client_id")?.Value, "redleaf", StringComparison.Ordinal);

    private class GeneralSettingsUpdate
    {
        public int? ApiPort { get; set; }
        public string? LogLevel { get; set; }
    }

    internal static bool CanEditAcp(HttpContext ctx) =>
        ComputeResourceAccess.IsPersonPresent(ctx) && CanSetDefaultNode(ctx.User);

    private static void MapAcpProfiles(EndpointRegistry endpoints, ProviderConfigService config)
    {
        const string route = "/ai-session/acp-profiles";
        endpoints.MapGet(route, "List this administrator's local ACP launch profiles.", async (HttpContext ctx) =>
        {
            if (!CanEditAcp(ctx)) return Results.StatusCode(403);
            if (!await config.CheckAcpExtensionAsync(ctx.RequestAborted) || config.LocalAcp is not { } acp)
                return Results.StatusCode(503);
            var owner = NodeAccess.Subject(ctx.User);
            return Results.Json(acp.Profiles.Where(p => p.Owner == owner));
        });
        endpoints.MapPost(route + "/{action}", "Test, save or restore a local ACP profile. Requires a signed-in administrator.",
            async (HttpContext ctx, string action) =>
        {
            if (!CanEditAcp(ctx)) return Results.StatusCode(403);
            if (!await config.CheckAcpExtensionAsync(ctx.RequestAborted) || config.LocalAcp is not { } acp)
                return Results.StatusCode(503);
            if (action is not ("test" or "save" or "restore")) return Results.NotFound();
            if (ctx.Request.ContentLength > 65536 || !ctx.Request.HasJsonContentType()) return Results.BadRequest();
            try
            {
                var draft = await ctx.Request.ReadFromJsonAsync<AcpProfile>(ctx.RequestAborted);
                if (draft is null) return Results.BadRequest();
                if (action == "test") return Results.Json(await acp.ProbeAsync(draft.Launch, ctx.RequestAborted));
                return Results.Json(await acp.SaveAsync(draft, NodeAccess.Subject(ctx.User)!, action == "restore", ctx.RequestAborted));
            }
            catch (JsonException) { return Results.BadRequest(); }
            catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
            catch (InvalidOperationException) { return Results.Conflict(new { message = "Reopen Providers and try again." }); }
        });
    }

    private static bool CanSetDefaultNode(ClaimsPrincipal caller)
        => NodeAccess.Subject(caller) is not null
            && ExecutionIdentityClaims.ReadRoles(caller).Contains("admin", StringComparer.OrdinalIgnoreCase);

    private class CapabilitySettingsUpdate
    {
        public string? ActiveProvider { get; set; }
        public JsonElement DefaultNodeId { get; set; }
    }

    private class ProviderSettingsUpdate
    {
        public string? WslDistro { get; set; }
        public string? VenvPath { get; set; }
        public string? ServerPath { get; set; }
        public int? BackendPort { get; set; }
        public string? Model { get; set; }
        public string? Endpoint { get; set; }
        public string? ModelRevision { get; set; }
        public string? CalibrationRevision { get; set; }
        public int? TimeoutSeconds { get; set; }
        public string? LaunchCommand { get; set; }
        public string? VoicesBasePath { get; set; }
        public string? HealthEndpoint { get; set; }
        public int? StartupTimeoutSeconds { get; set; }
        public string? ApiKey { get; set; }
        public string? PodId { get; set; }
        public int? GpuCount { get; set; }
        public bool? AutoStopOnExit { get; set; }
        public Dictionary<string, object?>? Extra { get; set; }
    }
}
