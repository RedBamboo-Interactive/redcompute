using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Helpers;
using RedCompute.App.Services;
using RedCompute.App.Services.Jobs;
using RedCompute.App.Services.Nodes;
using RedCompute.App.Services.Placement;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;

namespace RedCompute.App.Api.Endpoints;

public static class GlobalEndpoints
{
    /// <summary>
    /// A capability's providers on remote nodes (design 3.1), for the nodes the caller may see: status and availability
    /// from each node's last report, never a call over the link. Null when there is none, so the field is absent.
    /// </summary>
    internal static IReadOnlyList<RemoteProviderStatus>? RemoteProviderStatuses(CapabilityEntry entry, INodeRegistry? nodes,
        System.Security.Claims.ClaimsPrincipal? caller)
    {
        if (nodes is null || entry.NodeProviders.IsEmpty) return null;
        var statuses = entry.NodeProviders
            .Select(pair => (pair.Key, Provider: pair.Value as RemoteNodeProvider, Node: nodes.Find(pair.Key.NodeId)))
            .Where(item => item.Provider is not null && item.Node is not null && NodeAccess.Allows(caller, item.Node, NodeUse.See))
            .OrderBy(item => item.Key.NodeId, StringComparer.Ordinal)
            .ThenBy(item => item.Key.Provider, StringComparer.Ordinal)
            .Select(item =>
            {
                var (status, reason) = item.Provider!.Availability();
                return new RemoteProviderStatus(item.Key.NodeId, item.Key.Provider, status.ToString(), reason is null, reason,
                    item.Provider.Accelerator);
            })
            .ToList();
        return statuses.Count > 0 ? statuses : null;
    }

    /// <summary>What /status and /nodes say about where their provider statuses come from.</summary>
    internal const string StatusFromPollDescription =
        "Provider statuses are the status poll's last readings (every statusPollSeconds, 5): no provider is asked inside the request. "
        + "statusAsOf is the oldest reading the answer uses and statusAgeSeconds its age, so a stale answer shows; each provider carries its own statusAsOf. "
        + "A provider the poll has not reached yet (the first seconds after start) reads Stopped without statusAsOf.";

