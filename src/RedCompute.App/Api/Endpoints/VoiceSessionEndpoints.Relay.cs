using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

public static partial class VoiceSessionEndpoints
{
    internal const string RelayCredentialsRoute = "/voice-session/relay-credentials";

    private static IBackendProvider? ResolveProvider(CapabilityEntry entry, string? reference)
        => reference is null ? entry.ActiveProvider : CapabilityPreflight.FindProviderByReference(entry, reference);

    private static void MapRelayCredentials(EndpointRegistry endpoints, CapabilityRegistry registry, VoiceRelayTickets tickets)
        => endpoints.MapPost(RelayCredentialsRoute, "Prepare temporary TURN credentials for a discussion voice call",
            async (HttpContext ctx) =>
            {
                NoStore(ctx);
                JsonElement body;
                try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted); }
                catch (Exception) { return Error(400, "invalid_body", "Request body must be valid JSON"); }
                var discussionId = String(body, "discussionId");
                var reference = String(body, "provider");
                if (string.IsNullOrWhiteSpace(discussionId) || string.IsNullOrWhiteSpace(reference))
                    return Error(400, "missing_fields", "discussionId and provider are required");
                var scope = VoiceRelayScope.Resolve(ctx, RelayCredentialsRoute, discussionId);
                if (scope is null) return RelayIdentityRequired();
                var supportsAlternateTurnPorts = false;
                if (body.TryGetProperty("supportsAlternateTurnPorts", out var alternatePorts))
                {
                    if (alternatePorts.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Error(400, "invalid_body", "supportsAlternateTurnPorts must be a boolean");
                    supportsAlternateTurnPorts = alternatePorts.GetBoolean();
                }
                if (CapabilityPreflight.FindEntry(registry, "voice-session", out var entry) is { } failure)
                    return Error(failure.Status, failure.Code, failure.Message);
                if (ResolveProvider(entry!, reference) is not IVoiceRelayProvider provider)
                    return Error(422, "relay_unsupported", "The requested voice provider does not support TURN relay");
                if (!provider.RelayAvailable) return RelayUnavailable();
                if (!tickets.TryReserveIssuance(scope))
                    return Error(429, "relay_rate_limited", "Too many TURN credential requests. Try again shortly");
                try
                {
                    var credentials = await provider.MintRelayCredentialsAsync(supportsAlternateTurnPorts, ctx.RequestAborted);
                    ctx.RequestAborted.ThrowIfCancellationRequested();
                    var (relayTicket, expiresAt) = tickets.Issue(scope, provider, credentials);
                    return Results.Ok(new { relayTicket, iceServers = new[] { credentials.Browser }, expiresAt });
                }
                catch (Exception)
                {
                    return Error(502, "relay_mint_failed", "The voice provider could not prepare TURN credentials");
                }
            })
            .WithParam("discussionId", "string", required: true, location: ParamLocation.Body)
            .WithParam("provider", "string", required: true, location: ParamLocation.Body)
            .WithParam("supportsAlternateTurnPorts", "boolean", required: false, location: ParamLocation.Body,
                description: "Opt in to additional provider-approved browser TURN routes.");

    private static IResult RelayIdentityRequired()
        => Error(403, "relay_identity_required", "A signed Nova Agent identity for this discussion is required");

    private static IResult InvalidRelayTicket()
        => Error(409, "invalid_relay_ticket", "The relay ticket is expired, spent, or does not match this call");

    private static IResult RelayUnavailable()
        => Error(503, "relay_unavailable", "TURN relay is unavailable for this voice provider");
}
