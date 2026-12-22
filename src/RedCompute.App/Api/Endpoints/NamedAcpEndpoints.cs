using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

internal static class NamedAcpEndpoints
{
    internal static string? InteractiveOwner(HttpContext ctx)
    {
        if (NodeAccess.Subject(ctx.User) is not { } subject || ctx.Request.Headers.ContainsKey(ProvenanceCapture.HeaderName))
            return null;
        if (ComputeResourceAccess.IsPersonPresent(ctx)) return subject;
        try
        {
            return ExecutionJobProvenance.TryResolve(ctx, "/ai-session/acp-agents", out var provenance)
                && NamedAcpAccess.AllowsAgent(provenance!, subject) ? subject : null;
        }
        catch (JobProvenanceValidationException) { return null; }
    }

    internal static void Map(EndpointRegistry endpoints, ProviderConfigService config)
    {
        const string route = "/ai-session/acp-agents";
        endpoints.MapGet(route, "List setup and model choices for the installation owner's local ACP agents.", async (HttpContext ctx) =>
        {
            if (InteractiveOwner(ctx) is not { } owner) return Results.StatusCode(403);
            if (config.NamedAcp is not { } runtime || await config.RefreshNamedAcpAsync(ctx.RequestAborted) is not { } catalog)
                return Results.StatusCode(503);
            if (catalog.OwnerId != owner) return Results.StatusCode(403);
            return Results.Json(catalog.Agents.Select(agent => Row(agent, runtime.GetSettings(agent.Launch))));
        });
        foreach (var (action, description) in new[]
        {
            ("probe", "Test an installed local ACP agent in a disposable session."),
            ("configure", "Set the ACP agent's enabled state and map quality tiers to advertised models."),
            ("restore", "Restore the ACP agent's previous configuration."),
        })
            endpoints.MapPost(route + "/{provider}/" + action, description,
                (HttpContext ctx, string provider) => EditAsync(ctx, provider, action, config));
    }

    private static async Task<IResult> EditAsync(HttpContext ctx, string provider, string action, ProviderConfigService config)
    {
        if (InteractiveOwner(ctx) is not { } owner) return Results.StatusCode(403);
        if (ctx.Request.ContentLength > 65536 || !ctx.Request.HasJsonContentType()) return Results.BadRequest();
        if (config.NamedAcp is not { } runtime || await config.RefreshNamedAcpAsync(ctx.RequestAborted) is not { } catalog)
            return Results.StatusCode(503);
        if (catalog.OwnerId != owner) return Results.StatusCode(403);
        if (catalog.Agents.FirstOrDefault(agent => agent.Launch.Provider == provider) is not { } agent)
            return Results.NotFound();
        try
        {
            var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted);
            if (!TryParse(action, body, out var version, out var enabled, out var modes)) return Results.BadRequest();
            var state = action switch
            {
                "probe" => await runtime.ProbeAsync(agent.Launch, ctx.RequestAborted),
                "configure" => runtime.Configure(agent.Launch, version, enabled, modes),
                _ => runtime.Restore(agent.Launch, version),
            };
            return Results.Json(Row(agent, state));
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (ArgumentException ex) { return Results.BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException) { return Results.Conflict(new { message = "The ACP agent settings changed. Reload Settings." }); }
    }

    private static SetupRow Row(NamedAcpAgent agent, NamedAcpSettings state) => new(agent.Launch.ExtensionId,
        agent.Launch.Provider, agent.Name, state.State, state.Models, state.Modes, state.Enabled, state.Version, state.CanRestore, state.Error);

    private sealed record SetupRow(string ExtensionId, string Provider, string Name, string State, AcpModel[] Models,
        Dictionary<string, string> Modes, bool Enabled, long Version, bool CanRestore,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error);

    internal static bool TryParse(string action, JsonElement body, out long version, out bool enabled, out Dictionary<string, string> modes)
    {
        version = 0;
        enabled = false;
        modes = new(StringComparer.OrdinalIgnoreCase);
        if (body.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in body.EnumerateObject())
        {
            if (!seen.Add(field.Name)) return false;
            switch (field.Name)
            {
                case "version" when action != "probe" && field.Value.ValueKind == JsonValueKind.Number
                    && field.Value.TryGetInt64(out version) && version > 0:
                    break;
                case "enabled" when action == "configure" && field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    enabled = field.Value.GetBoolean();
                    break;
                case "modes" when action == "configure" && field.Value.ValueKind == JsonValueKind.Object:
                    foreach (var mode in field.Value.EnumerateObject())
                        if (modes.Count == 32 || !Regex.IsMatch(mode.Name, @"\A[a-z0-9-]{1,64}\z")
                            || mode.Value.ValueKind != JsonValueKind.String || mode.Value.GetString() is not { Length: > 0 and <= 512 } id
                            || !modes.TryAdd(mode.Name, id)) return false;
                    break;
                default: return false;
            }
        }
        return seen.Count == (action == "probe" ? 0 : action == "configure" ? 3 : 1);
    }

    internal sealed record PickerProfile(long Version, Dictionary<string, string> Modes, string? Error, string Permissions,
        bool LocalOnly, string? NodeId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExtensionId = null);
}
