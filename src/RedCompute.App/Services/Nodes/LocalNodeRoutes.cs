using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IEndpointRouteBuilder = Microsoft.AspNetCore.Routing.IEndpointRouteBuilder;
using RedCompute.App.Api.Endpoints;
using RedCompute.Core.Nodes;
using RedCompute.NodeLink.Local;

namespace RedCompute.App.Services.Nodes;

/// <summary>This machine's own leaf-node, reached over its same-user control channel; tests replace it.</summary>
public interface ILocalLeafNode
{
    /// <summary>The agent's answer, or null when no leaf-node agent runs for this OS user.</summary>
    Task<JsonObject?> SendAsync(JsonObject request, TimeSpan timeout, CancellationToken ct);
}

/// <summary>The real one: <see cref="LocalNodeControl"/> at this process's user endpoint.</summary>
public sealed class LocalLeafNode(LocalNodeEndpoint? endpoint = null) : ILocalLeafNode
{
    private readonly LocalNodeEndpoint _endpoint = endpoint ?? LocalNodeControl.ForThisUser();

    public Task<JsonObject?> SendAsync(JsonObject request, TimeSpan timeout, CancellationToken ct)
        => LocalNodeControl.SendAsync(_endpoint, request, timeout, ct);
}

/// <summary>
/// Transfer ownership, slice 1b: the kernel's handle on the leaf-node of the machine it runs on (contract in
/// <c>docs/leaf-transfer-node-link.md</c>, section 7). That machine is node zero, not a remote node, so this is not the node
/// link: RedCompute asks its own OS user's leaf-node agent over the local control channel, the way the owner's
/// <c>leaf-node</c> CLI does, so no person has to type the source PC's adoption commands.
/// <list type="bullet">
/// <item><c>GET /nodes/internal/local-node/adoption</c>: whether this PC can keep its files for the new server.</item>
/// <item><c>POST …/adoption-key</c>: <c>leaf-node storage adoption-key</c>.</item>
/// <item><c>POST|GET …/prepare-adoption</c>: <c>leaf-node storage prepare-adoption</c>, started then followed (it hashes the
/// whole original folder); its result is the custody document.</item>
/// <item><c>POST …/discard-adoption</c>: forgets a pending adoption (a transfer aborted before its grant).</item>
/// <item><c>POST …/retire</c>: on the target once promoted, ends the leaf-node pairing this machine had as a node.</item>
/// </list>
/// Same caller rule as <see cref="NodeTransferRoutes"/>: the kernel's <c>service:redleaf</c> identity from a direct
/// loopback peer with no forwarding header. Hidden from <c>/discover</c>; the kernel's <c>/compute</c> proxy blocks
/// <c>/compute/nodes/internal</c>. Nothing here is logged but the operation and its outcome.
/// </summary>
public sealed class LocalNodeRoutes(ILocalLeafNode node, Action<string> log, Func<JsonArray>? carriedRuntimes = null,
    Func<JsonObject?>? carriedSessions = null)
{
    public const string Prefix = "/nodes/internal/local-node";

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetireTimeout = TimeSpan.FromSeconds(90);
    private static readonly JsonDocumentOptions Strict = new() { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 4 };

    public static void Map(IEndpointRouteBuilder app, LocalNodeRoutes routes)
    {
        app.MapGet(Prefix + "/adoption", routes.HandleDescribeAsync).ExcludeFromDescription();
        app.MapPost(Prefix + "/adoption-key", routes.HandleKeyAsync).ExcludeFromDescription();
        app.MapPost(Prefix + "/prepare-adoption", routes.HandleCustodyStartAsync).ExcludeFromDescription();
        app.MapGet(Prefix + "/prepare-adoption", routes.HandleCustodyStatusAsync).ExcludeFromDescription();
        app.MapPost(Prefix + "/discard-adoption", routes.HandleDiscardAsync).ExcludeFromDescription();
        app.MapPost(Prefix + "/retire", routes.HandleRetireAsync).ExcludeFromDescription();
    }

    public Task HandleDescribeAsync(HttpContext context)
        => RunAsync(context, null, _ => new JsonObject { ["verb"] = "local-adoption-describe" }, answer => new JsonObject
        {
            ["supported"] = answer["supported"]?.DeepClone(),
            ["code"] = answer["code"]?.DeepClone(),
            ["message"] = answer["message"]?.DeepClone(),
            ["keyStore"] = answer["keyStore"]?.DeepClone(),
            ["fileKeyOnly"] = answer["fileKeyOnly"]?.DeepClone(),
            ["paired"] = answer["paired"]?.DeepClone(),
            ["pending"] = answer["pending"]?.DeepClone(),
            ["agentVersion"] = answer["agentVersion"]?.DeepClone(),
            ["os"] = answer["os"]?.DeepClone(),
        });

    /// <summary>
    /// <c>{receiverOrigin, allowFileKey?}</c> → <c>{publicKey, fingerprint, keyStore, receiverOrigin, created, carried}</c>.
    /// Once the key exists, what this machine runs as node zero goes to its leaf-node (section 10.1): this call comes before
    /// the fence, while <c>prepare-adoption</c> runs inside the offline window, where the kernel may talk to the agent itself.
    /// </summary>
    public Task HandleKeyAsync(HttpContext context)
        => RunAsync(context, ["receiverOrigin", "allowFileKey?"], body => new JsonObject
        {
            ["verb"] = "local-adoption-key",
            ["server"] = body["receiverOrigin"]!.DeepClone(),
            ["allowFileKey"] = body["allowFileKey"]?.DeepClone() ?? false,
        }, answer => Pick(answer, "publicKey", "fingerprint", "keyStore", "receiverOrigin", "created"));

    /// <summary><c>{challengePath, receiverFingerprint, folder, inventoryPath, quotaBytes?}</c> → 202 <c>{operation}</c>.</summary>
    public Task HandleCustodyStartAsync(HttpContext context)
        => RunAsync(context, ["challengePath", "receiverFingerprint", "folder", "inventoryPath", "quotaBytes?"], body => new JsonObject
        {
            ["verb"] = "local-adoption-custody-start",
            ["challenge"] = body["challengePath"]!.DeepClone(),
            ["receiverFingerprint"] = body["receiverFingerprint"]!.DeepClone(),
            ["folder"] = body["folder"]!.DeepClone(),
            ["inventory"] = body["inventoryPath"]!.DeepClone(),
            ["quotaBytes"] = body["quotaBytes"]?.DeepClone(),
        }, Operation, StatusCodes.Status202Accepted);

    public Task HandleCustodyStatusAsync(HttpContext context)
        => RunAsync(context, null, _ => new JsonObject { ["verb"] = "local-adoption-custody-status" }, Operation);

    /// <summary><c>{receiverOrigin}</c> → <c>{discarded}</c>.</summary>
    public Task HandleDiscardAsync(HttpContext context)
        => RunAsync(context, ["receiverOrigin"], body => new JsonObject
        {
            ["verb"] = "local-adoption-discard",
            ["server"] = body["receiverOrigin"]!.DeepClone(),
        }, answer => Pick(answer, "discarded"));

    /// <summary><c>{nodeId, leafInstallId}</c> → <c>{nodeId, retired, already}</c>.</summary>
    public Task HandleRetireAsync(HttpContext context)
        => RunAsync(context, ["nodeId", "leafInstallId"], body => new JsonObject
        {
            ["verb"] = "local-retire",
            ["nodeId"] = body["nodeId"]!.DeepClone(),
            ["leafInstallId"] = body["leafInstallId"]!.DeepClone(),
        }, answer => Pick(answer, "nodeId", "retired", "already"), timeout: RetireTimeout);

    // ================================================================= shared

    /// <summary>
    /// Checks the caller, reads the body (exactly <paramref name="members"/>, a trailing <c>?</c> marking an optional one,
    /// each a string except <c>allowFileKey</c> (boolean) and <c>quotaBytes</c> (positive integer)), asks the agent and
    /// answers what <paramref name="shape"/> keeps of its answer.
    /// </summary>
    private async Task RunAsync(HttpContext context, string[]? members, Func<JsonObject, JsonObject> request,
        Func<JsonObject, JsonObject> shape, int status = StatusCodes.Status200OK, TimeSpan? timeout = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        var body = new JsonObject();
        if (members is not null)
        {
            var parsed = await ReadBodyAsync(context, members);
            if (parsed.Problem is { } problem)
            {
                await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_request", problem));
                return;
            }
            body = parsed.Body!;
        }
        var ask = request(body);
        var verb = ask["verb"]!.GetValue<string>();
        // Again before the custody when it does come through here: the latest plan wins, and it costs one local call.
        if (verb == "local-adoption-custody-start" && carriedRuntimes is not null)
            await CarryRuntimesAsync(context.RequestAborted);
        JsonObject? answer;
        try
        {
            answer = await node.SendAsync(ask, timeout ?? CallTimeout, context.RequestAborted);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException
                                          || error is OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            log($"[LocalNode] {verb}: no answer ({error.GetType().Name})");
            await RefuseAsync(context, new(StatusCodes.Status504GatewayTimeout, "local_node_timeout",
                "This computer's Leaf Node did not answer in time.", TimeSpan.FromSeconds(5)));
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (answer is null)
        {
            await RefuseAsync(context, new(StatusCodes.Status503ServiceUnavailable, "local_node_unavailable",
                "Leaf Node is not running on this computer for this user.", TimeSpan.FromSeconds(5)));
            return;
        }
        if (answer["ok"]?.GetValueKind() != JsonValueKind.True)
        {
            var code = answer["error"]?.GetValueKind() == JsonValueKind.String ? answer["error"]!.GetValue<string>() : "local_node_failed";
            var message = answer["message"]?.GetValueKind() == JsonValueKind.String ? answer["message"]!.GetValue<string>() : "Leaf Node refused.";
            log($"[LocalNode] {verb}: {code}");
            await RefuseAsync(context, Map(code, message));
            return;
        }
        log($"[LocalNode] {verb}: done");
        var shaped = shape(answer);
        if (verb == "local-adoption-key")
            shaped["carried"] = carriedRuntimes is null ? null : await CarryRuntimesAsync(context.RequestAborted);
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(shaped);
    }

    /// <summary>
    /// What this machine serves as node zero goes to its leaf-node, which registers it when it is adopted (section 10.1):
    /// once the adoption key exists (before the fence) and again before a custody started here. Best effort: an older
    /// agent, or one that refuses, leaves the adoption as it was, and the owner registers the runtimes by hand (the
    /// node-runtimes report lists the commands). Returns <c>{runtimes, sessions}</c> (the runtime ids the agent will
    /// register and the session providers its worker takes over, or null), or null when nothing was carried.
    /// </summary>
    private async Task<JsonObject?> CarryRuntimesAsync(CancellationToken ct)
    {
        try
        {
            var runtimes = carriedRuntimes!();
            var request = new JsonObject { ["verb"] = "local-adoption-runtimes", ["runtimes"] = runtimes };
            if (carriedSessions?.Invoke() is { } sessions) request["sessions"] = sessions;
            var answer = await node.SendAsync(request, CallTimeout, ct);
            if (answer is null) return null;
            if (answer["ok"]?.GetValueKind() != JsonValueKind.True)
            {
                log($"[LocalNode] local-adoption-runtimes: {(answer["error"]?.GetValueKind() == JsonValueKind.String ? answer["error"]!.GetValue<string>() : "refused")}");
                return null;
            }
            log($"[LocalNode] local-adoption-runtimes: {runtimes.Count} carried");
            return new JsonObject
            {
                ["runtimes"] = answer["runtimes"] is JsonArray carried
                    ? new JsonArray(carried.Select(r => (JsonNode?)(r?["id"]?.DeepClone())).ToArray())
                    : new JsonArray(),
                ["sessions"] = answer["sessions"]?["providers"]?.DeepClone(),
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            log($"[LocalNode] local-adoption-runtimes: no answer ({error.GetType().Name})");
            return null;
        }
    }

    /// <summary>The agent's refusal as an HTTP one: its own code, with the status its kind deserves.</summary>
    internal static Refusal Map(string code, string message) => code switch
    {
        "invalid_request" or "usage" or "bad_server" => new(StatusCodes.Status400BadRequest, code, message),
        "unknown_verb" => new(StatusCodes.Status501NotImplemented, "local_node_outdated",
            "This computer's Leaf Node is too old for this; update it."),
        "already_paired" or "adoption_already_prepared" or "adoption_requires_https" or "no_secret_service" or "adoption_key_missing"
            or "key_missing" or "asset_adoption_refused" or "adoption_busy" or "adoption_discard_refused" or "not_paired"
            or "node_mismatch" or "install_id_mismatch" or "receiver_not_prepared" => new(StatusCodes.Status409Conflict, code, message),
        _ => new(StatusCodes.Status502BadGateway, code, message),
    };

    private static JsonObject Operation(JsonObject answer)
    {
        if (answer["operation"] is not JsonObject operation) return new JsonObject { ["operation"] = null };
        var shaped = Pick(operation, "operationId", "receiverOrigin", "state", "error", "message");
        // The custody document is JSON the agent printed: handed over as the object it is.
        if (operation["document"]?.GetValueKind() == JsonValueKind.String)
        {
            try { shaped["document"] = JsonNode.Parse(operation["document"]!.GetValue<string>()); }
            catch (JsonException) { shaped["document"] = null; }
        }
        return new JsonObject { ["operation"] = shaped };
    }

    private static JsonObject Pick(JsonObject answer, params string[] names)
    {
        var picked = new JsonObject();
        foreach (var name in names) picked[name] = answer[name]?.DeepClone();
        return picked;
    }

    private static async Task<(JsonObject? Body, string? Problem)> ReadBodyAsync(HttpContext context, string[] members)
    {
        const int max = 16 * 1024;
        if (context.Request.ContentLength is > max) return (null, "The body must be one JSON object of at most 16 KiB.");
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        try
        {
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
            {
                if (buffer.Length + read > max) return (null, "The body must be one JSON object of at most 16 KiB.");
                buffer.Write(chunk, 0, read);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or BadHttpRequestException)
        {
            return (null, "The body could not be read.");
        }
        var allowed = members.ToDictionary(m => m.TrimEnd('?'), m => m.EndsWith('?'), StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(buffer.ToArray(), Strict);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return (null, "The body must be a JSON object.");
            var body = new JsonObject();
            foreach (var member in document.RootElement.EnumerateObject())
            {
                if (!allowed.ContainsKey(member.Name) || body.ContainsKey(member.Name))
                    return (null, $"Unexpected or repeated member '{NodeAssetDescriptor.Printable(member.Name)}': the body is {{{string.Join(", ", members)}}}.");
                var value = member.Value;
                var ok = member.Name switch
                {
                    "allowFileKey" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "quotaBytes" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var bytes) && bytes > 0,
                    "nodeId" => value.ValueKind == JsonValueKind.String && KernelNode.IsNodeId(value.GetString()),
                    "leafInstallId" => value.ValueKind == JsonValueKind.String && NodeAssetStorage.IsInstallId(value.GetString()),
                    _ => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 4096 },
                };
                if (!ok) return (null, $"'{member.Name}' has the wrong type or form.");
                body[member.Name] = JsonNode.Parse(value.GetRawText());
            }
            foreach (var (name, optional) in allowed)
                if (!optional && !body.ContainsKey(name)) return (null, $"'{name}' is required.");
            return (body, null);
        }
        catch (JsonException)
        {
            return (null, "The body must be one JSON object.");
        }
    }

    private static Refusal? RefuseCaller(HttpContext context)
    {
        if (!SettingsEndpoints.IsRedLeafService(context.User))
            return new(StatusCodes.Status403Forbidden, "service_only", "Only the kernel asks this computer's Leaf Node.");
        if (NodeHub.RefusePeer(context) is { } peer)
            return new(peer.Status, peer.Code, "Only the kernel's direct loopback call asks this computer's Leaf Node.");
        return null;
    }

    private static Task RefuseAsync(HttpContext context, Refusal refusal)
    {
        if (context.RequestAborted.IsCancellationRequested || context.Response.HasStarted) return Task.CompletedTask;
        context.Response.StatusCode = refusal.Status;
        if (refusal.RetryAfter is { } retryAfter)
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return context.Response.WriteAsJsonAsync(new { error = refusal.Code, message = refusal.Message });
    }

    internal sealed record Refusal(int Status, string Code, string Message, TimeSpan? RetryAfter = null);
}
