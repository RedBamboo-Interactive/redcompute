using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IEndpointRouteBuilder = Microsoft.AspNetCore.Routing.IEndpointRouteBuilder;
using RedCompute.App.Api.Endpoints;
using RedCompute.Core.Nodes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Transfer;

namespace RedCompute.App.Services.Nodes;

/// <summary>
/// The kernel's handle on a node's TransferHost (transfer ownership, slice 1a; contract in
/// <c>docs/leaf-transfer-node-link.md</c>):
/// <list type="bullet">
/// <item><c>GET|PUT /nodes/internal/transfer/arm</c>: the armed leases; arm, renew or disarm one node for one transfer.</item>
/// <item><c>POST /nodes/internal/transfer/{nodeId}/describe</c>, <c>/prepare-receiver</c>, <c>/receiver/setup-code</c>;
/// <c>GET /nodes/internal/transfer/{nodeId}/status</c> (long poll).</item>
/// <item><c>POST /nodes/internal/transfer/{nodeId}/receiver/restore</c> and <c>/receiver/warm-assets-catalogue</c>: the
/// receiver's Leaf Move setup routes, bodies byte for byte over a <c>transfer.http</c> forward, its answer back as it
/// came (status, body, content type).</item>
/// </list>
/// Every route: the kernel's service identity from a direct loopback peer with no forwarding header, as the asset routes
/// (<see cref="NodeAssetStoreRoutes"/>); <see cref="NodeUse.LeafTransfer"/> decided before NodeAccess's defaults; then for
/// a node route the node known, remote, not revoked, confirmed, armed (<c>transfer_not_armed</c>), attached, its link
/// end-to-end encrypted and <c>leaf.transfer.v1</c> negotiated. Never logs a body, a setup code or a credential. Mapped on
/// the app, hidden from <c>/discover</c> and OpenAPI; the kernel's <c>/compute</c> proxy blocks <c>/compute/nodes/internal</c>.
/// </summary>
public sealed class NodeTransferRoutes
{
    public const string ArmRoute = "/nodes/internal/transfer/arm";
    public const string NodePrefix = "/nodes/internal/transfer/{nodeId}";

    /// <summary>The longest a node call waits for its answer.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The receiver's setup-code helper may first bootstrap its managed database.</summary>
    public static readonly TimeSpan SetupCodeTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How long an arm waits for the node's link to come back with the feature.</summary>
    public static readonly TimeSpan RelinkWait = TimeSpan.FromSeconds(10);

    /// <summary>The longest <c>waitSeconds</c> of a status long poll.</summary>
    public const int MaxWaitSeconds = 60;

    private static readonly TimeSpan OfflineRetryAfter = TimeSpan.FromSeconds(5);
    private static readonly JsonDocumentOptions Strict = new() { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 8 };

    private readonly NodeRegistry _registry;
    private readonly NodeHub _hub;
    private readonly NodeTransferArming _arming;
    private readonly NodeTransferProgressBoard _progress;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, ForwardClient> _forwards = new(StringComparer.Ordinal);

    public NodeTransferRoutes(NodeRegistry registry, NodeHub hub, NodeTransferArming arming, NodeTransferProgressBoard progress, Action<string> log)
    {
        _registry = registry;
        _hub = hub;
        _arming = arming;
        _progress = progress;
        _log = log;
    }

    internal TimeSpan Relink { get; init; } = RelinkWait;

    public static void Map(IEndpointRouteBuilder app, NodeTransferRoutes routes)
    {
        app.MapGet(ArmRoute, routes.HandleArmGetAsync).ExcludeFromDescription();
        app.MapPut(ArmRoute, routes.HandleArmPutAsync).ExcludeFromDescription();
        app.MapPost(NodePrefix + "/describe", routes.HandleDescribeAsync).ExcludeFromDescription();
        app.MapPost(NodePrefix + "/prepare-receiver", routes.HandlePrepareAsync).ExcludeFromDescription();
        app.MapGet(NodePrefix + "/status", routes.HandleStatusAsync).ExcludeFromDescription();
        app.MapPost(NodePrefix + "/receiver/setup-code", routes.HandleSetupCodeAsync).ExcludeFromDescription();
        app.MapPost(NodePrefix + "/receiver/restore", routes.HandleRestoreAsync).ExcludeFromDescription();
        app.MapPost(NodePrefix + "/receiver/warm-assets-catalogue", routes.HandleWarmCatalogueAsync).ExcludeFromDescription();
    }