    public static void Map(EndpointRegistry endpoints, CapabilityRegistry registry, JobTrackingService jobTracker, LoggingService logger,
        INodeRegistry? nodes = null)
    {
        ExternalJobEndpoints.Map(endpoints, jobTracker);

        endpoints.MapGet("/status", "Service status with uptime and capability states. Each capability's providers[] are node zero's; "
            + "nodes[] (present only when a remote node the caller may see has one) lists the providers on remote nodes: "
            + "{nodeId, provider, status, available, reason, accelerator}, reason node_offline, node_not_eligible or runtime_disabled. "
            + StatusFromPollDescription,
            (HttpContext ctx) =>
        {
            // The last poll's readings: no provider is asked inside the request.
            var capabilitySnapshot = registry.Capabilities.ToArray();
            var statuses = registry.ProviderStatuses;
            var providers = capabilitySnapshot
                .SelectMany(capability => capability.Value.Providers.Values)
                .Distinct<IBackendProvider>(ReferenceEqualityComparer.Instance)
                .ToArray();
            var statusAsOf = statuses.OldestReading(providers);

            var capabilities = capabilitySnapshot.Select(capability =>
            {
                var (slug, entry) = capability;
                var providerStatuses = entry.Providers.Select(provider => new
                {
                    name = provider.Key,
                    provider = provider.Value,
                    status = statuses.StatusOf(provider.Value),
                    statusAsOf = statuses.Get(provider.Value)?.At,
                }).ToArray();

                var activeProvider = entry.ActiveProvider;
                var activeStatus = activeProvider == null
                    ? null
                    : providerStatuses.FirstOrDefault(item => ReferenceEquals(item.provider, activeProvider));
                var defaultStatus = entry.IsExternal
                    ? BackendStatus.Running
                    : activeProvider == null
                        ? BackendStatus.Stopped
                        : activeStatus?.status ?? statuses.StatusOf(activeProvider);

                return new
                {
                    slug,
                    entry.Definition.DisplayName,
                    type = slug,
                    status = defaultStatus.ToString(),
                    provider = entry.IsExternal
                        ? entry.Definition.WorkerDisplayName
                        : activeProvider?.Name,
                    defaultProvider = entry.DefaultProviderName,
                    providers = providerStatuses.Select(item => new
                    {
                        item.name,
                        status = item.status.ToString(),
                        statusDetail = item.provider.StatusDetail,
                        nodeId = nodes?.StatusKey(item.name).NodeId,
                        item.statusAsOf,
                    }),
                    executionMode = entry.Definition.ExecutionMode.ToString().ToLowerInvariant(),
                    sleeping = entry.IsSleeping,
                    disabled = entry.IsManuallyDisabled,
                    icon = entry.Definition.Icon,
                    color = entry.Definition.Color,
                    description = entry.Definition.Description,
                    category = entry.Definition.Category,
                    rerunnable = activeProvider is IPluginProvider pp && pp.SupportsRerun,
                    nodes = RemoteProviderStatuses(entry, nodes, ctx.User),
                };
            }).ToArray();

            return Results.Ok(new
            {
                service = "RedCompute",
                uptime = (DateTimeOffset.UtcNow - _startTime).TotalSeconds,
                localNodeId = nodes?.LocalNodeId,
                capabilities,
                statusAsOf,
                statusAgeSeconds = statuses.AgeSeconds(statusAsOf),
                statusPollSeconds = ProviderStatusCache.PollInterval.TotalSeconds,
            });
        });

        endpoints.MapGet("/jobs", "List jobs with independent execution, hierarchy, provenance and queued-time filters. since and until select the half-open range [since, until) over queuedAt and combine with every other filter; an unreadable or reversed range answers 400.", (HttpContext ctx, string? capability, string? status, string? search, string? originApp, string? originApi, string? actor, string? beneficiary, string? assurance, bool? complete, Guid? parentJobId, string? contextKind, string? contextId, string? executionId, bool? externalExecution, string? since, string? until, int? limit, int? offset) =>
        {
            JobStatus? statusFilter = null;
            if (status != null && Enum.TryParse<JobStatus>(status, true, out var parsed))
                statusFilter = parsed;

            if (!JobTimeRange.TryParse(since, until, out var queued, out var rangeError))
                return rangeError!;

            var (jobs, totalCount) = jobTracker.GetJobs(capability, statusFilter, search,
                limit ?? 50, offset ?? 0, originApp, originApi, actor, beneficiary, assurance, complete,
                parentJobId, contextKind, contextId, externalExecution, executionId,
                job => ComputeResourceAccess.CanReadJob(ctx, job), publicJobsAlwaysReadable: true,
                queuedSince: queued.Since, queuedUntil: queued.Until);

            var sessionStatuses = new Dictionary<Guid, string>();
            var aiSessionJobIds = jobs
                .Where(j => j.CapabilitySlug == "ai-session" && j.Status == JobStatus.Running)
                .Select(j => j.Id)
                .ToList();
            if (aiSessionJobIds.Count > 0)
            {
                foreach (var ext in registry.FindProviders<IJobExtendedProvider>())
                {
                    foreach (var (k, v) in ext.GetJobSubStatuses(aiSessionJobIds))
                        sessionStatuses[k] = v;
                }
            }

            return Results.Ok(new
            {
                items = jobs.Select(j => new
                {
                    j.Id,
                    capability = j.CapabilitySlug,
                    j.ProviderName,
                    status = j.Status.ToString(),
                    j.QueuedAt,
                    j.StartedAt,
                    j.CompletedAt,
                    durationMs = j.DurationMs,
                    j.ErrorMessage,
                    j.Name,
                    j.Rationale,
                    j.CostUsd,
                    j.UserId,
                    j.Confidential,
                    j.UserName,
                    j.UserAvatarUrl,
                    j.ExternalExecution,
                    j.ParentJobId,
                    j.AttemptCount,
                    j.LeaseOwner,
                    j.LeaseExpiresAt,
                    creationProvenance = j.CreationProvenance,
                    auditComplete = JobTrackingService.IsAuditComplete(j.CreationProvenance),
                    sessionStatus = sessionStatuses.TryGetValue(j.Id, out var ss) ? ss : (string?)null,
                    nodeId = JobApiResponse.NodeId(j, nodes),
                }),
                total = totalCount
            });
        })
            .WithParam("capability", "string", description: "Filter by capability slug", location: ParamLocation.Query)
            .WithParam("status", "string", description: "Filter by job status",
                enumValues: ["Queued", "Running", "Completed", "Failed", "Cancelled", "Skipped", "TimedOut"], location: ParamLocation.Query)
            .WithParam("originApp", "string", description: "Filter by structured origin app id", location: ParamLocation.Query)
            .WithParam("originApi", "string", description: "Filter by structured origin entrypoint route", location: ParamLocation.Query)
            .WithParam("actor", "string", description: "Filter by structured actor id/entity/name", location: ParamLocation.Query)
            .WithParam("beneficiary", "string", description: "Filter by beneficiary user id/name", location: ParamLocation.Query)
            .WithParam("assurance", "string", description: "Filter by provenance assurance", enumValues: ["verified", "asserted", "backfilled-exact", "backfilled-inferred", "unknown"], location: ParamLocation.Query)
            .WithParam("complete", "boolean", description: "Filter complete provenance (true) or audit gaps (false)", location: ParamLocation.Query)
            .WithParam("parentJobId", "string", description: "Filter direct children of a Compute job", location: ParamLocation.Query)
            .WithParam("contextKind", "string", description: "Filter by a structured context reference kind", location: ParamLocation.Query)
            .WithParam("contextId", "string", description: "Filter by context id or entity id", location: ParamLocation.Query)
            .WithParam("executionId", "string", description: "Filter by the signed suite execution id. This is the direct audit lookup for an app, agent, automation, or child process execution.", location: ParamLocation.Query)
            .WithParam("externalExecution", "boolean", description: "Filter work performed by an external trusted worker", location: ParamLocation.Query)
            .WithParam("search", "string", description: "Substring match over job name, provider and capability", location: ParamLocation.Query)
            .WithParam("since", "string", description: "ISO 8601 instant: only jobs queued at or after it. A value with no offset is read as UTC.", location: ParamLocation.Query)
            .WithParam("until", "string", description: "ISO 8601 instant: only jobs queued before it. A value with no offset is read as UTC.", location: ParamLocation.Query)
            .WithParam("limit", "integer", description: "Max jobs to return", defaultValue: 50, location: ParamLocation.Query)
            .WithParam("offset", "integer", description: "Pagination offset", defaultValue: 0, location: ParamLocation.Query);

        endpoints.MapGet("/jobs/concurrency",
            "Job activity by capability and time bucket: {since, until, bucketSeconds, buckets, now, includesStarts, "
            + "capabilities: {<slug>: [{peak, byNode: {<nodeId>: jobs}, failures, startedByNode?: {<nodeId>: jobs}}, one per bucket]}}. "
            + "A job is in flight from startedAt to completedAt (now while it runs); peak is the most in flight at any instant "
            + "of the bucket and byNode its split at that instant. An AI session waiting for input is excluded from the peak. "
            + "startedByNode counts each job once in its start bucket, including idle sessions that started then, and is omitted "
            + "when no job started. failures counts jobs that failed or timed out in the bucket. Only capabilities with activity "
            + "are listed. Jobs stamped in the future by a clock jump and confidential jobs the caller may not read are excluded. "
            + "Bucket i starts at since + i x bucketSeconds; the last one may end after until. 400 for an unreadable or "
            + "reversed range, a range over 31 days, a bucket under 10 s or over 1000 buckets.",
            (HttpContext ctx, string? since, string? until, int? bucketSeconds) =>
        {
            if (string.IsNullOrEmpty(since))
                return Results.BadRequest(new { error = "since_required", message = "since is required" });
            if (!JobTimeRange.TryParse(since, until, out var range, out var rangeError))
                return rangeError!;
            var now = DateTimeOffset.UtcNow;
            var from = range.Since!.Value;
            var to = range.Until ?? now;
            if (to < from)
                return Results.BadRequest(new { error = "invalid_range", message = "since must not be after until" });
            if (to - from > JobConcurrency.MaxRange)
                return Results.BadRequest(new { error = "range_too_long", message = "the range may cover at most 31 days" });
            var bucket = TimeSpan.FromSeconds(bucketSeconds ?? 60);
            if (bucket < JobConcurrency.MinBucket)
                return Results.BadRequest(new { error = "invalid_bucket", message = "bucketSeconds must be at least 10" });
            var count = JobConcurrency.BucketCount(from, to, bucket);
            if (count > JobConcurrency.MaxBuckets)
                return Results.BadRequest(new { error = "too_many_buckets", message = $"at most {JobConcurrency.MaxBuckets} buckets; use a larger bucketSeconds" });

            var candidates = jobTracker.GetConcurrencyCandidates(from, from + bucket * count,
                job => ComputeResourceAccess.CanReadJob(ctx, job));

            // An open AI session waiting for input is not work in flight.
            var running = candidates.Where(j => j.Status == JobStatus.Running).Select(j => j.Id).ToList();
            var idle = new HashSet<Guid>();
            if (running.Count > 0)
            {
                foreach (var ext in registry.FindProviders<IJobExtendedProvider>())
                    foreach (var (id, sub) in ext.GetJobSubStatuses(running))
                        if (sub is "Idle" or "Stopped" or "Error") idle.Add(id);
            }

            var series = JobConcurrency.Series(candidates, from, bucket, count, now,
                now + JobTrackingService.FutureTimestampTolerance,
                nodeId => (nodes is null ? nodeId : nodes.Resolve(nodeId)) ?? "", idle);
            return Results.Ok(new
            {
                since = from.ToUniversalTime(),
                until = to.ToUniversalTime(),
                bucketSeconds = (int)bucket.TotalSeconds,
                buckets = count,
                now,
                includesStarts = true,
                capabilities = series,
            });
        })
            .WithParam("since", "string", required: true, description: "ISO 8601 instant: the first bucket starts here. A value with no offset is read as UTC.", location: ParamLocation.Query)
            .WithParam("until", "string", description: "ISO 8601 instant: the end of the range (default now).", location: ParamLocation.Query)
            .WithParam("bucketSeconds", "integer", description: "Bucket length in seconds, at least 10.", defaultValue: 60, location: ParamLocation.Query);

        var jobDetailEndpoint =endpoints.MapGet("/jobs/{id:guid}",
            "Get job details with terminal, stage, parsed result, service-relative outputs, and navigational links. Opt in to digests of the original stored input and result strings. Stage values: admitted, waiting, executing, completed, failed, cancelled, skipped, timed_out.",
            async (Guid id, HttpContext ctx, bool? includeBodyDigests) =>
        {
            var includeDigests = includeBodyDigests == true;
            if (includeDigests) ctx.Response.Headers.CacheControl = "private, no-store";
            var job = jobTracker.GetJob(id);
            if (job == null) return NotFound();
            if (!CanRead(job)) return ComputeResourceAccess.JobDenied();
            if (!JobLongPoll.TryParse(ctx, out var waitSeconds, out var waitError)) return waitError!;

            if (!JobTrackingService.IsTerminal(job.Status))
                await JobLongPoll.WaitAsync(jobTracker, id, waitSeconds, ctx.RequestAborted);

            job = jobTracker.GetJob(id);
            if (job == null) return NotFound();
            if (!CanRead(job)) return ComputeResourceAccess.JobDenied();
            return Results.Ok(JobApiResponse.Details(job, nodes: nodes, includeBodyDigests: includeDigests));

            bool CanRead(JobRecord record) => includeDigests
                ? ComputeResourceAccess.CanReadExactJobBodies(ctx, record)
                : ComputeResourceAccess.CanReadJob(ctx, record);

            IResult NotFound() => includeDigests
                ? ComputeResourceAccess.JobDenied()
                : Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });
        });
        jobDetailEndpoint
            .WithParam("waitSeconds", "integer", description: "Server-side terminal long-poll duration. Returns immediately when terminal; otherwise waits until terminal or timeout. Clamped to 0..60; non-numeric values return 400.", defaultValue: 0, location: ParamLocation.Query)
            .WithParam("includeBodyDigests", "boolean", description: "Include SHA-256 digests of the original UTF-8 input and result strings from this job snapshot. Requires the job owner's scope or trusted kernel access.", defaultValue: false, location: ParamLocation.Query)
            .WithResponse(JobApiResponse.DetailSchema);

        endpoints.MapGet("/jobs/{id:guid}/lifecycle-events", "Get the immutable invocation and lifecycle audit timeline", (Guid id, HttpContext ctx) =>
        {
            var job = jobTracker.GetJob(id);
            if (job == null)
                return Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });
            if (!ComputeResourceAccess.CanReadJob(ctx, job)) return ComputeResourceAccess.JobDenied();
            var events = jobTracker.GetJobEvents(id);
            return Results.Ok(new
            {
                jobId = id,
                items = events.Select(e => new
                {
                    e.Id,
                    kind = $"job.{e.Kind.ToString().ToLowerInvariant()}",
                    e.OccurredAt,
                    e.Provenance,
                    data = JsonSerializer.Deserialize<JsonElement>(e.DataJson),
                }),
                count = events.Count,
            });
        });

        endpoints.MapGet("/maintenance/job-audit",
            "Read aggregate job audit delivery holds. Requires a signed administrator execution.",
            async (HttpContext ctx) =>
            {
                var identity = ConfidentialResourcePolicy.ExecutionIdentity(ctx);
                var roles = ExecutionIdentityClaims.ReadRoles(ctx.User);
                if (identity is null || !roles.Contains("admin", StringComparer.OrdinalIgnoreCase))
                    return Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);
                return Results.Ok(new { holds = await jobTracker.GetAuditHoldCountsAsync(ctx.RequestAborted) });
            });

        endpoints.MapPost("/jobs/{id:guid}/backfill-provenance", "Apply conservative RedLeaf evidence to a legacy job", async (Guid id, HttpContext ctx) =>
        {
            if (!ProvenanceCapture.IsTrustedRedLeafService(ctx))
                return Results.Json(new { error = "forbidden", message = "Only the authenticated RedLeaf service may submit backfill evidence" }, statusCode: 403);
            JobBackfillRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<JobBackfillRequest>(ctx.Request.Body,
                    JobProvenance.JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = "invalid_json", message = ex.Message });
            }
            if (request?.Provenance == null)
                return Results.BadRequest(new { error = "invalid_request", message = "provenance is required" });
            try
            {
                var changed = jobTracker.ApplyBackfillEvidence(id, request.Provenance,
                    request.FieldAssurance, request.RuleVersion, request.Source);
                return Results.Ok(new { id, changed });
            }
            catch (JobProvenanceValidationException ex)
            {
                return Results.UnprocessableEntity(new { error = "invalid_provenance", message = ex.Message });
            }
        });

        endpoints.MapDelete("/jobs/{id:guid}", "Cancel a running job", async (Guid id, HttpContext ctx) =>
        {
            var job = jobTracker.GetJob(id);
            if (job == null) return Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });
            if (!ComputeResourceAccess.CanReadJob(ctx, job)) return ComputeResourceAccess.JobDenied();
            if (JobTrackingService.IsTerminal(job.Status))
                return Results.BadRequest(new { error = "invalid_state", message = "Job already finished" });

            if (job.CapabilitySlug == "ai-session")
            {
                foreach (var provider in registry.FindProviders<ISessionProvider>())
                {
                    var (session, _) = provider.GetSessionByJobId(id);
                    if (session == null) continue;

                    await provider.ForceKillAsync(session.Id);
                    jobTracker.MarkCancelled(id);
                    return Results.Ok(new { id, status = "Cancelled" });
                }
            }

            jobTracker.MarkCancelled(id);
            foreach (var ext in registry.FindProviders<IJobExtendedProvider>())
                ext.CancelJob(id.ToString());
            return Results.Ok(new { id, status = "Cancelled" });
        });

        endpoints.MapPost("/jobs/{id:guid}/rerun", "Rerun a completed job. A job a remote node ran reruns on that node, or fails as a generate naming it would (409 node_offline or node_not_eligible, 404 node_not_found), never on node zero instead",async (Guid id, HttpContext ctx) =>
        {
            var job = jobTracker.GetJob(id);
            if (job == null) return Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });
            if (!ComputeResourceAccess.CanReadJob(ctx, job)) return ComputeResourceAccess.JobDenied();

            var entry = registry.Get(job.CapabilitySlug);
            var canRerun = entry?.ActiveProvider is IPluginProvider pp && pp.SupportsRerun;
            if (!canRerun)
                return Results.BadRequest(new { error = "not_rerunnable", message = $"Cannot rerun '{job.CapabilitySlug}' jobs" });
            var generatePath = $"/{job.CapabilitySlug}/generate";
            var input = JsonSerializer.Deserialize<Dictionary<string, object?>>(job.InputJson) ?? new();
            var hasMusicSource = (job.CapabilitySlug == "music-gen" || job.ProviderName == "Suno"
                || entry?.ActiveProvider is IPluginProvider { ProviderType: "Suno" })
                && MusicSourceAudio.HasStoredSource(input);

            JobProvenance provenance;
            try
            {
                var captured = await ProvenanceCapture.ResolveAsync(ctx, "/jobs/{id}/rerun");
                if (hasMusicSource)
                    LeafMusicSourceAssets.RequireRerunCaller(ctx, captured, job);
                provenance = captured with
                {
                    Context = [.. captured.Context,
                        new JobContextReference("compute-job", id.ToString())],
                    Trace = captured.Trace with { ParentJobId = id.ToString() },
                };
            }
            catch (JobProvenanceValidationException ex)
            {
                return Results.UnprocessableEntity(new { error = "invalid_provenance", message = ex.Message });
            }
            catch (MusicSourceAssetException ex)
            {
                return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status);
            }

            var port = ctx.Connection.LocalPort;
            using var client = new HttpClient();
            var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{generatePath}?async")
            {
                Content = new StringContent(RerunBody(job, nodes, input), Encoding.UTF8, "application/json")
            };
            ApplyRerunCredentials(ctx, request, provenance, id);

            try
            {
                var response = await client.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();
                return Results.Text(body, "application/json", statusCode: (int)response.StatusCode);
            }
            catch (HttpRequestException ex)
            {
                return Results.Json(new { error = "rerun_failed", message = ex.Message }, statusCode: 502);
            }
        });

        endpoints.MapDelete("/jobs/cleanup", "Clean up old jobs and logs", (int? olderThanDays) =>
        {
            var days = olderThanDays ?? 30;
            if (days < 1) return Results.BadRequest(new { error = "invalid_param", message = "olderThanDays must be >= 1" });
            var deletedJobs = jobTracker.CleanupOldJobs(days);
            var deletedLogs = logger.CleanupOldLogs(days);
            return Results.Ok(new { message = $"Cleaned up jobs and logs older than {days} days", deletedJobs, deletedLogs });
        })
            .WithParam("olderThanDays", "integer", description: "Delete jobs and logs older than this many days (min 1)", defaultValue: 30, location: ParamLocation.Query);

        endpoints.MapGet("/activity", "Capability activity summary within a time window", (int? window) =>
        {
            var windowSeconds = window ?? 300;
            var now = DateTimeOffset.UtcNow;
            var since = now.AddSeconds(-windowSeconds);
            var jobs = jobTracker.GetJobsSince(since);

            var grouped = jobs.GroupBy(j => j.CapabilitySlug);
            var capabilities = new List<object>();

            foreach (var (slug, entry) in registry.Capabilities)
            {
                var capJobs = grouped.FirstOrDefault(g => g.Key == slug)?.ToList() ?? new();
                var active = capJobs.Where(j => j.Status == JobStatus.Running).ToList();
                var queued = capJobs.Where(j => j.Status == JobStatus.Queued).ToList();
                var completed = capJobs.Where(j => j.Status == JobStatus.Completed).ToList();
                var failed = capJobs.Where(j => j.Status == JobStatus.Failed).ToList();
                var timedOut = capJobs.Where(j => j.Status == JobStatus.TimedOut).ToList();
                var skipped = capJobs.Where(j => j.Status == JobStatus.Skipped).ToList();
                var cancelled = capJobs.Where(j => j.Status == JobStatus.Cancelled).ToList();

                var totalDurationMs = capJobs
                    .Where(j => j.DurationMs.HasValue)
                    .Sum(j => j.DurationMs!.Value);

                var lastActivity = capJobs
                    .Select(j => j.CompletedAt ?? j.StartedAt ?? j.QueuedAt)
                    .DefaultIfEmpty(DateTimeOffset.MinValue)
                    .Max();

                capabilities.Add(new
                {
                    slug,
                    entry.Definition.DisplayName,
                    type = slug,
                    activeJobs = active.Count,
                    queuedJobs = queued.Count,
                    completedInWindow = completed.Count,
                    failedInWindow = failed.Count,
                    timedOutInWindow = timedOut.Count,
                    skippedInWindow = skipped.Count,
                    cancelledInWindow = cancelled.Count,
                    totalDurationMs,
                    utilizationPct = windowSeconds > 0
                        ? Math.Round(totalDurationMs / (windowSeconds * 1000.0) * 100, 2)
                        : 0,
                    lastActivityAt = lastActivity == DateTimeOffset.MinValue ? (DateTimeOffset?)null : lastActivity,
                    currentJobs = active.Concat(queued).Select(j => new
                    {
                        j.Id,
                        status = j.Status.ToString(),
                        j.StartedAt,
                        elapsedMs = j.StartedAt.HasValue
                            ? (long)(now - j.StartedAt.Value).TotalMilliseconds
                            : (long?)null
                    })
                });
            }

            return Results.Ok(new
            {
                windowSeconds,
                from = since,
                to = now,
                capabilities
            });
        })
            .WithParam("window", "integer", description: "Window size in seconds", defaultValue: 300, location: ParamLocation.Query);

        endpoints.MapGet("/activity/summary", "Activity summary over a time range with capability and provenance breakdowns", (string? since, string? until) =>
        {
            var now = DateTimeOffset.UtcNow;
            var sinceDate = since != null && DateTimeOffset.TryParse(since, out var s) ? s : now.Date;
            var untilDate = until != null && DateTimeOffset.TryParse(until, out var u) ? u : now;

            var jobs = jobTracker.GetJobsSince(sinceDate)
                .Where(j => j.QueuedAt >= sinceDate && j.QueuedAt <= untilDate)
                .ToList();

            var totalCost = jobs.Where(j => j.CostUsd.HasValue).Sum(j => j.CostUsd!.Value);
            var totalDuration = jobs.Where(j => j.DurationMs.HasValue).Sum(j => j.DurationMs!.Value);

            var byCapability = new List<object>();
            foreach (var group in jobs.GroupBy(j => j.CapabilitySlug).OrderByDescending(g => g.Count()))
            {
                var capJobs = group.ToList();
                var entry = registry.Get(group.Key);
                var displayName = entry?.Definition.DisplayName ?? group.Key;

                byCapability.Add(new
                {
                    slug = group.Key,
                    displayName,
                    jobs = capJobs.Count,
                    completed = capJobs.Count(j => j.Status == JobStatus.Completed),
                    failed = capJobs.Count(j => j.Status == JobStatus.Failed),
                    timedOut = capJobs.Count(j => j.Status == JobStatus.TimedOut),
                    skipped = capJobs.Count(j => j.Status == JobStatus.Skipped),
                    cancelled = capJobs.Count(j => j.Status == JobStatus.Cancelled),
                    running = capJobs.Count(j => j.Status == JobStatus.Running),
                    totalCostUsd = Math.Round(capJobs.Where(j => j.CostUsd.HasValue).Sum(j => j.CostUsd!.Value), 4),
                    totalDurationMs = capJobs.Where(j => j.DurationMs.HasValue).Sum(j => j.DurationMs!.Value),
                    items = capJobs.Select(j => new
                    {
                        j.Id,
                        j.Name,
                        status = j.Status.ToString(),
                        j.CostUsd,
                        durationMs = j.DurationMs,
                        j.StartedAt,
                        j.CompletedAt
                    })
                });
            }

            var byOriginApp = jobs.GroupBy(j => j.CreationProvenance?.Origin.App.Id ?? "(audit-gap)")
                .OrderByDescending(g => g.Count()).Select(g => new
                {
                    originApp = g.Key,
                    name = g.Select(j => j.CreationProvenance?.Origin.App.NameSnapshot).FirstOrDefault(n => n != null),
                    jobs = g.Count(),
                });
            var byOriginApi = jobs.GroupBy(j => j.CreationProvenance?.Origin.Entrypoint.Route ?? "(audit-gap)")
                .OrderByDescending(g => g.Count()).Select(g => new { originApi = g.Key, jobs = g.Count() });
            var byActor = jobs.GroupBy(j => j.CreationProvenance?.Actor.EntityId
                    ?? j.CreationProvenance?.Actor.Id ?? "(audit-gap)")
                .OrderByDescending(g => g.Count()).Select(g => new
                {
                    actor = g.Key,
                    name = g.Select(j => j.CreationProvenance?.Actor.NameSnapshot).FirstOrDefault(n => n != null),
                    jobs = g.Count(),
                });
            var byBeneficiary = jobs.GroupBy(j => j.CreationProvenance?.OnBehalfOf.Id
                    ?? (j.CreationProvenance?.OnBehalfOf.Kind == "system" ? "system" : "(audit-gap)"))
                .OrderByDescending(g => g.Count()).Select(g => new
                {
                    beneficiary = g.Key,
                    name = g.Select(j => j.CreationProvenance?.OnBehalfOf.NameSnapshot).FirstOrDefault(n => n != null),
                    jobs = g.Count(),
                });
            var byAssurance = jobs.GroupBy(j => JobTrackingService.AssuranceWireValue(j.CreationProvenance?.Assurance))
                .OrderByDescending(g => g.Count()).Select(g => new { assurance = g.Key, jobs = g.Count() });

            return Results.Ok(new
            {
                since = sinceDate,
                until = untilDate,
                totals = new
                {
                    jobs = jobs.Count,
                    completed = jobs.Count(j => j.Status == JobStatus.Completed),
                    failed = jobs.Count(j => j.Status == JobStatus.Failed),
                    timedOut = jobs.Count(j => j.Status == JobStatus.TimedOut),
                    skipped = jobs.Count(j => j.Status == JobStatus.Skipped),
                    cancelled = jobs.Count(j => j.Status == JobStatus.Cancelled),
                    running = jobs.Count(j => j.Status == JobStatus.Running),
                    auditComplete = jobs.Count(j => JobTrackingService.IsAuditComplete(j.CreationProvenance)),
                    auditGaps = jobs.Count(j => !JobTrackingService.IsAuditComplete(j.CreationProvenance)),
                    totalCostUsd = Math.Round(totalCost, 4),
                    totalDurationMs = totalDuration
                },
                byCapability,
                byOriginApp,
                byOriginApi,
                byActor,
                byBeneficiary,
                byAssurance
            });
        })
            .WithParam("since", "string", description: "ISO8601 start time (defaults to start of today UTC)", location: ParamLocation.Query)
            .WithParam("until", "string", description: "ISO8601 end time (defaults to now)", location: ParamLocation.Query);

        endpoints.MapPost("/control/start/{slug}", "Start a capability's active provider", async (string slug, HttpContext ctx) =>
        {
            if (ControlNode(ctx, nodes, out var remoteNode) is { } nodeError) return nodeError;
            var entry = registry.Get(slug);
            if (entry == null) return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found" });
            if (remoteNode is not null) return await RemoteNodeControl.RunAsync(start: true, slug, null, entry, remoteNode, nodes!, ctx);
            if (entry.ActiveProvider == null) return Results.BadRequest(new { error = "no_provider", message = "No active provider configured" });

            entry.IsManuallyDisabled = false;
            var success = await entry.ActiveProvider.StartAsync();
            if (success)
                return Results.Ok(new { slug, status = "Running" });
            if (await entry.ActiveProvider.GetStatusAsync() == BackendStatus.Unsupported)
                return Results.Json(new
                {
                    error = PlatformSupport.UnsupportedCode,
                    message = entry.ActiveProvider.StatusDetail ?? $"The provider for '{slug}' is not supported on {PlatformSupport.PlatformName}",
                }, statusCode: 503);
            return Results.Json(new { error = "start_failed", message = $"Failed to start provider for '{slug}'" }, statusCode: 500);
        })
            .WithParam("nodeId", "string", description: ControlNodeDescription, location: ParamLocation.Query);

        endpoints.MapPost("/control/stop/{slug}", "Stop a capability's active provider", async (string slug, HttpContext ctx) =>
        {
            if (ControlNode(ctx, nodes, out var remoteNode) is { } nodeError) return nodeError;
            var entry = registry.Get(slug);
            if (entry == null) return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found" });
            if (remoteNode is not null) return await RemoteNodeControl.RunAsync(start: false, slug, null, entry, remoteNode, nodes!, ctx);
            if (entry.ActiveProvider == null) return Results.Ok(new { slug, status = "Stopped" });

            entry.IsManuallyDisabled = true;
            await entry.ActiveProvider.StopAsync();
            return Results.Ok(new { slug, status = "Stopped" });
        })
            .WithParam("nodeId", "string", description: ControlNodeDescription, location: ParamLocation.Query);

        endpoints.MapPost("/control/sleep/{slug}", "Put a capability to sleep", (string slug) =>
        {
            var entry = registry.Get(slug);
            if (entry == null)
                return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found" });
            entry.IsSleeping = true;
            return Results.Ok(new { slug, sleeping = true });
        });

        endpoints.MapPost("/control/wake/{slug}", "Wake a sleeping capability", (string slug) =>
        {
            var entry = registry.Get(slug);
            if (entry == null)
                return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found" });
            entry.IsSleeping = false;
            return Results.Ok(new { slug, sleeping = false });
        });

        endpoints.MapPost("/control/start/{slug}/{providerName}", "Start a specific provider for a capability", async (string slug, string providerName, HttpContext ctx) =>
        {
            if (ControlNode(ctx, nodes, out var remoteNode) is { } nodeError) return nodeError;
            var entry = registry.Get(slug);
            if (entry == null)
                return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found" });
            if (!entry.Providers.TryGetValue(providerName, out var provider))
                return Results.NotFound(new { error = "provider_not_found", message = $"Provider '{providerName}' not found for '{slug}'. Available: {string.Join(", ", entry.Providers.Keys)}" });
            if (remoteNode is not null) return await RemoteNodeControl.RunAsync(start: true, slug, providerName, entry, remoteNode, nodes!, ctx);

            var success = await provider.StartAsync();
            if (success)
                return Results.Ok(new { slug, provider = providerName, status = "Running" });
            return Results.Json(new { error = "start_failed", message = $"Failed to start provider '{providerName}' for '{slug}'" }, statusCode: 500);
        })
            .WithParam("nodeId", "string", description: ControlNodeDescription, location: ParamLocation.Query);

        endpoints.MapPost("/control/stop/{slug}/{providerName}", "Stop a specific provider for a capability", async (string slug, string providerName, HttpContext ctx) =>
        {
            if (ControlNode(ctx, nodes, out var remoteNode) is { } nodeError) return nodeError;
            var entry = registry.Get(slug);
            if (entry == null)
                return Results.NotFound(new { error = "not_found", message = $"Capability '{slug}' not found" });
            if (!entry.Providers.TryGetValue(providerName, out var provider))
                return Results.NotFound(new { error = "provider_not_found", message = $"Provider '{providerName}' not found for '{slug}'. Available: {string.Join(", ", entry.Providers.Keys)}" });
            if (remoteNode is not null) return await RemoteNodeControl.RunAsync(start: false, slug, providerName, entry, remoteNode, nodes!, ctx);

            await provider.StopAsync();
            return Results.Ok(new { slug, provider = providerName, status = "Stopped" });
        })
            .WithParam("nodeId", "string", description: ControlNodeDescription, location: ParamLocation.Query);

        // ============================================================
        // LOG ENDPOINTS (AI-Native)
        // ============================================================

        endpoints.MapGet("/jobs/{id:guid}/logs", "Get logs for a specific job", (Guid id, HttpContext ctx, string? tag, int? limit, int? offset) =>
        {
            var job = jobTracker.GetJob(id);
            if (job == null) return Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });
            if (!ComputeResourceAccess.CanReadJob(ctx, job)) return ComputeResourceAccess.JobDenied();

            var logs = RedComputeHost.Logger.GetLogsForJob(id, tag, limit ?? 100, offset ?? 0);
            var totalCount = RedComputeHost.Logger.GetLogCountForJob(id);

            return Results.Ok(new
            {
                jobId = id,
                jobName = job.Name,
                jobStatus = job.Status.ToString(),
                totalLogCount = totalCount,
                entries = logs.Select(l => new
                {
                    l.Id,
                    timestamp = l.Timestamp.ToString("O"),
                    l.Tag,
                    l.TagCategory,
                    l.Message,
                    fullMessage = l.FullMessage,
                    l.IsMultiline,
                    l.IsError
                })
            });
        })
            .WithParam("tag", "string", description: "Filter by log tag", location: ParamLocation.Query)
            .WithParam("limit", "integer", description: "Max log entries to return", defaultValue: 100, location: ParamLocation.Query)
            .WithParam("offset", "integer", description: "Pagination offset", defaultValue: 0, location: ParamLocation.Query);

        endpoints.MapGet("/jobs/{id:guid}/events", "Get parsed transcript events for an execute job (text, thinking, tool calls, results)", (Guid id, HttpContext ctx, string? types, int? limit, int? offset) =>
        {
            var job = jobTracker.GetJob(id);
            if (job == null) return Results.NotFound(new { error = "not_found", message = $"Job {id} not found" });
            if (!ComputeResourceAccess.CanReadJob(ctx, job)) return ComputeResourceAccess.JobDenied();

            string? streamOutput = null;
            if (!string.IsNullOrEmpty(job.ResultJson))
            {
                try
                {
                    using var rjDoc = JsonDocument.Parse(job.ResultJson);
                    if (rjDoc.RootElement.TryGetProperty("streamOutput", out var so) && so.ValueKind == JsonValueKind.String)
                        streamOutput = so.GetString();
                }
                catch { }
            }

            if (streamOutput == null)
                return Results.NotFound(new { error = "no_transcript", message = "No transcript available for this job (not an execute job or still running)" });

            var events = ParseStreamOutputToEvents(streamOutput, job.StartedAt ?? job.QueuedAt);

            HashSet<string>? typeFilter = null;
            if (!string.IsNullOrEmpty(types))
                typeFilter = new HashSet<string>(types.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);

            if (typeFilter != null)
                events = events.Where(e => typeFilter.Contains(e.EventType)).ToList();

            var totalCount = events.Count;
            var pageOffset = offset ?? 0;
            var pageLimit = Math.Clamp(limit ?? 100, 1, 1000);
            var page = events.Skip(pageOffset).Take(pageLimit).ToList();

            return Results.Ok(new
            {
                jobId = id,
                jobName = job.Name,
                jobStatus = job.Status.ToString(),
                totalCount,
                offset = pageOffset,
                limit = pageLimit,
                events = page.Select(e => new
                {
                    e.Id,
                    e.Role,
                    eventType = e.EventType,
                    e.Content,
                    e.ToolName,
                    e.ToolInput,
                    e.ToolResult,
                    e.Timestamp
                })
            });
        })
            .WithParam("types", "string", description: "Comma-separated event type filter: text, thinking, tool_use, tool_result, result, system, prompt", location: ParamLocation.Query)
            .WithParam("limit", "integer", description: "Max events to return (max 1000)", defaultValue: 100, location: ParamLocation.Query)
            .WithParam("offset", "integer", description: "Pagination offset", defaultValue: 0, location: ParamLocation.Query);

    }

    /// <summary>
    /// What a rerun posts to <c>/{slug}/generate</c>: the job's input, its name and rationale, and, for a job a remote
    /// node ran, <c>placement {nodeId}</c> naming that node (review P4-P7, item 10). So the rerun runs where the job ran
    /// or fails as a fresh job naming that node would (409 <c>node_offline</c> or <c>node_not_eligible</c>, 404
    /// <c>node_not_found</c> for a node that is gone or the caller may not use), never silently on node zero. A job
    /// node zero ran (its id, the legacy id or no id) posts exactly what it did before.
    /// </summary>
    internal static string RerunBody(JobRecord job, INodeRegistry? nodes, Dictionary<string, object?>? input = null)
    {
        input ??= JsonSerializer.Deserialize<Dictionary<string, object?>>(job.InputJson) ?? new();
        input["name"] = $"Rerun: {job.Name ?? job.CapabilitySlug}";
        input["rationale"] = $"Rerun of job {job.Id}";
        if (RemoteNodeOf(job, nodes) is { } nodeId)
            input[PlacementRequest.Member] = new Dictionary<string, object?> { ["nodeId"] = nodeId };
        return JsonSerializer.Serialize(input);
    }

    /// <summary>The remote node a job ran on, or null for node zero (its id, the legacy id, the alias or a row with none).</summary>
    private static string? RemoteNodeOf(JobRecord job, INodeRegistry? nodes)
        => nodes is not null && job.NodeId is { } nodeId
           && nodeId != nodes.LocalNodeId && nodeId != nodes.LegacyNodeId && nodeId != INodeRegistry.LocalAlias
            ? nodeId
            : null;

    internal static void ApplyRerunCredentials(
        HttpContext context,
        HttpRequestMessage request,
        JobProvenance provenance,
        Guid parentJobId)
    {
        var parent = ExecutionContextScope.Current;
        if (parent is not null)
        {
            var child = parent with
            {
                ExecutionId = Guid.NewGuid().ToString(),
                ParentExecutionId = parent.ExecutionId,
                Context =
                [
                    .. parent.Context.Take(15),
                    new ExecutionContextReference("compute-job", parentJobId.ToString()),
                ],
                Trace = (parent.Trace ?? new ExecutionTrace()) with
                {
                    ParentJobId = parentJobId.ToString(),
                },
            };
            var issuer = context.RequestServices.GetRequiredService<IExecutionTokenIssuer>();
            var issued = issuer.Issue(child, context.User);
            request.Headers.TryAddWithoutValidation(
                "Authorization", $"Bearer {issued.AccessToken}");
            return;
        }

        request.Headers.TryAddWithoutValidation("X-Compute-Provenance", provenance.ToJson());
        if (context.Request.Headers.TryGetValue("Authorization", out var authorization))
            request.Headers.TryAddWithoutValidation("Authorization", authorization.ToArray());
    }

    internal sealed record TranscriptEvent(int Id, string Role, string EventType, string? Content, string? ToolName, string? ToolInput, string? ToolResult, string Timestamp);

    internal static List<TranscriptEvent> ParseStreamOutputToEvents(string streamOutput, DateTimeOffset? baseTime)
    {
        var events = new List<TranscriptEvent>();
        var nextId = 1;
        var baseMs = (baseTime ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        var startedStr = (baseTime ?? DateTimeOffset.UtcNow).ToString("O");

        var thinkingContent = new StringBuilder();
        string? thinkingTs = null;
        var textContent = new StringBuilder();
        string? textTs = null;
        var hadDeltas = false;

        void FlushDeltas()
        {
            if (thinkingContent.Length > 0)
            {
                events.Add(new TranscriptEvent(nextId++, "assistant", "thinking", thinkingContent.ToString(), null, null, null, thinkingTs ?? startedStr));
                thinkingContent.Clear();
                thinkingTs = null;
            }
            if (textContent.Length > 0)
            {
                events.Add(new TranscriptEvent(nextId++, "assistant", "text", textContent.ToString(), null, null, null, textTs ?? startedStr));
                textContent.Clear();
                textTs = null;
            }
        }

        foreach (var line in streamOutput.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            // Lines may be prefixed with ISO8601 timestamp + tab
            string? ts = null;
            var json = trimmed;
            var tabIdx = trimmed.IndexOf('\t');
            if (tabIdx is >= 20 and <= 40)
            {
                var maybeTsStr = trimmed[..tabIdx];
                if (DateTimeOffset.TryParse(maybeTsStr, out var parsedTs))
                {
                    ts = parsedTs.ToString("O");
                    json = trimmed[(tabIdx + 1)..];
                }
            }

            JsonDocument? doc = null;
            try { doc = JsonDocument.Parse(json); }
            catch { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (ts is null && root.TryGetProperty("timestamp", out var nativeTimestamp)
                    && nativeTimestamp.ValueKind == JsonValueKind.Number
                    && nativeTimestamp.TryGetInt64(out var nativeTimestampMs))
                    ts = DateTimeOffset.FromUnixTimeMilliseconds(nativeTimestampMs).ToString("O");
                var fallbackTs = ts ?? DateTimeOffset.FromUnixTimeMilliseconds(baseMs + nextId).ToString("O");

                // OpenCode's JSON stream is already normalized into native part events. Keep
                // those parts authoritative instead of expecting the Claude stream envelope.
                if (type is "text" or "content" or "thinking" or "reasoning"
                    or "tool_use" or "tool_call" or "tool_result" or "error" or "status")
                {
                    var part = root.TryGetProperty("part", out var nativePart)
                        && nativePart.ValueKind == JsonValueKind.Object ? nativePart : root;
                    static string? StringAt(JsonElement value, params string[] names)
                    {
                        foreach (var name in names)
                            if (value.TryGetProperty(name, out var property)
                                && property.ValueKind == JsonValueKind.String)
                                return property.GetString();
                        return null;
                    }
                    static bool ObjectAt(JsonElement value, out JsonElement property, params string[] names)
                    {
                        foreach (var name in names)
                            if (value.TryGetProperty(name, out property)) return true;
                        property = default;
                        return false;
                    }

                    if (type is "text" or "content")
                    {
                        var content = StringAt(part, "text", "content") ?? StringAt(root, "text", "content");
                        if (!string.IsNullOrEmpty(content))
                            events.Add(new TranscriptEvent(nextId++, "assistant", "text", content,
                                null, null, null, fallbackTs));
                    }
                    else if (type is "thinking" or "reasoning")
                    {
                        var content = StringAt(part, "text", "thinking", "content")
                            ?? StringAt(root, "thinking", "content");
                        if (!string.IsNullOrEmpty(content))
                            events.Add(new TranscriptEvent(nextId++, "assistant", "thinking", content,
                                null, null, null, fallbackTs));
                    }
                    else if (type is "tool_use" or "tool_call")
                    {
                        var toolName = StringAt(part, "tool", "name") ?? StringAt(root, "tool", "name");
                        string? toolInput = null;
                        string? toolResult = null;
                        if (part.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.Object)
                        {
                            if (ObjectAt(state, out var input, "input", "arguments"))
                                toolInput = input.ValueKind == JsonValueKind.String ? input.GetString() : input.GetRawText();
                            if (ObjectAt(state, out var output, "output", "result"))
                                toolResult = output.ValueKind == JsonValueKind.String ? output.GetString() : output.GetRawText();
                            if (string.Equals(StringAt(state, "status"), "error", StringComparison.OrdinalIgnoreCase)
                                && ObjectAt(state, out var error, "error"))
                                toolResult = error.ValueKind == JsonValueKind.String
                                    ? $"Error: {error.GetString()}"
                                    : $"Error: {error.GetRawText()}";
                        }
                        if (toolInput is null && ObjectAt(root, out var rootInput, "input", "arguments"))
                            toolInput = rootInput.ValueKind == JsonValueKind.String ? rootInput.GetString() : rootInput.GetRawText();
                        events.Add(new TranscriptEvent(nextId++, "assistant", "tool_use", null,
                            toolName, toolInput, toolResult, fallbackTs));
                    }
                    else if (type == "tool_result")
                    {
                        var content = StringAt(part, "text", "content", "output", "result")
                            ?? StringAt(root, "content", "output", "result") ?? part.GetRawText();
                        events.Add(new TranscriptEvent(nextId++, "user", "tool_result", content,
                            null, null, content, fallbackTs));
                    }
                    else if (type == "error")
                    {
                        var content = StringAt(part, "text", "message", "error")
                            ?? StringAt(root, "message", "error") ?? "OpenCode execution error";
                        events.Add(new TranscriptEvent(nextId++, "assistant", "error", content,
                            null, null, null, fallbackTs));
                    }
                    else
                    {
                        var content = StringAt(part, "status", "text") ?? StringAt(root, "status") ?? "status";
                        events.Add(new TranscriptEvent(nextId++, "system", "system", content,
                            null, null, null, fallbackTs));
                    }
                    continue;
                }

                if (type == "stream_event")
                {
                    if (root.TryGetProperty("event", out var evt)
                        && evt.TryGetProperty("type", out var evtType) && evtType.GetString() == "content_block_delta"
                        && evt.TryGetProperty("delta", out var delta)
                        && delta.TryGetProperty("type", out var deltaType))
                    {
                        var dt = deltaType.GetString();
                        if (dt == "thinking_delta" && delta.TryGetProperty("thinking", out var th))
                        {
                            thinkingTs ??= ts;
                            thinkingContent.Append(th.GetString());
                            hadDeltas = true;
                        }
                        else if (dt == "text_delta" && delta.TryGetProperty("text", out var tx))
                        {
                            textTs ??= ts;
                            textContent.Append(tx.GetString());
                            hadDeltas = true;
                        }
                    }
                    continue;
                }

                if (type == "assistant" || type == "result") FlushDeltas();

                if (type == "assistant")
                {
                    if (!root.TryGetProperty("message", out var msg)) continue;
                    if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;

                    foreach (var block in content.EnumerateArray())
                    {
                        var bt = block.TryGetProperty("type", out var btt) ? btt.GetString() : null;
                        if (hadDeltas && (bt == "thinking" || bt == "text")) continue;

                        if (bt == "thinking" && block.TryGetProperty("thinking", out var thTxt))
                            events.Add(new TranscriptEvent(nextId++, "assistant", "thinking", thTxt.GetString(), null, null, null, fallbackTs));
                        else if (bt == "text" && block.TryGetProperty("text", out var txt))
                            events.Add(new TranscriptEvent(nextId++, "assistant", "text", txt.GetString(), null, null, null, fallbackTs));
                        else if (bt == "tool_use")
                        {
                            var toolName = block.TryGetProperty("name", out var tn) ? tn.GetString() : null;
                            string? toolInput = null;
                            if (block.TryGetProperty("input", out var inp))
                                toolInput = inp.ValueKind == JsonValueKind.String ? inp.GetString() : inp.GetRawText();
                            events.Add(new TranscriptEvent(nextId++, "assistant", "tool_use", null, toolName, toolInput, null, fallbackTs));
                        }
                    }
                }
                else if (type == "user")
                {
                    if (!root.TryGetProperty("message", out var msg)) continue;
                    if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;

                    foreach (var block in content.EnumerateArray())
                    {
                        var bt = block.TryGetProperty("type", out var btt) ? btt.GetString() : null;
                        if (bt != "tool_result") continue;
                        var rc = block.TryGetProperty("content", out var bc)
                            ? (bc.ValueKind == JsonValueKind.String ? bc.GetString()! : bc.GetRawText())
                            : block.GetRawText();
                        events.Add(new TranscriptEvent(nextId++, "user", "tool_result", rc, null, null, rc, fallbackTs));
                    }
                }
                else if (type == "result")
                {
                    var resultText = root.TryGetProperty("result", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() : null;
                    var subtype = root.TryGetProperty("subtype", out var st) ? st.GetString() : null;
                    int inputTok = 0, outputTok = 0;
                    double? costUsd = null;
                    if (root.TryGetProperty("usage", out var usage))
                    {
                        if (usage.TryGetProperty("input_tokens", out var it)) inputTok = it.GetInt32();
                        if (usage.TryGetProperty("output_tokens", out var ot)) outputTok = ot.GetInt32();
                    }
                    if (root.TryGetProperty("total_cost_usd", out var cost)) costUsd = cost.GetDouble();

                    var summary = $"subtype={subtype} in={inputTok} out={outputTok}" + (costUsd.HasValue ? $" cost=${costUsd:F4}" : "");
                    events.Add(new TranscriptEvent(nextId++, "system", "result", resultText ?? summary, null, null, null, fallbackTs));
                }
                else if (type == "system")
                {
                    var model = root.TryGetProperty("model", out var m) ? m.GetString() : null;
                    var subtype = root.TryGetProperty("subtype", out var st) ? st.GetString() : null;
                    var content = model != null ? $"model={model}" : (subtype ?? "system");
                    events.Add(new TranscriptEvent(nextId++, "system", "system", content, null, null, null, fallbackTs));
                }
            }
        }

        FlushDeltas();

        // Aggregate: merge consecutive same-role/same-type text/thinking; collapse tool_result into preceding tool_use
        var aggregated = new List<TranscriptEvent>();
        foreach (var evt in events)
        {
            // Remap user text to "prompt"
            var e = evt.Role == "user" && evt.EventType == "text" ? evt with { EventType = "prompt" } : evt;
            var last = aggregated.Count > 0 ? aggregated[^1] : null;

            if (last != null && last.EventType == e.EventType && last.Role == e.Role
                && (e.EventType == "text" || e.EventType == "thinking"))
            {
                aggregated[^1] = last with { Content = (last.Content ?? "") + (e.Content ?? "") };
            }
            else if (last != null && last.EventType == "tool_use" && e.EventType == "tool_result")
            {
                aggregated[^1] = last with { ToolResult = e.ToolResult ?? e.Content };
            }
            else
            {
                aggregated.Add(e);
            }
        }

        return aggregated;
    }

    private static DateTimeOffset _startTime;

    private sealed record JobBackfillRequest(JobProvenance Provenance,
        Dictionary<string, string>? FieldAssurance, string? RuleVersion, string? Source);

    public static void Initialize() => _startTime = DateTimeOffset.UtcNow;

    internal const string ControlNodeDescription =
        "The node the capability runs on: a /nodes id or 'local'. Omitted, it is this node (node zero), as before. "
        + "A node the caller may not use is 404 node_not_found, the same answer as an unknown id; a remote node the caller "
        + "may use but that cannot run work is 409 node_offline or node_not_eligible (with its reason). On an eligible remote "
        + "node the call starts or stops the runtime its owner registered there for the capability (runtime.start/stop, by "
        + "id only; node zero's provider is untouched) and answers {slug, provider, nodeId, runtime, status}; 422 "
        + "provider_unavailable_on_node with availableOn when no runtime there serves it, 409 runtime_not_managed for one "
        + "its owner runs (attach mode), 409 runtime_disabled when its owner disabled it, 409 runtime_stopping for a start "
        + "while a stop is still in progress (retry once it reports stopped).";

    /// <summary>
    /// The node a control call names in <c>?nodeId=</c>, checked as placement is (<see cref="NodeAccess"/>):
    /// null when it is node zero or absent, else the answer to return.
    /// </summary>
    internal static IResult? ControlNode(HttpContext ctx, INodeRegistry? nodes) => ControlNode(ctx, nodes, out _);

    /// <summary>
    /// The same, and the remote node it names: <paramref name="remoteNodeId"/> is null for node zero (its id, its legacy
    /// id or <c>local</c>) and for no node, so every node-zero call runs exactly as before.
    /// </summary>
    internal static IResult? ControlNode(HttpContext ctx, INodeRegistry? nodes, out string? remoteNodeId)
    {
        remoteNodeId = null;
        var requested = ctx.Request.Query["nodeId"].FirstOrDefault();
        if (string.IsNullOrEmpty(requested)) return null;
        if (PlacementParser.ResolveNode(new PlacementRequest(requested, null, null, null), nodes, ctx.User, out var resolved) is { } error)
            return error.ToResult();
        if (nodes is not null && resolved is not null && resolved != INodeRegistry.LocalAlias && resolved != nodes.LocalNodeId)
            remoteNodeId = resolved;
        return null;
    }
}

/// <summary>One provider on a remote node in <c>/status</c> (design 3.1).</summary>
public sealed record RemoteProviderStatus(string NodeId, string Provider, string Status, bool Available, string? Reason, string? Accelerator);
