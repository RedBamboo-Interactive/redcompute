using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using RedCompute.App.Services.Jobs;
using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;
using RedCompute.Core.Storage;

namespace RedCompute.App.Api.Endpoints;

internal static class JobApiResponse
{
    public static readonly string OutputDirectory = ComputeStorage.Current.Outputs;

    private const string StageDescription =
        "admitted=durably accepted but not invoked; waiting=Running while waiting for the provider/GPU and before its first progress signal; executing=the provider has emitted progress; completed, failed, cancelled, skipped, and timed_out mirror terminal outcomes.";

    public static Dictionary<string, object?> Progress(JobRecord job, string? outputDirectory = null,
        INodeRegistry? nodes = null)
    {
        var response = Common(job, outputDirectory, nodes);
        response["id"] = job.Id;
        response["status"] = job.Status.ToString();
        response["progress"] = job.Progress;
        response["errorMessage"] = job.ErrorMessage;
        response["durationMs"] = job.DurationMs;
        response["resultJson"] = job.ResultJson;
        return response;
    }

    public static Dictionary<string, object?> Details(JobRecord job, string? outputDirectory = null,
        INodeRegistry? nodes = null, bool includeBodyDigests = false)
    {
        var response = Common(job, outputDirectory, nodes);
        response["id"] = job.Id;
        response["capability"] = job.CapabilitySlug;
        response["providerName"] = job.ProviderName;
        response["status"] = job.Status.ToString();
        response["queuedAt"] = job.QueuedAt;
        response["startedAt"] = job.StartedAt;
        response["completedAt"] = job.CompletedAt;
        response["durationMs"] = job.DurationMs;
        response["progress"] = job.Progress;
        response["input"] = job.InputJson;
        // Existing compatibility fields remain unchanged. New projections below never
        // include OutputLocation or any other filesystem path.
        response["outputLocation"] = job.OutputLocation;
        response["outputSizeBytes"] = job.OutputSizeBytes;
        response["outputContentType"] = job.OutputContentType;
        response["resultJson"] = job.ResultJson;
        if (includeBodyDigests)
            response["bodyDigests"] = new
            {
                inputSha256 = BodySha256(job.InputJson),
                resultSha256 = BodySha256(job.ResultJson),
            };
        response["errorMessage"] = job.ErrorMessage;
        response["errorDetails"] = job.ErrorDetails;
        response["name"] = job.Name;
        response["rationale"] = job.Rationale;
        response["costUsd"] = job.CostUsd;
        response["userId"] = job.UserId;
        response["confidential"] = job.Confidential;
        response["keepResident"] = job.KeepResident;
        response["supervisorSessionId"] = job.SupervisorSessionId;
        response["userName"] = job.UserName;
        response["userAvatarUrl"] = job.UserAvatarUrl;
        response["externalExecution"] = job.ExternalExecution;
        response["parentJobId"] = job.ParentJobId;
        response["attemptCount"] = job.AttemptCount;
        response["leaseOwner"] = job.LeaseOwner;
        response["leaseExpiresAt"] = job.LeaseExpiresAt;
        response["creationProvenance"] = job.CreationProvenance;
        response["auditComplete"] = JobTrackingService.IsAuditComplete(job.CreationProvenance);
        return response;
    }

    private static string? BodySha256(string? body) => body is null
        ? null
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    /// <summary>The node that executes the job: a row older than node ids reads as the legacy node.</summary>
    internal static string? NodeId(JobRecord job, INodeRegistry? nodes)
        => nodes is null ? job.NodeId : nodes.Resolve(job.NodeId);

    private static Dictionary<string, object?> Common(JobRecord job, string? outputDirectory, INodeRegistry? nodes)
    {
        var response = new Dictionary<string, object?>
        {
            ["terminal"] = JobTrackingService.IsTerminal(job.Status),
            ["nodeId"] = NodeId(job, nodes),
        };
        // Only a job whose request carried placement has it, so every other job reads as before.
        if (job.PlacementWhy is { } why)
            response["placement"] = new { resolved = new { nodeId = NodeId(job, nodes), why } };
        foreach (var (key, value) in Rest(job, outputDirectory)) response[key] = value;
        return response;
    }

