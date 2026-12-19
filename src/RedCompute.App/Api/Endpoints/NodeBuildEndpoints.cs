using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Nodes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;

namespace RedCompute.App.Api.Endpoints;

/// <summary>
/// The <c>build.v1</c> node runtime's API (W21): a RedLeaf extension (Release Manager) starts a named recipe on a paired
/// node, follows it, cancels it and fetches what it produced, through the kernel's <c>/compute</c> proxy. Every route
/// needs the node's owner: only its owner, in person or through the owner's own
/// Agent (an admin who is not the owner is refused, as is the kernel with no person); anyone else gets the same 404 <c>node_not_found</c> as for an
/// unknown node. The recipes themselves are the node owner's, provisioned on that machine (<c>leaf-node runtime provision
/// build.v1</c>): the server sends a recipe name, the expected recipe commit and typed parameters, never a path or a
/// program. Each call is one signed command to the node (<see cref="BuildRuntimeGrant"/>); the node's own answer and
/// status are returned as they came.
/// </summary>
public static partial class NodeBuildEndpoints
{
    private const int MaxBodyBytes = 32 * 1024;

    [GeneratedRegex("^[A-Za-z0-9._:-]{8,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex RequestIdGrammar();

    public static void Map(EndpointRegistry endpoints, NodeHub hub)
    {
        endpoints.MapPost("/nodes/{id}/build/runs",
            "Starts a recipe of the node's build runtime. Body {requestId, recipe, expectedCommit, parameters?}: requestId (8-100 of A-Z a-z 0-9 . _ : -) makes the start idempotent (the same id returns the same run, 200, idempotent true; another body under it is 409 request_conflict); recipe is a name from the manifest the node's owner provisioned; expectedCommit is the lower-case 40-character commit of the recipe repository the node must hold: the node refuses unless that checkout is clean, at that commit, and the commit is reachable from its origin/main (recipe_repo_dirty, recipe_commit_mismatch, recipe_commit_not_on_main, recipe_origin_main_unknown); parameters are the recipe's typed values (sha, guid, id, enum, int), never paths or free text (invalid_parameter). One run at a time per node (409 build_busy). 202 with the run {runId, state, step, ...}; typed errors {error: {code, message}}.",
            async Task<IResult> (string id, HttpContext context) =>
            {
                var body = await BodyAsync(context);
                if (body is null || body.Any(member => member.Key is not ("requestId" or "recipe" or "expectedCommit" or "parameters")))
                    return Error(400, "invalid_request", "The body is one JSON object {requestId, recipe, expectedCommit, parameters?}.");
                var requestId = Text(body, "requestId");
                var recipe = Text(body, "recipe");
                var commit = Text(body, "expectedCommit");
                if (requestId is null || !RequestIdGrammar().IsMatch(requestId))
                    return Error(400, "invalid_request", "requestId is 8 to 100 characters of A-Z a-z 0-9 . _ : -.");
                if (!BuildRuntimeProtocol.IsRecipeName(recipe) || !BuildRuntimeProtocol.IsCommitSha(commit))
                    return Error(400, "invalid_request", "recipe is a recipe name and expectedCommit a lower-case 40-character commit.");
                if (body["parameters"] is not null and not JsonObject)
                    return Error(400, "invalid_request", "parameters is an object.");
                var payload = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
                {
                    ["recipe"] = recipe, ["expectedCommit"] = commit, ["parameters"] = body["parameters"]?.DeepClone() ?? new JsonObject(),
                });
                return await CallAsync(hub, context, id, BuildRuntimeOperation.Start, requestId, payload);
            })
            .WithParam("requestId", "string", location: ParamLocation.Body, description: "Idempotency key of this start")
            .WithParam("recipe", "string", location: ParamLocation.Body, description: "A recipe name from the node's manifest")
            .WithParam("expectedCommit", "string", location: ParamLocation.Body, description: "The recipe repository commit the node must hold (40 lower-case hex)")
            .WithParam("parameters", "object", location: ParamLocation.Body, description: "The recipe's typed parameters");

        endpoints.MapGet("/nodes/{id}/build/runs/{runId}",
            "One build run on the node: {runId, recipe, state (running|succeeded|failed|cancelled; a run past its time limit is failed with errorCode run_timed_out), step, exitCode, startedAt, endedAt, expectedCommit, manifestSha256, errorCode, errorMessage, lastEventSeq, ackedThrough, result (the recipe's result.json, when it wrote one and the run ended), artifacts [{name, size, sha256}]}. 404 run_unknown.",
            async Task<IResult> (string id, string runId, HttpContext context) =>
                RunId(runId) is { } refused ? refused
                : await CallAsync(hub, context, id, BuildRuntimeOperation.Inspect, NewRequestId(), Payload(new JsonObject { ["runId"] = runId })));

        endpoints.MapGet("/nodes/{id}/build/runs/{runId}/events",
            "Reads the run's durable event log after a cursor: {events [{seq, at, kind (output|step|state|notice), stream, text, step, state}], nextCursor, firstAvailable, lastSeq, trimmed, state, complete}. The cursor is the last seq the caller stored (default 0); it survives link drops and node restarts. maxBytes bounds the answer (1024-524288). Events up to a cursor are dropped after POST .../events/ack.",
            async Task<IResult> (string id, string runId, HttpContext context) =>
            {
                if (RunId(runId) is { } refused) return refused;
                var payload = new JsonObject { ["runId"] = runId };
                if (context.Request.Query["after"].FirstOrDefault() is { } after)
                {
                    if (!ulong.TryParse(after, out var cursor)) return Error(400, "invalid_request", "after is a non-negative integer.");
                    payload["after"] = cursor;
                }
                if (context.Request.Query["maxBytes"].FirstOrDefault() is { } maxBytes)
                {
                    if (!long.TryParse(maxBytes, out var limit)) return Error(400, "invalid_request", "maxBytes is an integer.");
                    payload["maxBytes"] = limit;
                }
                return await CallAsync(hub, context, id, BuildRuntimeOperation.ReadEvents, NewRequestId(), Payload(payload));
            })
            .WithParam("after", "integer", location: ParamLocation.Query, description: "The last event seq already stored (default 0)")
            .WithParam("maxBytes", "integer", location: ParamLocation.Query, description: "At most this many bytes of events");

        endpoints.MapPost("/nodes/{id}/build/runs/{runId}/events/ack",
            "Tells the node the events through {through} were stored; it drops them. 400 cursor_ahead past the last event.",
            async Task<IResult> (string id, string runId, HttpContext context) =>
            {
                if (RunId(runId) is { } refused) return refused;
                var body = await BodyAsync(context);
                if (body is null || body.Count != 1 || body["through"] is not JsonValue through || !through.TryGetValue<ulong>(out var upTo))
                    return Error(400, "invalid_request", "The body is {through: <seq>}.");
                return await CallAsync(hub, context, id, BuildRuntimeOperation.AcknowledgeEvents, NewRequestId(),
                    Payload(new JsonObject { ["runId"] = runId, ["through"] = upTo }));
            })
            .WithParam("through", "integer", location: ParamLocation.Body, description: "The last event seq stored");

        endpoints.MapPost("/nodes/{id}/build/runs/{runId}/cancel",
            "Cancels the run: its whole process tree is killed (a Job Object on Windows, the process group on Linux); answers the run once it has ended (state cancelled). A finished run is answered as it is.",
            async Task<IResult> (string id, string runId, HttpContext context) =>
                RunId(runId) is { } refused ? refused
                : await CallAsync(hub, context, id, BuildRuntimeOperation.Cancel, NewRequestId(), Payload(new JsonObject { ["runId"] = runId })));

        endpoints.MapGet("/nodes/{id}/build/runs/{runId}/artifacts/{name}",
            "Streams one artefact a finished run listed (application/octet-stream). Content-Length is its size and X-Leaf-Artifact-Sha256 the SHA-256 the node recorded when the run ended; the node link also closes the transfer with the byte count and SHA-256 of what it sent, and a mismatch ends the response short of its Content-Length. The caller compares the bytes' SHA-256 with the header (and with the run's artifacts list). 409 run_not_finished, 404 artifact_unknown, 409 artifact_changed.",
            async Task<IResult> (string id, string runId, string name, HttpContext context) =>
            {
                if (RunId(runId) is { } refused) return refused;
                if (!BuildRuntimeProtocol.IsArtifactName(name)) return Error(400, "invalid_request", "name is a plain artefact file name.");
                return await CallAsync(hub, context, id, BuildRuntimeOperation.FetchArtifact, NewRequestId(),
                    Payload(new JsonObject { ["runId"] = runId, ["name"] = name }), stream: true);
            });
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("N");

    private static byte[] Payload(JsonObject payload) => JsonSerializer.SerializeToUtf8Bytes(payload);

    private static IResult? RunId(string runId)
        => BuildRuntimeProtocol.IsRunId(runId) ? null : Error(400, "invalid_request", "runId is 32 lower-case hex characters.");

    private static string? Text(JsonObject body, string name)
        => body[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static IResult Error(int status, string code, string message)
        => Results.Json(new { error = code, message }, statusCode: status);

    private static async Task<JsonObject?> BodyAsync(HttpContext context)
    {
        if (context.Request.ContentLength is 0 or null && !context.Request.Headers.ContainsKey("Transfer-Encoding")) return null;
        try
        {
            using var reader = new StreamReader(context.Request.Body);
            var buffer = new char[MaxBodyBytes + 1];
            var read = await reader.ReadBlockAsync(buffer, context.RequestAborted);
            return read is 0 or > MaxBodyBytes ? null : JsonNode.Parse(new string(buffer, 0, read)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<IResult> CallAsync(NodeHub hub, HttpContext context, string nodeId, BuildRuntimeOperation operation,
        string requestId, byte[] payload, bool stream = false)
    {
        BuildCommandResponse answer;
        try
        {
            answer = await hub.SendBuildCommandAsync(context.User, nodeId, context.Request.Query["runtime"].FirstOrDefault(), operation,
                requestId, payload, stream, context.RequestAborted);
        }
        catch (NodeHubException error)
        {
            var status = error.Code switch
            {
                "node_not_found" => 404,
                "node_unavailable" or "build_runtime_unavailable" or "build_runtime_ambiguous" => 409,
                "secure_node_link_required" => 409,
                _ => 502,
            };
            return Error(status, error.Code, error.Message);
        }
        catch (ForwardException error)
        {
            return Error(502, "build_forward_" + error.Code, error.Message);
        }
        catch (HttpRequestException error)
        {
            return Error(502, "build_node_unreachable", error.InnerException is ForwardException inner ? inner.Message : error.Message);
        }
        catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Error(504, "build_node_timeout", "The node did not answer in time.");
        }

        if (stream && answer.Response.IsSuccessStatusCode) return new StreamedArtifact(answer);
        try
        {
            var bytes = await answer.Response.Content.ReadAsByteArrayAsync(context.RequestAborted);
            return Results.Text(Encoding.UTF8.GetString(bytes), "application/json", Encoding.UTF8, (int)answer.Response.StatusCode);
        }
        finally
        {
            answer.Dispose();
        }
    }

    /// <summary>An artefact copied from the node's answer as it arrives; a failure mid-way aborts the connection (never a padded body).</summary>
    private sealed class StreamedArtifact(BuildCommandResponse answer) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            using (answer)
            {
                var response = answer.Response;
                context.Response.StatusCode = (int)response.StatusCode;
                context.Response.ContentType = "application/octet-stream";
                context.Response.Headers.CacheControl = "no-store";
                if (response.Content.Headers.ContentLength is { } length) context.Response.ContentLength = length;
                if (response.Headers.TryGetValues("x-leaf-artifact-sha256", out var sha) || response.Content.Headers.TryGetValues("x-leaf-artifact-sha256", out sha))
                    context.Response.Headers["X-Leaf-Artifact-Sha256"] = sha.First();
                try
                {
                    await using var body = await response.Content.ReadAsStreamAsync(context.RequestAborted);
                    await body.CopyToAsync(context.Response.Body, context.RequestAborted);
                }
                catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
                {
                    context.Abort();
                }
            }
        }
    }
}