    // ================================================================= arming

    public async Task HandleArmGetAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        await context.Response.WriteAsJsonAsync(new { leases = _arming.List().Select(LeaseJson).ToArray() });
    }

    /// <summary><c>{nodeId, transferId, armed, leaseSeconds?}</c>: arms or renews (armed true) or disarms (armed false).</summary>
    public async Task HandleArmPutAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        var body = await ReadSmallBodyAsync(context.Request, 4096, context.RequestAborted);
        string? problem = "The body must be one JSON object of at most 4096 bytes.";
        if (body is null || ParseArm(body.Value, out problem) is not { } request)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_request", problem!));
            return;
        }
        if (_registry.Find(request.NodeId) is not { } node || !NodeAccess.Allows(context.User, node, NodeUse.LeafTransfer))
        {
            await RefuseAsync(context, new(StatusCodes.Status404NotFound, "node_not_found", "No remote node has that id."));
            return;
        }
        if (request.Armed && (node.Status == NodeStatus.Revoked || _hub.Server.IsRevoked(node.Id)))
        {
            await RefuseAsync(context, new(StatusCodes.Status409Conflict, "node_revoked", "This node was revoked."));
            return;
        }
        var before = _hub.Server.FindSession(request.NodeId);
        NodeTransferLease? lease = null;
        try
        {
            if (request.Armed) lease = _arming.Arm(request.NodeId, request.TransferId, request.Lease).Lease;
            else _arming.Disarm(request.NodeId, request.TransferId);
        }
        catch (InvalidOperationException)
        {
            await RefuseAsync(context, new(StatusCodes.Status409Conflict, "transfer_already_armed", "This node is armed for another transfer."));
            return;
        }
        _log($"[NodeTransfer] {request.NodeId} {(request.Armed ? "armed" : "disarmed")} for transfer {request.TransferId}");

        // The link renegotiates on the change; wait (bounded) for the node to come back with what is offered now.
        var deadline = DateTimeOffset.UtcNow + Relink;
        LinkSession? session;
        while (true)
        {
            session = _hub.Server.FindSession(request.NodeId) is { IsAttached: true } live ? live : null;
            // Done when the node came back with what is offered now, or (a node whose owner never lists the feature cannot
            // match) with a session other than the one the change ended: its hello already carries the current offer.
            if (session is not null && (session.HasFeature(LinkFeatures.LeafTransferV1) == request.Armed || !ReferenceEquals(session, before))
                || DateTimeOffset.UtcNow >= deadline) break;
            try { await Task.Delay(100, context.RequestAborted); }
            catch (OperationCanceledException) { return; }
        }
        await context.Response.WriteAsJsonAsync(new
        {
            nodeId = request.NodeId,
            transferId = request.TransferId,
            armed = request.Armed,
            expiresAt = lease?.ExpiresAt,
            link = new
            {
                attached = session is not null,
                encrypted = session?.PeerStaticKey is not null,
                negotiated = session?.HasFeature(LinkFeatures.LeafTransferV1) == true,
            },
        });
    }

    internal sealed record ArmRequest(string NodeId, string TransferId, bool Armed, TimeSpan Lease);

    internal static ArmRequest? ParseArm(ReadOnlyMemory<byte> json, out string? problem)
    {
        problem = null;
        try
        {
            using var document = JsonDocument.Parse(json, Strict);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Fail("The body must be a JSON object.", out problem);
            string? nodeId = null, transferId = null;
            bool? armed = null;
            int? seconds = null;
            foreach (var member in document.RootElement.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "nodeId" when member.Value.ValueKind == JsonValueKind.String && nodeId is null:
                        nodeId = member.Value.GetString();
                        break;
                    case "transferId" when member.Value.ValueKind == JsonValueKind.String && transferId is null:
                        transferId = member.Value.GetString();
                        break;
                    case "armed" when member.Value.ValueKind is JsonValueKind.True or JsonValueKind.False && armed is null:
                        armed = member.Value.GetBoolean();
                        break;
                    case "leaseSeconds" when member.Value.ValueKind == JsonValueKind.Number && seconds is null && member.Value.TryGetInt32(out var value):
                        seconds = value;
                        break;
                    default:
                        return Fail($"Unexpected or repeated member '{NodeAssetDescriptor.Printable(member.Name)}': the body is {{nodeId, transferId, armed, leaseSeconds?}}.", out problem);
                }
            }
            if (!KernelNode.IsNodeId(nodeId)) return Fail("'nodeId' must be node_ followed by a 26-character ULID.", out problem);
            if (!NodeTransferArming.IsTransferId(transferId)) return Fail("'transferId' must be 1 to 64 of A-Z a-z 0-9 _ -.", out problem);
            if (armed is null) return Fail("'armed' must be true or false.", out problem);
            var lease = seconds is { } s ? TimeSpan.FromSeconds(s) : NodeTransferArming.DefaultLease;
            if (seconds is { } given && (given < NodeTransferArming.MinLease.TotalSeconds || given > NodeTransferArming.MaxLease.TotalSeconds))
                return Fail($"'leaseSeconds' must be {NodeTransferArming.MinLease.TotalSeconds:0} to {NodeTransferArming.MaxLease.TotalSeconds:0}.", out problem);
            return new ArmRequest(nodeId!, transferId!, armed.Value, lease);
        }
        catch (JsonException)
        {
            return Fail("The body is not one JSON object.", out problem);
        }

        static ArmRequest? Fail(string message, out string? problem)
        {
            problem = message;
            return null;
        }
    }

    private static object LeaseJson(NodeTransferLease lease)
        => new { nodeId = lease.NodeId, transferId = lease.TransferId, armedAt = lease.ArmedAt, expiresAt = lease.ExpiresAt };

    // ================================================================= node methods

    public Task HandleDescribeAsync(HttpContext context, string nodeId)
        => CallAsync(context, nodeId, LeafTransferProtocol.DescribeMethod, null, CallTimeout);

    public async Task HandlePrepareAsync(HttpContext context, string nodeId)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        var body = await ReadSmallBodyAsync(context.Request, 4096, context.RequestAborted);
        PrepareReceiverRequest? request = null;
        string? problem = "The body must be one JSON object of at most 4096 bytes.";
        var code = "invalid_request";
        if (body is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(body.Value, Strict);
                request = PrepareReceiverRequest.Parse(document.RootElement, out problem, out var parseCode);
                if (parseCode == LeafTransferErrors.InstallerNotOfficial) code = parseCode;
            }
            catch (JsonException)
            {
                problem = "The body is not one JSON object.";
            }
        }
        if (request is null)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, code, problem!));
            return;
        }
        await CallAsync(context, nodeId, LeafTransferProtocol.PrepareReceiverMethod, request.ToJson(), CallTimeout, callerChecked: true);
    }

    public Task HandleSetupCodeAsync(HttpContext context, string nodeId)
        => CallAsync(context, nodeId, LeafTransferProtocol.SetupCodeMethod, null, SetupCodeTimeout);

    /// <summary>
    /// <c>?after=&lt;sequence&gt;&amp;waitSeconds=&lt;0..60&gt;</c>: once a progress newer than <c>after</c> arrived (or the
    /// wait ended), the node's own <c>transfer.status</c>; the last pushed progress when the node cannot answer.
    /// </summary>
    public async Task HandleStatusAsync(HttpContext context, string nodeId)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        long after = -1;
        var wait = 0;
        var query = context.Request.Query;
        if (query.Keys.Any(key => key is not ("after" or "waitSeconds"))
            || query.TryGetValue("after", out var afterText) && !long.TryParse(afterText, NumberStyles.None, CultureInfo.InvariantCulture, out after)
            || query.TryGetValue("waitSeconds", out var waitText) && (!int.TryParse(waitText, NumberStyles.None, CultureInfo.InvariantCulture, out wait) || wait > MaxWaitSeconds))
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_request", $"The query is after (a sequence) and waitSeconds (0 to {MaxWaitSeconds})."));
            return;
        }
        if (Eligible(context, nodeId) is { Refusal: { } notEligible })
        {
            await RefuseAsync(context, notEligible);
            return;
        }
        try
        {
            await _progress.WaitAsync(nodeId, after, TimeSpan.FromSeconds(wait), context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        var (refusal, session) = Eligible(context, nodeId);
        JsonNode? operation = _progress.Latest(nodeId)?.ToJson();
        var source = "pushed";
        if (refusal is null)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                timeout.CancelAfter(CallTimeout);
                var answer = await session!.CallAsync(LeafTransferProtocol.StatusMethod, new JsonObject(), timeout.Token);
                if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("operation", out var current))
                {
                    operation = current.ValueKind == JsonValueKind.Object && TransferProgress.Parse(current) is { } parsed ? parsed.ToJson() : null;
                    source = "node";
                }
            }
            catch (Exception error) when (error is LinkRpcException or LinkClosedException or OperationCanceledException or ObjectDisposedException)
            {
                if (context.RequestAborted.IsCancellationRequested) return;
            }
        }
        await context.Response.WriteAsJsonAsync(new JsonObject { ["nodeId"] = nodeId, ["source"] = source, ["operation"] = operation });
    }

    private async Task CallAsync(HttpContext context, string nodeId, string method, JsonObject? parameters, TimeSpan timeout, bool callerChecked = false)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!callerChecked && RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        var (refusal, session) = Eligible(context, nodeId);
        if (refusal is not null)
        {
            await RefuseAsync(context, refusal);
            return;
        }
        JsonElement answer;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            limit.CancelAfter(timeout);
            answer = await session!.CallAsync(method, parameters ?? new JsonObject(), limit.Token);
        }
        catch (LinkRpcException error)
        {
            _log($"[NodeTransfer] {nodeId} {method} refused: {error.Code}");
            await RefuseAsync(context, MapRpc(error));
            return;
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await RefuseAsync(context, new(StatusCodes.Status504GatewayTimeout, "node_timeout", $"The node did not answer {method} in time."));
            return;
        }
        catch (Exception error) when (error is LinkClosedException or ObjectDisposedException or InvalidOperationException)
        {
            await RefuseAsync(context, new(StatusCodes.Status503ServiceUnavailable, "node_offline", "The node's link went down.", OfflineRetryAfter));
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (method == LeafTransferProtocol.PrepareReceiverMethod && TransferProgress.Parse(answer) is { } progress)
            _progress.Record(nodeId, progress);
        _log($"[NodeTransfer] {nodeId} {method} answered");
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(answer.GetRawText(), context.RequestAborted);
    }

    // ================================================================= receiver proxy

    public async Task HandleRestoreAsync(HttpContext context, string nodeId)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        var (refusal, _) = Eligible(context, nodeId);
        if (refusal is not null)
        {
            await RefuseAsync(context, refusal);
            return;
        }
        var body = await ReadSmallBodyAsync(context.Request, (int)LeafTransferProtocol.MaxRestoreBodyBytes, context.RequestAborted);
        if (body is null)
        {
            await RefuseAsync(context, new(StatusCodes.Status413PayloadTooLarge, "body_too_large", "A restore request is one JSON body of at most 1 MiB."));
            return;
        }
        var operation = LeafTransferProtocol.RestoreOperation(body.Value.Span);
        if (!LeafTransferProtocol.IsForwardedRestoreOperation(operation))
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, LeafTransferErrors.OperationNotAllowed,
                $"A transfer forwards only the restore operations {string.Join(", ", LeafTransferProtocol.RestoreOperations)}."));
            return;
        }
        var content = new ReadOnlyMemoryContent(body.Value);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) ? type : new MediaTypeHeaderValue("application/json");
        await ForwardAsync(context, nodeId, LeafTransferProtocol.RestorePath, content, null, operation, CallTimeout + TimeSpan.FromMinutes(10));
    }

    public async Task HandleWarmCatalogueAsync(HttpContext context, string nodeId)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        var (refusal, _) = Eligible(context, nodeId);
        if (refusal is not null)
        {
            await RefuseAsync(context, refusal);
            return;
        }
        if (context.Request.ContentLength is not { } length || length <= 0)
        {
            await RefuseAsync(context, new(StatusCodes.Status411LengthRequired, "length_required", "Send the catalogue with its Content-Length."));
            return;
        }
        if (length > LeafTransferProtocol.MaxWarmCatalogueBytes)
        {
            await RefuseAsync(context, new(StatusCodes.Status413PayloadTooLarge, "body_too_large", "The warm asset catalogue is at most 512 MiB."));
            return;
        }
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = length;
        var content = new StreamContent(context.Request.Body);
        content.Headers.ContentLength = length;
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
        var setupCode = context.Request.Headers[LeafTransferProtocol.SetupCodeHeader];
        var mib = (length + (1 << 20) - 1) >> 20;
        await ForwardAsync(context, nodeId, LeafTransferProtocol.WarmCataloguePath, content, setupCode.Count == 1 ? setupCode[0] : null, null,
            TimeSpan.FromSeconds(60 + 2 * mib));
    }

    private async Task ForwardAsync(HttpContext context, string nodeId, string path, HttpContent content, string? setupCode, string? operation,
        TimeSpan budget)
    {
        var client = _forwards.GetOrAdd(nodeId, id => new ForwardClient(
            () => _hub.Server.FindSession(id) is { IsAttached: true } session ? session : null,
            new ForwardLimits { ExchangesPerRuntime = 4, ChannelsPerLink = 8 }, ForwardChannel.LeafTransfer));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("http://leaf-receiver.invalid" + path)) { Content = content };
        request.Headers.Accept.ParseAdd("application/json");
        if (setupCode is not null) request.Headers.TryAddWithoutValidation(LeafTransferProtocol.SetupCodeHeader, setupCode);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        limit.CancelAfter(budget);
        var what = path == LeafTransferProtocol.RestorePath ? $"restore operation={operation}" : "warm-assets-catalogue";
        try
        {
            using var response = await client.SendAsync(LeafTransferProtocol.ReceiverRuntime, request, limit.Token);
            context.Response.StatusCode = (int)response.StatusCode;
            if (response.Content.Headers.ContentType is { } contentType) context.Response.ContentType = contentType.ToString();
            if (response.Headers.RetryAfter is { } retryAfter) context.Response.Headers.RetryAfter = retryAfter.ToString();
            await response.Content.CopyToAsync(context.Response.Body, limit.Token);
            _log($"[NodeTransfer] {nodeId} receiver {what} answered {(int)response.StatusCode}");
        }
        catch (ForwardException error)
        {
            _log($"[NodeTransfer] {nodeId} receiver {what} refused: {error.Code}");
            await RefuseAsync(context, MapForward(error.Code, error.Message));
        }
        catch (ForwardStreamException error)
        {
            _log($"[NodeTransfer] {nodeId} receiver {what} cut short: {error.Code}");
            if (!context.Response.HasStarted) await RefuseAsync(context, MapForward(error.Code, error.Message));
            else context.Abort();
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted)
                await RefuseAsync(context, new(StatusCodes.Status504GatewayTimeout, "receiver_timeout", "The receiver did not answer in time."));
            else context.Abort();
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ================================================================= checks and answers

    private (Refusal? Refusal, LinkSession? Session) Eligible(HttpContext context, string nodeId)
    {
        if (!KernelNode.IsNodeId(nodeId) || _registry.Find(nodeId) is not { } node || !NodeAccess.Allows(context.User, node, NodeUse.LeafTransfer))
            return (new(StatusCodes.Status404NotFound, "node_not_found", "No remote node has that id."), null);
        if (node.Status == NodeStatus.Revoked || _hub.Server.IsRevoked(node.Id))
            return (new(StatusCodes.Status409Conflict, "node_revoked", "This node was revoked."), null);
        if (!node.Confirmed)
            return (new(StatusCodes.Status409Conflict, "node_not_confirmed", "This node's owner has not confirmed it."), null);
        if (!_arming.IsArmed(node.Id))
            return (new(StatusCodes.Status409Conflict, "transfer_not_armed", "No transfer is armed for this node."), null);
        if (_hub.Server.FindSession(node.Id) is not { IsAttached: true } session)
            return (new(StatusCodes.Status503ServiceUnavailable, "node_offline", "The node has no live link.", OfflineRetryAfter), null);
        if (session.PeerStaticKey is null || !_registry.LinkSecurity(node.Id).E2eRequired)
            return (new(StatusCodes.Status409Conflict, LeafTransferErrors.LinkNotEncrypted, "The node's link is not end-to-end encrypted; a transfer needs it."), null);
        if (!session.HasFeature(LinkFeatures.LeafTransferV1))
            return (new(StatusCodes.Status409Conflict, "feature_not_negotiated",
                $"The node's link did not negotiate {LinkFeatures.LeafTransferV1}: its owner has not allowed transfers (leaf-node install --allow-leaf-transfer), or its leaf-node is older."), null);
        return (null, session);
    }

    private static Refusal MapRpc(LinkRpcException error) => error.Code switch
    {
        LinkErrorCodes.InvalidParams or LeafTransferErrors.InstallerNotOfficial => new(StatusCodes.Status400BadRequest, error.Code, error.Message),
        LeafTransferErrors.UnsupportedOs => new(StatusCodes.Status422UnprocessableEntity, error.Code, error.Message),
        LeafTransferErrors.NotAllowed or LeafTransferErrors.LinkNotEncrypted or LeafTransferErrors.Busy or LeafTransferErrors.ReceiverNewer
            or LeafTransferErrors.ReceiverConflict or LeafTransferErrors.ReceiverNotPrepared or LeafTransferErrors.SetupCodeUnavailable
            or LinkErrorCodes.MethodNotAllowed => new(StatusCodes.Status409Conflict, error.Code, error.Message),
        LinkErrorCodes.LinkReset or LinkErrorCodes.Closed => new(StatusCodes.Status503ServiceUnavailable, "node_offline", "The node's link went down.", OfflineRetryAfter),
        _ => new(StatusCodes.Status502BadGateway, error.Code, error.Message),
    };

    private static Refusal MapForward(string code, string message) => code switch
    {
        LeafTransferErrors.OperationNotAllowed or ForwardErrorCodes.RouteNotAllowed => new(StatusCodes.Status400BadRequest, code, message),
        ForwardErrorCodes.BodyTooLarge => new(StatusCodes.Status413PayloadTooLarge, code, message),
        LeafTransferErrors.NotAllowed or LeafTransferErrors.ReceiverNotPrepared or LeafTransferErrors.LinkNotEncrypted
            or ForwardErrorCodes.Unsupported => new(StatusCodes.Status409Conflict, code, message),
        ForwardErrorCodes.Busy => new(StatusCodes.Status429TooManyRequests, "transfer_forward_busy", message, TimeSpan.FromSeconds(1)),
        ForwardErrorCodes.NodeOffline or LinkErrorCodes.LinkReset => new(StatusCodes.Status503ServiceUnavailable, "node_offline", message, OfflineRetryAfter),
        _ => new(StatusCodes.Status502BadGateway, code, message),
    };

    private static Refusal? RefuseCaller(HttpContext context)
    {
        if (!SettingsEndpoints.IsRedLeafService(context.User))
            return new(StatusCodes.Status403Forbidden, "service_only", "Only the kernel drives a transfer.");
        if (NodeHub.RefusePeer(context) is { } peer)
            return new(peer.Status, peer.Code, "Only the kernel's direct loopback call drives a transfer.");
        return null;
    }

    /// <summary>The body, at most <paramref name="max"/> bytes; null when it is empty, larger or cut short.</summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadSmallBodyAsync(HttpRequest request, int max, CancellationToken ct)
    {
        if (request.ContentLength is { } declared && declared > max) return null;
        var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > max) return null;
                buffer.Write(chunk, 0, read);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or BadHttpRequestException)
        {
            return null;
        }
        return buffer.Length == 0 ? null : buffer.ToArray();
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
