using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services;
using RedCompute.App.Services.SessionBindings;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

public static partial class VoiceSessionEndpoints
{
    // How long one token is good for, not how long a call may last: it is renewed while the call runs.
    private static readonly TimeSpan CallbackTokenLifetime = TimeSpan.FromMinutes(20);

    public static void Map(EndpointRegistry endpoints, CapabilityRegistry registry,
        VoiceSessionCoordinator coordinator, Func<HttpContext, string, bool>? boundSessionSupportsExactTurnResults = null,
        QualityModeService? qualityModes = null, VoiceCallRecordStore? callRecords = null)
    {
        var relayTickets = new VoiceRelayTickets();
        MapRelayCredentials(endpoints, registry, relayTickets);
        MapRoomSpeech(endpoints, registry, coordinator);

        endpoints.MapGet("/voice-session/options", "List local Voice Session and speech provider choices", async (HttpContext ctx) =>
        {
            NoStore(ctx);
            return Results.Ok(await VoiceCallOptions.ReadAsync(registry, ctx.RequestAborted, qualityModes));
        });

        endpoints.MapPost("/voice-session/sessions", "Create a Leaf Voice device or room session", async (HttpContext ctx) =>
        {
            NoStore(ctx);
            JsonElement body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted); }
            catch { return Error(400, "invalid_body", "Request body must be valid JSON"); }
            var offerSdp = String(body, "offerSdp");
            var discussionId = String(body, "discussionId");
            var aiSessionId = String(body, "aiSessionId");
            var instructions = String(body, "instructions");
            var roomAgentName = String(body, "roomAgentName");
            if ((string.IsNullOrWhiteSpace(offerSdp) && string.IsNullOrWhiteSpace(roomAgentName))
                || string.IsNullOrWhiteSpace(discussionId) || string.IsNullOrWhiteSpace(aiSessionId)
                || string.IsNullOrWhiteSpace(instructions))
                return Error(400, "missing_fields", "An SDP offer or room Agent name, a discussion, an AI session and instructions are required");
            if (roomAgentName is not null && (roomAgentName.Length > 100 || !string.IsNullOrWhiteSpace(offerSdp)))
                return Error(400, "invalid_room_call", "A room call uses one Agent name and no SDP offer");

            if (CapabilityPreflight.FindEntry(registry, "voice-session", out var capability) is { } failure)
                return Error(failure.Status, failure.Code, failure.Message);
            var requestedProvider = String(body, "provider");
            var backend = ResolveProvider(capability!, requestedProvider);
            var hasRelayTicket = body.TryGetProperty("relayTicket", out var ticketValue)
                && ticketValue.ValueKind != JsonValueKind.Null;
            VoiceRelayScope? relayScope = null;
            string? relayTicket = null;
            if (hasRelayTicket)
            {
                relayTicket = String(body, "relayTicket");
                if (relayTicket is not { Length: 64 })
                    return Error(400, "invalid_relay_ticket", "A valid relay ticket is required");
                relayScope = VoiceRelayScope.Resolve(ctx, "/voice-session/sessions", discussionId!);
                if (relayScope is null) return RelayIdentityRequired();
                if (backend is not IVoiceRelayProvider
                    || (requestedProvider is null && body.TryGetProperty("provider", out var suppliedProvider)
                        && suppliedProvider.ValueKind != JsonValueKind.Null))
                    return InvalidRelayTicket();
            }
            if (backend is not IVoiceSessionProvider provider)
                return Error(503, "provider_not_configured", "No voice-session provider is configured");
            if (roomAgentName is not null)
            {
                if (hasRelayTicket || provider is not IVoiceRoomSessionProvider)
                    return Error(422, "room_transport_unsupported", "Choose Leaf Voice for a room call");
                if (VoiceRelayScope.Resolve(ctx, "/voice-session/sessions", discussionId!) is null)
                    return Error(403, "room_identity_required", "A signed Nova identity for this discussion is required");
            }
            var listeningLanguage = String(body, "listeningLanguage");
            var replyLanguage = String(body, "replyLanguage");
            var avatarMode = String(body, "avatarMode");
            if (avatarMode is not null && !VoiceCallSettingsUpdate.IsAvatarMode(avatarMode))
                return Error(422, "invalid_avatar_mode", "Select a supported avatar mode");
            if ((listeningLanguage is not null && (provider is not IVoicePipelineOptions
                    || !VoiceSessionLanguages.CanListen(listeningLanguage)))
                || (replyLanguage is not null && VoiceSessionLanguages.ReplyName(replyLanguage) is null))
                return Error(422, "unsupported_voice_language", "Select a language supported by this call provider");

            var voice = String(body, "voice");
            if (String(body, "speechProvider") is { } speechProvider)
            {
                if (provider is not IVoicePipelineOptions pipeline || !VoiceId.IsValid(voice))
                    return Error(422, "invalid_voice_selection", "Select a speech provider and voice supported by this call provider");
                if (VoiceCallOptions.ResolveSpeech(registry, pipeline, speechProvider) is not { } speech)
                    return Error(422, "speech_provider_unavailable", "Allow a live speech provider in Voice Pipeline settings");
                var choices = await VoiceCallOptions.ReadAsync(registry, ctx.RequestAborted);
                var selected = choices.Providers.FirstOrDefault(option => option.Id == provider.VoiceProviderId);
                var issue = selected?.UnavailableReason ?? await VoiceCallOptions.UnavailableAsync(registry, "tts", speech.Backend, ctx.RequestAborted);
                if (issue is not null) return Error(503, "voice_provider_unavailable", issue);
                voice = $"{speech.Reference}/{voice}";
            }

            var hasTalkTier = body.TryGetProperty("talkQualityTier", out var talkTierValue);
            var talkTier = String(body, "talkQualityTier");
            if (hasTalkTier && talkTierValue.ValueKind != JsonValueKind.Null && !VoiceId.IsValid(talkTier))
                return Error(422, "invalid_talk_quality", "Select a valid Talk quality mode.");

            var provenance = JobProvenanceHttp.Resolve(ctx, "/voice-session/sessions");
            var callbackAccessToken = SessionExecutionToken.IssueRenewing(
                ctx, provider.VoiceProviderId, provider.VoiceProviderId, CallbackTokenLifetime);
            if (string.IsNullOrWhiteSpace(callbackAccessToken?.Invoke()))
                return Error(401, "execution_identity_required",
                    "Voice sessions require a signed execution identity for durable callbacks");
            try
            {
                bool supportsExactResults = provider.SupportsExactTurnResults
                    && (boundSessionSupportsExactTurnResults?.Invoke(ctx, aiSessionId!) ?? false);
                VoiceInferenceTarget? talkTarget = null;
                if (hasTalkTier && provider is IVoicePipelineOptions && provider.InferenceTarget is { } configured)
                {
                    talkTarget = VoiceCallOptions.ResolveTalkTarget(registry, qualityModes, configured,
                        talkTier ?? VoiceCallOptions.DefaultTalkQualityTier);
                    if (talkTier is not null && talkTarget is null)
                        return Error(422, "talk_quality_unavailable", "Choose a Talk quality mode supported by this call provider.");
                }

                VoiceIceServer? relay = null;
                if (relayScope is not null)
                {
                    ctx.RequestAborted.ThrowIfCancellationRequested();
                    var relayProvider = (IVoiceRelayProvider)backend!;
                    if (!relayProvider.RelayAvailable) return RelayUnavailable();
                    relay = relayTickets.Consume(relayTicket!, relayScope, relayProvider);
                    if (relay is null) return InvalidRelayTicket();
                }
                var capabilityProviderName = capability!.Providers
                    .FirstOrDefault(entry => ReferenceEquals(entry.Value, backend)).Key;
                var admission = await coordinator.CreateAsync(provider, new(
                    offerSdp ?? "", String(body, "model") ?? provider.DefaultModel,
                    voice ?? provider.DefaultVoice, instructions!, discussionId!, aiSessionId!, provenance,
                    History(body), callbackAccessToken, listeningLanguage, replyLanguage,
                    body.TryGetProperty("acceptsExactTurnResults", out var acceptsExact)
                        && acceptsExact.ValueKind == JsonValueKind.True)
                    {
                        RelayIceServer = relay,
                        RoomAgentName = roomAgentName,
                        TalkInferenceTarget = talkTarget,
                        AvatarMode = avatarMode,
                        TalkPersona = String(body, "talkPersona"),
                        TalkMood = String(body, "talkMood"),
                        TalkHistoryEndedAt = HistoryEndedAt(body),
                        TalkContinuity = History(body, "talkContinuity"),
                        AcceptsParallelConversation = body.TryGetProperty("acceptsParallelConversation", out var parallel)
                            && parallel.ValueKind == JsonValueKind.True,
                        CapabilityProviderName = capabilityProviderName,
                    },
                    ctx.RequestAborted, supportsExactResults);
                return Results.Json(new
                {
                    id = admission.Session.Id,
                    provider = admission.Session.Provider,
                    model = admission.Session.Model,
                    voice = admission.Session.Voice,
                    state = admission.Session.State,
                    supportsDelegationCancellation = provider.SupportsDelegationCancellation,
                    supportsExactTurnResults = admission.SupportsExactTurnResults,
                    parallelConversation = admission.ParallelConversation,
                    answerSdp = admission.AnswerSdp,
                }, statusCode: StatusCodes.Status201Created);
            }
            catch (VoiceRelayCandidateException)
            {
                return Error(502, "relay_candidate_unavailable", "The native voice peer could not gather a TURN relay candidate");
            }
            catch (ArgumentException) when (hasRelayTicket)
            {
                return Error(400, "invalid_relay_offer", "A valid WebRTC offer with a TURN relay candidate and Opus audio is required");
            }
            catch (Exception) when (hasRelayTicket)
            {
                return Error(502, "voice_provider_failed", "The voice provider could not create the relay session");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("API key", StringComparison.OrdinalIgnoreCase))
            {
                return Error(503, "provider_not_configured", "OpenAI Live needs a vaulted project API key");
            }
            catch (ArgumentException ex) { return Error(400, "invalid_request", ex.Message); }
            catch (Exception)
            {
                return Error(502, "voice_provider_failed", "The voice provider could not create the session");
            }
        })
            .WithParam("relayTicket", "string", location: ParamLocation.Body,
                description: "Optional single-use ticket from /voice-session/relay-credentials.")
            .WithParam("talkQualityTier", "string", location: ParamLocation.Body,
                description: "Selects the call's tool-free inference tier. Null uses Fast where available; omission uses provider settings.")
            .WithParam("acceptsExactTurnResults", "boolean", defaultValue: false, location: ParamLocation.Body,
                description: "The client consumes exact queue-turn results. Admission reports supportsExactTurnResults.");

        MapCallRecords(endpoints, callRecords);

        endpoints.MapGet("/voice-session/sessions/{id}/room-media", "Connect an authorized room's media to Leaf Voice",
            async (HttpContext ctx, string id) =>
            {
                NoStore(ctx);
                const string route = "/voice-session/sessions/{id}/room-media";
                var discussion = ctx.Request.Query["discussionId"].ToString();
                if (VoiceRelayScope.Resolve(ctx, route, discussion) is not { } scope
                    || coordinator.BindRoomMedia(id, scope) is not { } connect)
                    return Results.NotFound();
                if (!ctx.WebSockets.IsWebSocketRequest) return Results.BadRequest();
                using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
                if (!await connect(socket, ctx.RequestAborted) && socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Room media already connected", ctx.RequestAborted);
                return Results.Empty;
            });

        endpoints.MapGet("/voice-session/sessions/{id}", "Get safe voice-session lifecycle state", (HttpContext ctx, string id) =>
        {
            NoStore(ctx);
            var snapshot = coordinator.Get(id, UserInfoHelper.ResolveUserId(ctx), IsTrustedInfrastructure(ctx));
            return snapshot is null ? Results.NotFound(new { error = "not_found" }) : Results.Json(snapshot);
        });

        endpoints.MapPost("/voice-session/sessions/{id}/delegations/{delegationId}/update",
            "Return a verified Nova progress or result update to a client-owned voice delegation",
            async (HttpContext ctx, string id, string delegationId) =>
        {
            NoStore(ctx);
            JsonElement body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted); }
            catch { return Error(400, "invalid_body", "Request body must be valid JSON"); }
            var eventId = String(body, "eventId");
            var kind = String(body, "kind");
            var content = String(body, "content");
            if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(kind)
                || string.IsNullOrWhiteSpace(content) || content.Length > 4_000)
                return Error(400, "invalid_update", "eventId, kind and content (up to 4000 characters) are required");
            try
            {
                var updated = await coordinator.UpdateDelegationAsync(id, delegationId,
                    new(eventId!, kind!, content!), UserInfoHelper.ResolveUserId(ctx), IsTrustedInfrastructure(ctx),
                    ctx.RequestAborted);
                return updated ? Results.Ok(new { updated = true }) : Results.NotFound(new { error = "not_found" });
            }
            catch (ArgumentException ex) { return Error(400, "invalid_update", ex.Message); }
            catch (Exception) { return Error(502, "voice_provider_failed", "The voice provider could not accept the update"); }
        });

        endpoints.MapPost("/voice-session/sessions/{id}/updates",
            "Deliver an unsolicited backend message to a voice session: speak it in the agent's voice when the conversation is quiet, or add it as context. Idempotent by updateId",
            async (HttpContext ctx, string id) =>
        {
            NoStore(ctx);
            JsonElement body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted); }
            catch { return Error(400, "invalid_body", "Request body must be valid JSON"); }
            var updateId = String(body, "updateId");
            var mode = String(body, "mode");
            var content = String(body, "content");
            if (string.IsNullOrWhiteSpace(updateId) || updateId.Length > 200
                || !VoiceBackendUpdateModes.IsKnown(mode)
                || string.IsNullOrWhiteSpace(content) || content.Length > 4_000)
                return Error(400, "invalid_update",
                    "updateId (up to 200 characters), mode (speak, context, activity or hint) and content (up to 4000 characters) are required");
            try
            {
                var outcome = await coordinator.UpdateBackendAsync(id, updateId!, mode!, content!,
                    UserInfoHelper.ResolveUserId(ctx), IsTrustedInfrastructure(ctx), ctx.RequestAborted);
                return outcome switch
                {
                    VoiceBackendUpdateOutcome.NotFound => Results.NotFound(new { error = "not_found" }),
                    VoiceBackendUpdateOutcome.Unsupported => Error(501, "voice_update_unsupported",
                        "The voice provider does not accept backend updates"),
                    VoiceBackendUpdateOutcome.Closed => Error(409, "voice_session_closed",
                        "The voice session is closing or closed"),
                    VoiceBackendUpdateOutcome.Queued => Results.Json(
                        new { accepted = true, delivery = "queued" }, statusCode: StatusCodes.Status202Accepted),
                    VoiceBackendUpdateOutcome.Duplicate => Results.Ok(new { accepted = true, delivery = "duplicate" }),
                    _ => Results.Ok(new { accepted = true, delivery = "sent" }),
                };
            }
            catch (ArgumentException ex) { return Error(400, "invalid_update", ex.Message); }
            catch (Exception) { return Error(502, "voice_provider_failed", "The voice provider could not accept the update"); }
        })
            .WithRequestBody(new
            {
                type = "object",
                required = new[] { "updateId", "mode", "content" },
                properties = new
                {
                    updateId = new { type = "string", maxLength = 200,
                        description = "Stable idempotency key, e.g. the canonical messageUid. Repeats are accepted without redelivery." },
                    mode = new { type = "string", @enum = new[] { "speak", "context" },
                        description = "speak: convey it aloud once nobody is speaking. context: add it silently." },
                    content = new { type = "string", maxLength = 4000 },
                },
            })
            .WithResponse(new
            {
                type = "object",
                properties = new
                {
                    accepted = new { type = "boolean" },
                    delivery = new { type = "string", @enum = new[] { "sent", "queued", "duplicate" } },
                },
            });

        endpoints.MapPost("/voice-session/sessions/{id}/voice", "Change the pipeline voice for subsequent replies", async (HttpContext ctx, string id) =>
        {
            NoStore(ctx);
            JsonElement body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ctx.RequestAborted); }
            catch { return Error(400, "invalid_body", "Request body must be valid JSON"); }
            var voice = String(body, "voice");
            if (!VoiceId.IsValid(voice)) return Error(422, "invalid_voice", "Select a valid voice ID");
            var result = await coordinator.SetNextVoiceAsync(id, voice!, UserInfoHelper.ResolveUserId(ctx),
                IsTrustedInfrastructure(ctx), ctx.RequestAborted);
            return result switch
            {
                VoiceBackendUpdateOutcome.NotFound => Results.NotFound(new { error = "not_found" }),
                VoiceBackendUpdateOutcome.Unsupported => Error(409, "reconnect_required", "Reconnect to change this provider's voice"),
                VoiceBackendUpdateOutcome.Closed => Error(409, "voice_session_closed", "The voice session is closed"),
                _ => Results.Ok(new { voice, effective = "next_reply" }),
            };
        });

        endpoints.MapPost("/voice-session/sessions/{id}/settings", "Update speech and avatar settings during one pipeline call", async (HttpContext ctx, string id) =>
        {
            NoStore(ctx);
            VoiceCallSettingsUpdate? update;
            try { update = await ctx.Request.ReadFromJsonAsync<VoiceCallSettingsUpdate>(ctx.RequestAborted); }
            catch (JsonException) { return Error(400, "invalid_body", "Request body must be valid JSON"); }
            if (update is not { IsValid: true })
                return Error(422, "invalid_voice_settings", "Select supported call settings");
            var result = await coordinator.SetCallSettingsAsync(id, update, UserInfoHelper.ResolveUserId(ctx),
                IsTrustedInfrastructure(ctx), ctx.RequestAborted);
            return result switch
            {
                VoiceBackendUpdateOutcome.NotFound => Results.NotFound(new { error = "not_found" }),
                VoiceBackendUpdateOutcome.Unsupported => Error(409, "reconnect_required", "This call provider applies speech settings on a new call"),
                VoiceBackendUpdateOutcome.Closed => Error(409, "voice_session_closed", "The voice session is closed"),
                _ => Results.Ok(new { effective = "next_turn" }),
            };
        });

        endpoints.MapPost("/voice-session/sessions/{id}/close", "Gracefully close a voice session", async (HttpContext ctx, string id) =>
        {
            NoStore(ctx);
            var closed = await coordinator.CloseAsync(id, UserInfoHelper.ResolveUserId(ctx), IsTrustedInfrastructure(ctx), ctx.RequestAborted);
            return closed ? Results.Ok(new { closed = true }) : Results.NotFound(new { error = "not_found" });
        });
    }

    internal const string CallRecordsRoute = "/voice-session/sessions";

    private static void MapCallRecords(EndpointRegistry endpoints, VoiceCallRecordStore? callRecords)
        => endpoints.MapGet(CallRecordsRoute,
            "List the caller's Leaf Voice call records, newest first: {items: VoiceCallRecord[], total}. Content-free "
            + "(no SDP, instructions, history, transcripts, voice prompts or tokens). A record is written at admission and "
            + "updated when the call connects, delegates, reports a provider error and, once, when it ends; calls a previous "
            + "process left open read closed with endReason host_restart. Scoped like GET /voice-session/sessions/{id}: the "
            + "call's beneficiary only. total counts the matches before limit. Live changes arrive as voice-session.updated.",
            (HttpContext ctx, int? limit, string? since) =>
            {
                NoStore(ctx);
                if (callRecords is null)
                    return Error(503, "voice_call_records_unavailable", "Voice call records are not available");
                if (limit is < 1)
                    return Error(400, "invalid_limit", "limit must be at least 1");
                if (!JobTimeRange.TryParse(since, null, out var range, out var rangeError))
                    return rangeError!;
                var (items, total) = callRecords.List(UserInfoHelper.ResolveUserId(ctx), IsTrustedInfrastructure(ctx),
                    range.Since, Math.Min(limit ?? VoiceCallRecordStore.DefaultListLimit, VoiceCallRecordStore.MaxListLimit));
                return Results.Json(new { items, total });
            })
            .WithParam("limit", "integer", description: "Most records to return, at most 5000.",
                defaultValue: VoiceCallRecordStore.DefaultListLimit, location: ParamLocation.Query)
            .WithParam("since", "string", description: "ISO 8601 instant: only calls created at or after it. A value with no offset is read as UTC.",
                location: ParamLocation.Query)
            .WithResponse(new
            {
                type = "object",
                properties = new
                {
                    items = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                id = new { type = "string", description = "The voice session id" },
                                provider = new { type = "string", description = "The provider's name under voice-session, as /status lists it" },
                                model = new { type = new[] { "string", "null" } },
                                isRoom = new { type = "boolean" },
                                discussionId = new { type = new[] { "string", "null" } },
                                originApp = new { type = new[] { "string", "null" } },
                                status = new { type = "string", @enum = new[] { "connecting", "active", "closed", "failed" } },
                                createdAt = new { type = "string", format = "date-time" },
                                connectedAt = new { type = new[] { "string", "null" }, format = "date-time" },
                                closedAt = new { type = new[] { "string", "null" }, format = "date-time" },
                                durationMs = new { type = new[] { "integer", "null" }, description = "connectedAt to closedAt" },
                                endReason = new
                                {
                                    type = new[] { "string", "null" },
                                    description = "client_close, peer_closed, provider_error, idle_timeout, admission_failed, "
                                        + "admission_cancelled, watchdog_failed, host_shutdown or host_restart; "
                                        + "max_lifetime only on calls recorded before the duration limit was removed",
                                },
                                errorCode = new { type = new[] { "string", "null" } },
                                delegationCount = new { type = "integer" },
                            },
                        },
                    },
                    total = new { type = "integer", description = "Matches before limit" },
                },
            });

    internal static bool BoundSessionSupportsExactTurnResults(HttpContext context, string sessionId,
        SessionBindingCommands bindings, INodeRegistry? nodes, IJobTracker? jobs)
    {
        // Find resolves the current committed binding, including local rebinding, and does not
        // return a provider for remote runtimes whose transcript proof is not carried by this host.
        var (provider, session) = bindings.Find(sessionId);
        if (session is null || session.Id != sessionId
            || provider?.Capabilities.HasFlag(SessionCapabilities.ExactTurnResults) != true)
            return false;
        if (session.NodeId is { } node && node != INodeRegistry.LocalAlias
            && node != nodes?.LocalNodeId && node != nodes?.LegacyNodeId)
            return false;
        return ComputeResourceAccess.CanReadSession(context, session,
            session.Confidential && session.JobId is { } jobId ? jobs?.GetJob(jobId) : null);
    }

    /// <summary>The optional ISO 8601 <c>talkHistoryEndedAt</c>; anything unparseable is absent.</summary>
    internal static DateTimeOffset? HistoryEndedAt(JsonElement body)
        => String(body, "talkHistoryEndedAt") is { } text
            && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private static string? String(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static IReadOnlyList<VoiceHistoryMessage> History(JsonElement body, string property = "history")
    {
        if (!body.TryGetProperty(property, out var history) || history.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<VoiceHistoryMessage>();
        var characters = 0;
        foreach (var item in history.EnumerateArray())
        {
            var role = String(item, "role");
            var content = String(item, "content")?.Trim();
            if (role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(content)) continue;
            if (content.Length > 8_000) content = content[..8_000];
            if (characters + content.Length > 24_000) break;
            result.Add(new(role, content));
            characters += content.Length;
            if (result.Count == 24) break;
        }
        return result;
    }

    private static bool IsTrustedInfrastructure(HttpContext ctx)
        => string.Equals(ctx.User.FindFirst("client_id")?.Value, "redleaf", StringComparison.OrdinalIgnoreCase)
            && string.Equals(ctx.User.FindFirst("compute_provenance")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    private static IResult Error(int status, string code, string message)
        => Results.Json(new { error = code, message }, statusCode: status);

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.Pragma = "no-cache";
    }
}
