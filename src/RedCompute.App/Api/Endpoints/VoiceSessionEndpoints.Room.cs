using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

public static partial class VoiceSessionEndpoints
{
    internal const string RoomSpeechRoute = "/voice-session/room-speech";

    private static void MapRoomSpeech(EndpointRegistry endpoints, CapabilityRegistry registry,
        VoiceSessionCoordinator coordinator)
        => endpoints.MapPost(RoomSpeechRoute, "Process one bounded audio turn for an active Discord voice call",
            async (HttpContext ctx) =>
            {
                NoStore(ctx);
                var identity = RoomIdentity(ctx);
                if (identity is null) return Error(403, "room_identity_required", "A Discord call identity is required.");
                if (ctx.Request.ContentLength is not (> 0 and <= 1_400_000))
                    return Error(413, "invalid_length", "A bounded speech request is required.");
                JsonElement body;
                try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                { return Error(400, "invalid_body", "A JSON speech request is required."); }
                var callId = String(body, "callId");
                if (!Guid.TryParseExact(callId, "N", out _) ||
                    identity.Context.Count(r => r.Kind == "voice-call") != 1 ||
                    !identity.Context.Any(r => r.Kind == "voice-call" && r.Id == callId))
                    return Error(403, "wrong_call", "Invalid call context.");
                if (CapabilityPreflight.FindEntry(registry, "voice-session", out var entry) is { } failure)
                    return Error(failure.Status, failure.Code, failure.Message);
                if (ResolveProvider(entry!, "voice-pipeline") is not IRoomSpeechProvider provider
                    || provider is not IVoicePipelineOptions pipeline)
                    return Error(503, "room_unavailable", "Voice Pipeline is unavailable.");
                var speechId = String(body, "speechProvider");
                var voice = String(body, "voice");
                var listen = String(body, "listeningLanguage");
                var reply = String(body, "language");
                if (!VoiceId.IsValid(speechId) || !VoiceId.IsValid(voice)
                    || (listen != null && !VoiceSessionLanguages.CanListen(listen))
                    || (reply != null && VoiceSessionLanguages.ReplyName(reply) == null)
                    || VoiceCallOptions.ResolveSpeech(registry, pipeline, speechId!) is not { } speech)
                    return Error(422, "invalid_selection", "Select a supported speech provider, voice and language.");
                var operation = String(body, "operation");
                var text = String(body, "text");
                var data = String(body, "pcm");
                if (!ValidRoomTurn(operation, text, data))
                    return Error(422, "invalid_turn", "Invalid speech turn.");
                byte[]? pcm = null;
                if (data != null)
                {
                    try { pcm = Convert.FromBase64String(data); }
                    catch (FormatException) { return Error(422, "invalid_audio", "Expected base64 PCM."); }
                    if (pcm.Length is < 640 or > 960000 || pcm.Length % 640 != 0)
                        return Error(422, "invalid_audio", "Expected complete 20 ms frames of mono 16 kHz PCM.");
                }
                try
                {
                    var turn = new RoomSpeechTurn($"{speech.Reference}/{voice}", listen, reply, pcm, text);
                    var output = await coordinator.ProcessRoomTurnAsync(identity, provider, turn, ctx.RequestAborted);
                    return Results.Ok(output);
                }
                catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { throw; }
                catch (Exception) { return Error(503, "speech_unavailable", "The room speech provider could not complete this turn."); }
            });

    internal static bool ValidRoomTurn(string? operation, string? text, string? pcm) => operation switch
    {
        "check" => text == null && pcm == null,
        "listen" => text == null && pcm is { Length: > 0 and <= 1_280_000 },
        "speak" => !string.IsNullOrWhiteSpace(text) && text.Length <= 1000 && pcm == null,
        _ => false
    };

    internal static JobProvenance? RoomIdentity(HttpContext ctx)
    {
        if (ctx.User.Identity?.IsAuthenticated != true || ctx.User.Identity.AuthenticationType == "LocalDefault")
            return null;
        try
        {
            return ExecutionJobProvenance.TryResolve(ctx, RoomSpeechRoute, out var p) && p != null
                && p.Origin.App.Id == "leaf-discord" && p.Actor.Kind == "agent"
                && p.OnBehalfOf.Kind == "user" && Guid.TryParse(p.OnBehalfOf.Id, out _)
                && Guid.TryParse(p.Actor.EntityId, out _) ? p : null;
        }
        catch (JobProvenanceValidationException) { return null; }
    }
}