    private static Dictionary<string, object?> Rest(JobRecord job, string? outputDirectory) => new()
    {
        ["stage"] = Stage(job),
        ["result"] = ParseResultObject(job.ResultJson),
        ["outputs"] = Outputs(job, outputDirectory ?? OutputDirectory),
        ["links"] = new
        {
            self = $"/jobs/{job.Id}",
            progress = $"/{job.CapabilitySlug}/jobs/{job.Id}/progress",
            output = $"/{job.CapabilitySlug}/jobs/{job.Id}/output",
            lifecycleEvents = $"/jobs/{job.Id}/lifecycle-events",
        },
    };

    internal static string Stage(JobRecord job) => job.Status switch
    {
        JobStatus.Queued => "admitted",
        JobStatus.Running when job.ProviderStartedAt is null => "waiting",
        JobStatus.Running => "executing",
        JobStatus.Completed => "completed",
        JobStatus.Failed => "failed",
        JobStatus.Cancelled => "cancelled",
        JobStatus.Skipped => "skipped",
        JobStatus.TimedOut => "timed_out",
        _ => job.Status.ToString().ToLowerInvariant(),
    };

    private static JsonObject? ParseResultObject(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson)) return null;
        try { return JsonNode.Parse(resultJson) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static object[] Outputs(JobRecord job, string outputDirectory)
    {
        var artifacts = JobArtifactStore.ListAvailable(job.Id, outputDirectory,
            job.OutputLocation, job.OutputContentType);
        if (artifacts.Count == 0) return [];

        var baseUrl = $"/{job.CapabilitySlug}/jobs/{job.Id}/output";
        return artifacts.Select((artifact, index) => new
        {
            url = index == 0 ? baseUrl : ArtifactUrl(baseUrl, artifact.Name),
            contentType = artifact.ContentType,
            sizeBytes = new FileInfo(artifact.Path).Length,
        }).Cast<object>().ToArray();
    }

    private static string ArtifactUrl(string baseUrl, string name)
    {
        if (name.StartsWith("clip-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var clip))
            return $"{baseUrl}?clip={clip}";
        return $"{baseUrl}?artifact={Uri.EscapeDataString(name)}";
    }

    public static object ProgressSchema => Schema(includeDetails: false);
    public static object DetailSchema => Schema(includeDetails: true);

    private static object Schema(bool includeDetails)
    {
        var properties = new Dictionary<string, object>
        {
            ["id"] = Field("string", "Job UUID."),
            ["status"] = Field("string", "Compatibility lifecycle status."),
            ["progress"] = Field("number", "Provider progress from 0 to 1; nullable."),
            ["errorMessage"] = Field("string", "Real terminal error when available; nullable."),
            ["durationMs"] = Field("integer", "Elapsed execution duration for terminal jobs; nullable."),
            ["resultJson"] = Field("string", "Compatibility raw result JSON string; nullable."),
            ["terminal"] = Field("boolean", "True for Completed, Failed, Cancelled, Skipped, or TimedOut."),
            ["nodeId"] = Field("string", "The node (computer) that executes the job; see GET /nodes. Jobs older than node ids report the local node."),
            ["placement"] = new
            {
                type = "object",
                description = "Present only when the request carried placement: where the job was placed and why. Display only.",
                properties = new
                {
                    resolved = new
                    {
                        type = "object",
                        properties = new
                        {
                            nodeId = Field("string", "The executing node, as nodeId."),
                            why = new { type = "string", description = "explicit: the caller named the node; default: the capability's default node; local: Automatic chose node zero; gpu: Automatic chose a node with a GPU.",
                                @enum = new[] { "explicit", "default", "local", "gpu" } },
                        },
                    },
                },
            },
            ["stage"] = new { type = "string", description = StageDescription,
                @enum = new[] { "admitted", "waiting", "executing", "completed", "failed", "cancelled", "skipped", "timed_out" } },
            ["result"] = Field("object", "resultJson parsed only when it is a JSON object; otherwise null."),
            ["outputs"] = new
            {
                type = "array",
                description = "Downloadable artifacts with service-relative URLs; empty when no file output exists.",
                items = new { type = "object", properties = new { url = Field("string", "Service-relative output URL."), contentType = Field("string", "Artifact media type."), sizeBytes = Field("integer", "Artifact byte length.") } },
            },
            ["links"] = new
            {
                type = "object",
                properties = new { self = Field("string", "Job details URL."), progress = Field("string", "Capability progress URL."), output = Field("string", "Primary output URL."), lifecycleEvents = Field("string", "Lifecycle audit URL.") },
            },
        };
        if (includeDetails)
        {
            properties["input"] = Field("string", "Original stored InputJson string.");
            properties["bodyDigests"] = new
            {
                type = "object",
                description = "Present with includeBodyDigests=true. Lowercase SHA-256 of the decoded UTF-8 input and result strings.",
                properties = new
                {
                    inputSha256 = Field("string", "SHA-256 of input."),
                    resultSha256 = new { type = new[] { "string", "null" }, description = "SHA-256 of resultJson. Null for an absent result." },
                },
            };
            properties["capability"] = Field("string", "Capability slug.");
            properties["providerName"] = Field("string", "Provider name.");
            properties["queuedAt"] = Field("string", "Admission timestamp.");
            properties["startedAt"] = Field("string", "Invocation timestamp; nullable.");
            properties["completedAt"] = Field("string", "Terminal timestamp; nullable.");
        }
        return new { type = "object", properties };
    }

    private static object Field(string type, string description) => new { type, description };
}

/// <summary>The half-open <c>[since, until)</c> range of a job listing, parsed strictly from its query.</summary>
internal readonly record struct JobTimeRange(DateTimeOffset? Since, DateTimeOffset? Until)
{
    private static readonly string[] Iso8601 =
    [
        "yyyy-MM-dd",
        "yyyy-MM-dd'T'HH:mm",
        "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
    ];

    public static bool TryParse(string? since, string? until, out JobTimeRange range, out IResult? error)
    {
        range = default;
        error = null;
        if (!TryReadInstant(since, out var from))
        {
            error = Invalid("invalid_since", "since");
            return false;
        }
        if (!TryReadInstant(until, out var to))
        {
            error = Invalid("invalid_until", "until");
            return false;
        }
        if (from > to)
        {
            error = Results.BadRequest(new { error = "invalid_range", message = "since must not be after until" });
            return false;
        }
        range = new(from, to);
        return true;
    }

    private static bool TryReadInstant(string? value, out DateTimeOffset? instant)
    {
        instant = null;
        if (value is null) return true;
        if (!DateTimeOffset.TryParseExact(value, Iso8601, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed))
            return false;
        instant = parsed;
        return true;
    }

    // A '+' in a query string decodes to a space, so an unescaped offset lands here too.
    private static IResult Invalid(string code, string name) => Results.BadRequest(new
    {
        error = code,
        message = $"{name} must be an ISO 8601 instant such as 2026-11-03T03:00:00Z; escape a + in an offset as %2B",
    });
}

internal static class JobLongPoll
{
    public const int MaximumSeconds = 60;

    public static bool TryParse(HttpContext context, out int seconds, out IResult? error)
    {
        seconds = 0;
        error = null;
        if (!context.Request.Query.TryGetValue("waitSeconds", out var raw)) return true;
        if (raw.Count != 1 || !int.TryParse(raw[0], NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed))
        {
            error = Results.BadRequest(new
            {
                error = "invalid_wait_seconds",
                message = $"waitSeconds must be an integer; values are clamped to 0..{MaximumSeconds}",
            });
            return false;
        }
        seconds = Math.Clamp(parsed, 0, MaximumSeconds);
        return true;
    }

    public static async Task WaitAsync(
        JobTrackingService tracker, Guid id, int seconds, CancellationToken cancellationToken)
    {
        if (seconds > 0)
            await tracker.WaitForTerminalAsync(id, TimeSpan.FromSeconds(seconds), cancellationToken);
    }
}
