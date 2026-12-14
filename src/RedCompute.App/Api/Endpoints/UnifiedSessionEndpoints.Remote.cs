using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Streams;
using RedCompute.App.Services;
using RedCompute.App.Services.Nodes;
using RedCompute.App.Services.Placement;
using RedCompute.Core.Providers;
using RedCompute.NodeLink;
using RedCompute.PluginSdk.Hosting;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

public static partial class UnifiedSessionEndpoints
{
    internal sealed partial class RemoteSessions(ControllerRemoteSessions controller, RedLeafSessionReader reader,
        RedLeafStreamClient streams, IJobTracker jobs, SessionInputQueueService queue)
    {
        internal async Task<IResult> StartAsync(HttpContext ctx, JsonElement body,
            Func<RemoteSessionPlacementPreview, JobProvenance, CancellationToken, Task> authorize,
            RemoteSessionStartOptions? resolved = null)
        {
            var ct = ctx.RequestAborted;
            string? startKey = null;
            try
            {
                var request = resolved ?? RemoteSessionStartRequest.Parse(body, RequestKey(ctx));
                startKey = request.IdempotencyKey;
                var provenance = await AuthorizedProvenanceAsync(ctx, "/ai-session/sessions");
                if (request.ValidateOnly)
                {
                    var preview = await controller.ValidateAsync(ctx.User, request.IdempotencyKey, request.Placement, ct);
                    await authorize(preview, provenance, ct);
                    return Results.Json(new { validateOnly = true, eligible = true, placement = preview });
                }

                var started = await controller.StartAsync(ctx.User, request.IdempotencyKey, request.Placement, ct,
                    preview => authorize(preview, provenance, ct));
                var logicalId = started.Scope.LogicalSessionId;
                var placement = (object?)request.RequestedPlacement?.ToJson() ?? new
                {
                    nodeId = started.Scope.NodeId,
                    sessionRuntime = new
                    {
                        id = started.Scope.RuntimeId,
                        workspace = started.Placement.Workspace,
                        revision = started.Placement.Revision,
                        providerInstanceId = started.Placement.ProviderInstanceId,
                    },
                };
                var job = jobs.CreateJob(new JobSubmission(SessionCapability, started.Placement.ProviderId,
                    JsonSerializer.Serialize(new { placement, sessionId = logicalId }), provenance,
                    IdempotencyKey: logicalId, Name: started.Placement.Workspace, ExternalExecution: true,
                    Placement: new(started.Scope.NodeId, IsLocal: false, PlacementResolution.Explicit)));
                if (job.IsIdempotencyReuse)
                {
                    var (current, _) = await reader.GetSessionInfoAsync(logicalId);
                    if (current is not null)
                    {
                        if (current.JobId != job.Id || current.UserId != started.Scope.OwnerId)
                            throw new ControllerRemoteSessionException(409, "remote_start_conflict");
                        return Results.Json(current, statusCode: StatusCodes.Status201Created);
                    }
                }
                else jobs.MarkRunning(job.Id);
                var info = new UnifiedSessionInfo
                {
                    Id = logicalId,
                    UserId = started.Scope.OwnerId,
                    Provider = started.Placement.ProviderId,
                    ProviderEntity = started.Placement.ProviderInstanceId,
                    ProviderSessionId = started.Thread.NativeThreadId,
                    RepositoryId = started.Placement.LaunchTarget?.Repository?.RepositoryId,
                    ProjectName = started.Placement.Workspace,
                    ProjectPath = "",
                    NodeId = started.Scope.NodeId,
                    Placement = JsonSerializer.SerializeToNode(placement)!.AsObject(),
                    JobId = job.Id,
                    Model = started.Thread.Model,
                    Effort = started.Thread.Effort,
                    StartedAt = started.Thread.StartedAt ?? job.QueuedAt,
                    Status = SessionStatus.Idle,
                    OwnerAgentId = provenance.Actor.Kind == "agent" ? provenance.Actor.EntityId : null,
                    AccessLevel = started.Preview.AccessLevel,
                    MaxAccessLevel = started.Preview.MaxAccessLevel,
                    AccessLevelSource = SessionAccessLevelSources.Explicit,
                    Source = provenance.Origin.App.Id,
                };
                await streams.UpsertEntityAsync($"ai-session-{info.Provider}-{info.Id}", "ai-session",
                    info.ProjectName, new
                    {
                        provider = info.Provider, active_provider = info.Provider, provider_entity = info.ProviderEntity,
                        session_id = info.Id, project_name = info.ProjectName, project_path = info.ProjectPath,
                        repository = info.RepositoryId,
                        node_id = info.NodeId, placement, job_id = info.JobId, status = info.Status.ToString(),
                        started_at = info.StartedAt.ToString("O"), external_session_id = info.ProviderSessionId,
                        model = info.Model, effort = info.Effort,
                        owner_id = info.UserId, user_id = info.UserId, owner_agent_id = info.OwnerAgentId,
                        source = info.Source, app = info.Source, access_level = info.AccessLevel,
                        max_access_level = info.MaxAccessLevel, access_level_source = info.AccessLevelSource,
                    }, ct);
                return Results.Json(info, statusCode: StatusCodes.Status201Created);
            }
            catch (ControllerRemoteSessionException ex) when (!ct.IsCancellationRequested
                && ex.Code == "remote_native_start_timeout")
            {
                return Results.Json(new
                {
                    error = ex.Code,
                    message = "The remote runtime did not finish startup in time. Retry this request with the same X-Idempotency-Key to recover the original session.",
                    retryable = true,
                    idempotencyKey = startKey,
                }, statusCode: ex.Status);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsExpected(ex)) { return Failure(ex); }
        }

        internal async Task<IResult> StartPlacedAsync(HttpContext ctx, JsonElement body, PlacementRequest placement,
            string nodeId, NodeRegistry nodes, PlacementAuthority authority, QualityResolution quality,
            Func<RemoteSessionPlacementPreview, JobProvenance, CancellationToken, Task> authorize)
        {
            var ct = ctx.RequestAborted;
            try
            {
                await AuthorizedProvenanceAsync(ctx, "/ai-session/sessions");
                if (nodes.Find(nodeId)?.OwnerUserId != NodeAccess.Subject(ctx.User))
                    return Error(404, "node_not_found", "No owned node matches the requested session placement.");

                ValidatePlacedBody(body);
                var key = RequestKey(ctx) ?? Guid.NewGuid().ToString("N");
                if (!ControllerRemoteSessions.Identifier(key))
                    return Error(422, "invalid_remote_request_key", "Use a valid X-Idempotency-Key.");
                var runtimes = nodes.RuntimesOf(nodeId)
                    .Where(runtime => runtime is { Kind: SessionRuntimeProtocol.Kind, Managed: HostRuntimeManagement.Attach,
                              Enabled: true, Status: BackendStatus.Running, Ports.Count: 1 }
                        && runtime.Capabilities.Contains(SessionRuntimeProtocol.ManagedStartCapability, StringComparer.Ordinal))
                    .OrderBy(runtime => runtime.Id, StringComparer.Ordinal).ToArray();
                if (runtimes.Length == 0)
                    return Error(422, "provider_unavailable_on_node", "This node has no ready managed AI session runtime.");

                var target = await authority.ResolveRemoteSessionTargetAsync(placement, nodeId, ct);
                if (!target.Ok) return target.Error!.ToResult();
                var launch = target.Value!;
                var instance = quality.ProviderName ?? "codex";
                var defaultBackend = ProviderConfigService.DefaultAliasBackend(instance);
                var provider = quality.BackendName ?? defaultBackend ?? instance;
                // Generated workers register the shared native backend name. A dedicated entity or
                // a custom endpoint/credential needs explicit node support instead of a local alias.
                if (quality.EndpointUrl is { Length: > 0 } || quality.ApiKey is { Length: > 0 })
                    return Error(422, "provider_unavailable_on_node", "This node does not offer the requested provider endpoint or credentials.");
                if (defaultBackend is not null && defaultBackend.Equals(provider, StringComparison.OrdinalIgnoreCase))
                    instance = defaultBackend;
                var validate = body.TryGetProperty("validateOnly", out var dryRun) && dryRun.ValueKind == JsonValueKind.True;
                ControllerRemoteSessionException? unavailable = null;
                foreach (var runtime in runtimes)
                {
                    var candidate = new RemoteSessionPlacement(nodeId, runtime.Id, launch.Reference,
                        RemoteSessionRuntimeConfiguration.RemoteSessionLaunchTargetRevision,
                        provider, instance, quality.Model, quality.Effort, launch);
                    try { await controller.ValidateAsync(ctx.User, key, candidate, ct); }
                    catch (ControllerRemoteSessionException error) when (error.Code is "runtime_provider_unavailable" or "remote_placement_mismatch")
                    {
                        unavailable = error;
                        continue;
                    }
                    return await StartAsync(ctx, body, authorize, new(candidate, key, validate, placement with { NodeId = nodeId }));
                }
                throw unavailable ?? new ControllerRemoteSessionException(422, "provider_unavailable_on_node");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsExpected(ex)) { return Failure(ex); }
        }

        private static void ValidatePlacedBody(JsonElement body)
        {
            foreach (var option in new[] { "confidential", "unattended", "deliveredAsOneMessage", "keepResident" })
                if (body.TryGetProperty(option, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
                    throw new ControllerRemoteSessionException(422, "remote_session_option_unsupported");
            if (body.TryGetProperty("developerInstructions", out var instructions) && instructions.ValueKind != JsonValueKind.Null
                || body.TryGetProperty("executionProfile", out var profile) && profile.ValueKind != JsonValueKind.Null
                   && (profile.ValueKind != JsonValueKind.String || profile.GetString() != SessionExecutionProfile.Default)
                || body.TryGetProperty("accessLevel", out var access) && access.ValueKind != JsonValueKind.Null
                   && (access.ValueKind != JsonValueKind.String || access.GetString() != SessionAccessLevels.Ask)
                || body.TryGetProperty("maxAccessLevel", out var cap) && cap.ValueKind != JsonValueKind.Null
                   && (cap.ValueKind != JsonValueKind.String || cap.GetString() != SessionAccessLevels.Ask)
                || body.TryGetProperty("validateOnly", out var validate) && validate.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ControllerRemoteSessionException(422, "remote_session_option_unsupported");
        }

        internal async Task<IResult> ResumeAsync(HttpContext ctx, string id)
        {
            var ct = ctx.RequestAborted;
            try
            {
                await AuthorizedProvenanceAsync(ctx, "/ai-session/sessions/{id}/resume");
                var info = await ReadOwnedAsync(ctx, id) ?? throw new ControllerRemoteSessionException(404, "session_not_found");
                await queue.ExplicitResumeAsync(id, async () =>
                {
                    await controller.ResumeAsync(ctx.User, id, RequestKey(ctx) ?? Guid.NewGuid().ToString("N"), ct);
                    return true;
                }, ct);
                if (info.Status == SessionStatus.Stopped)
                {
                    info.Status = SessionStatus.Idle;
                    info.StopReason = null;
                    await streams.PatchEntityDataAsync($"ai-session-{info.TranscriptProvider ?? info.Provider}-{info.Id}",
                        new { status = info.Status.ToString(), stop_reason = (string?)null }, ct);
                }
                queue.Signal(id);
                return Results.Json(info);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsExpected(ex)) { return Failure(ex); }
        }

        internal sealed record FinalizeScratchRequest(long? ExpectedGeneration, int? RetentionHours);

        internal async Task<IResult> FinalizeScratchAsync(HttpContext ctx, string id)
        {
            if (!ComputeResourceAccess.IsPersonPresent(ctx))
                return Error(403, "person_required", "The session owner must finalize scratch in person.");
            var ct = ctx.RequestAborted;
            try
            {
                var request = await ctx.Request.ReadFromJsonAsync<FinalizeScratchRequest>(ct);
                var key = RequestKey(ctx);
                if (request?.ExpectedGeneration is not >= 0 || request.RetentionHours is not (>= 1 and <= 2160)
                    || !ControllerRemoteSessions.Identifier(key))
                    return Error(422, "invalid_scratch_retirement",
                        "Supply the current binding generation, retention hours and a stable X-Idempotency-Key.");
                if (await ReadOwnedAsync(ctx, id) is null)
                    throw new ControllerRemoteSessionException(404, "session_not_found");
                var state = await queue.FinalizeRemoteScratchAsync(ctx.User, id, request.ExpectedGeneration.Value,
                    key!, request.RetentionHours.Value, ct);
                return Results.Json(new
                {
                    generation = state.Request.Scope.Generation, state.Confirmed, state.Expired, retryAt = state.RetryAt,
                }, statusCode: state.Expired ? 200 : 202);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsExpected(ex)) { return Failure(ex); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return Error(503, "remote_session_unavailable", "Retry the exact scratch finalization request.");
            }
        }

        internal async Task<IResult> MessageAsync(HttpContext ctx, string id)
        {
            var ct = ctx.RequestAborted;
            try
            {
                var info = await ReadOwnedAsync(ctx, id) ?? throw new ControllerRemoteSessionException(404, "session_not_found");
                var provenance = await AuthorizedProvenanceAsync(ctx, "/ai-session/sessions/{id}/message");
                var body = await ctx.Request.ReadFromJsonAsync<JsonElement>(ct);
                var input = ReadTextInput(body, provenance.Origin.App.Id);
                var key = RequestKey(ctx);
                var uid = body.TryGetProperty("messageUid", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()! : key is null ? Guid.NewGuid().ToString("N")
                    : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
                if (!ControllerRemoteSessions.Identifier(uid) || key is not null && !ControllerRemoteSessions.Identifier(key))
                    throw new ControllerRemoteSessionException(422, "invalid_remote_request_key");
                var submission = new SessionInputQueueSubmission(id, info.UserId!, [new("text", input.Text)],
                    input.DisplayContent, input.MetadataJson,
                    provenance, SessionInputDeliveryPolicy.AfterCurrent, uid, [], key ?? uid);
                var admitted = await queue.AdmitAsync(submission, ct, waitForDelivery: false);
                return Results.Json(new
                {
                    accepted = true, existing = admitted.Existing, disposition = admitted.Disposition,
                    queueItemId = admitted.Item.Id, messageUid = admitted.Item.MessageUid, queue = admitted.Queue,
                    item = PublicQueueItem(admitted.Item),
                }, statusCode: StatusCodes.Status202Accepted);
            }
            catch (SessionInputQueueStoreException ex) { return QueueError(ex); }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsExpected(ex)) { return Failure(ex); }
        }

        internal async Task<UnifiedSessionInfo?> ReadOwnedAsync(HttpContext ctx, string id)
        {
            var owner = NodeAccess.Subject(ctx.User);
            if (owner is null) return null;
            var (info, _) = await reader.GetSessionInfoAsync(id);
            if (info?.UserId != owner) return null;
            var binding = await queue.ReadNodeBindingAsync(id, ctx.RequestAborted);
            return binding?.Active.Native.Remote is not null ? ProjectRemoteBinding(info, binding) : info;
        }

        private static async Task<JobProvenance> AuthorizedProvenanceAsync(HttpContext ctx, string route)
        {
            var owner = NodeAccess.Subject(ctx.User) ?? throw new ControllerRemoteSessionException(401, "signed_owner_required");
            var identity = ConfidentialResourcePolicy.ExecutionIdentity(ctx);
            if (identity?.Beneficiary.Kind != "user" || identity.Beneficiary.Id != owner || identity.Actor.Kind is not ("app" or "agent"))
                throw new ControllerRemoteSessionException(403, "signed_execution_required");
            var provenance = await ProvenanceCapture.ResolveAsync(ctx, route);
            if (provenance.Assurance != JobProvenanceAssurance.Verified || provenance.OnBehalfOf.Id != owner)
                throw new ControllerRemoteSessionException(403, "signed_execution_required");
            return provenance;
        }

        private static string? RequestKey(HttpContext ctx) => ctx.Request.Headers["X-Idempotency-Key"].FirstOrDefault();

        internal sealed record RemoteTextInput(string Text, string DisplayContent, string? MetadataJson);

        internal static RemoteTextInput ReadTextInput(JsonElement body, string signedAppId)
        {
            if (body.ValueKind != JsonValueKind.Object) throw new JsonException();
            var allowed = new[] { "content", "input", "messageUid", "delivery", "waitForDelivery", "displayContent", "images", "metadata" };
            if (body.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal))
                || body.TryGetProperty("images", out var images) && images.ValueKind != JsonValueKind.Null
                    && (images.ValueKind != JsonValueKind.Array || images.GetArrayLength() != 0)
                || body.TryGetProperty("delivery", out var delivery) && delivery.ValueKind != JsonValueKind.Null
                   && (delivery.ValueKind != JsonValueKind.String || delivery.GetString() != "after-current"))
                throw new ControllerRemoteSessionException(422, "remote_input_not_supported");
            string? text;
            if (body.TryGetProperty("input", out var parts))
            {
                if (body.TryGetProperty("content", out _) || parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() != 1
                    || parts[0].ValueKind != JsonValueKind.Object
                    || !parts[0].TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "text"
                    || !parts[0].TryGetProperty("text", out var part) || part.ValueKind != JsonValueKind.String)
                    throw new ControllerRemoteSessionException(422, "remote_input_not_supported");
                text = part.GetString();
            }
            else
            {
                text = body.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                    ? content.GetString() : null;
            }

            if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > 100_000)
                throw new ControllerRemoteSessionException(422, "invalid_remote_input");

            var displayContent = text;
            if (body.TryGetProperty("displayContent", out var display) && display.ValueKind != JsonValueKind.Null)
            {
                if (display.ValueKind != JsonValueKind.String || display.GetString() is not { } displayText
                    || Encoding.UTF8.GetByteCount(displayText) > 100_000 || signedAppId != "nova" && displayText != text)
                    throw new ControllerRemoteSessionException(422, "invalid_remote_input");
                displayContent = displayText;
            }

            string? metadataJson = null;
            if (body.TryGetProperty("metadata", out var metadata) && metadata.ValueKind != JsonValueKind.Null)
            {
                metadataJson = metadata.GetRawText();
                if (signedAppId != "nova" || metadataJson.Length > 2048 || metadata.ValueKind != JsonValueKind.Object
                    || !metadata.TryGetProperty("app", out var app) || app.ValueKind != JsonValueKind.String || app.GetString() != signedAppId
                    || !metadata.TryGetProperty("discussionId", out var discussionId) || discussionId.ValueKind != JsonValueKind.String
                    || !ControllerRemoteSessions.Identifier(discussionId.GetString())
                    || metadata.EnumerateObject().Any(property => property.Name switch
                    {
                        "app" or "discussionId" => false,
                        "internalMessage" or "dedicatedTurn" => property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False),
                        "kind" => property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() != "reaction-note",
                        _ => true,
                    }))
                    throw new ControllerRemoteSessionException(422, "remote_input_not_supported");
            }
            return new(text, displayContent, metadataJson);
        }

        private static bool IsExpected(Exception ex) => ex is ControllerRemoteSessionException
            or HttpRequestException or NodeHubException or JsonException or JobProvenanceValidationException or IdempotencyConflictException;

        private static IResult Failure(Exception ex) => ex switch
        {
            ControllerRemoteSessionException e => Error(e.Status, e.Code, "The remote session operation could not be completed."),
            NodeHubException e => Error(e.Code == "node_not_found" ? 404 : 409, e.Code, "The registered session runtime is unavailable."),
            IdempotencyConflictException => Error(409, "idempotency_conflict", "The request key already belongs to a different start."),
            JobProvenanceValidationException or JsonException => Error(422, "invalid_remote_request", "The remote session request is invalid."),
            _ => Error(503, "remote_session_unavailable", "The remote session will accept an exact retry."),
        };
    }
}
