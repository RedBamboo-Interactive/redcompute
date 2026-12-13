using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IEndpointRouteBuilder = Microsoft.AspNetCore.Routing.IEndpointRouteBuilder;
using RedCompute.App.Api.Endpoints;
using RedCompute.Core.Nodes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;

namespace RedCompute.App.Services.Nodes;

/// <summary>
/// The canonical descriptor the kernel loaded for one transfer (S8 audit 3, finding 3), and nothing else: the asset id,
/// the node its location row names, the row's generation, size and SHA-256, and the kernel's operation id. Never a path.
/// </summary>
public sealed record NodeAssetDescriptor(string AssetId, string NodeId, long Generation, long Size, string Sha256, string OperationId,
    long? BlockSize = null, string? BlockListRoot = null)
{
    /// <summary>A descriptor is a few hundred bytes; a larger body is refused unread.</summary>
    public const int MaxBodyBytes = 4096;

    internal static readonly string[] Members = ["assetId", "nodeId", "generation", "size", "sha256", "operationId"];

    /// <summary>A write's query: the descriptor and its block list's size and root (<see cref="AssetBlocks"/>).</summary>
    internal static readonly string[] WriteMembers = [.. Members, "blockSize", "blockListRoot"];

    internal static readonly JsonDocumentOptions Strict = new() { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 4 };

    /// <summary>
    /// A whole read's descriptor in <paramref name="json"/>, or null with the problem: exactly the six members, each once,
    /// with its type and grammar (the kernel's asset-id grammar, a node id, a SHA-256 in lower-case hex, a size of 0 bytes
    /// to <see cref="AssetGrant.MaxWholeReadBytes"/>: a larger file is read in ranges). An unknown member (a path, say) is
    /// refused, never ignored. The problem names the member, never its value.
    /// </summary>
    public static NodeAssetDescriptor? Parse(ReadOnlyMemory<byte> json, out string? problem)
    {
        problem = null;
        try
        {
            using var document = JsonDocument.Parse(json, Strict);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("The body must be a JSON object.", out problem);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var member in root.EnumerateObject())
            {
                if (!Members.Contains(member.Name, StringComparer.Ordinal))
                    return Fail($"Unknown member '{Printable(member.Name)}': the descriptor is exactly {string.Join(", ", Members)}.", out problem);
                if (!seen.Add(member.Name)) return Fail($"'{member.Name}' appears twice.", out problem);
                var number = member.Name is "generation" or "size";
                if (number ? member.Value.ValueKind != JsonValueKind.Number : member.Value.ValueKind != JsonValueKind.String)
                    return Fail($"'{member.Name}' must be {(number ? "an integer" : "a string")}.", out problem);
                values[member.Name] = number ? member.Value.GetRawText() : member.Value.GetString()!;
            }
            return From(values, Members, AssetGrant.MaxWholeReadBytes, out problem, minSize: 0);
        }
        catch (JsonException)
        {
            return Fail("The body is not one JSON object.", out problem);
        }
    }

    /// <summary>
    /// The descriptor in a write's query string: exactly the six members and <c>blockSize</c> (1048576, the only one
    /// accepted) and <c>blockListRoot</c> (64 lower-case hex), each once, as <see cref="Parse"/> checks them, except the
    /// size: 1 byte to <see cref="AssetGrant.MaxBytes"/> (4 GiB, inclusive; S8 large media M5).
    /// </summary>
    public static NodeAssetDescriptor? FromQuery(IQueryCollection query, out string? problem)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in query)
        {
            if (!WriteMembers.Contains(name, StringComparer.Ordinal))
                return Fail($"Unknown query member '{Printable(name)}': a write's query is exactly {string.Join(", ", WriteMembers)}.", out problem);
            if (value.Count != 1) return Fail($"'{name}' must appear once.", out problem);
            values[name] = value[0] ?? "";
        }
        return From(values, WriteMembers, AssetGrant.MaxBytes, out problem);
    }

    /// <summary>The descriptor in <paramref name="values"/>, its size (when a member) <paramref name="minSize"/> to <paramref name="maxSize"/>.</summary>
    internal static NodeAssetDescriptor? From(IReadOnlyDictionary<string, string> values, string[] members, long maxSize, out string? problem, long minSize = 1)
    {
        problem = null;
        var missing = members.Where(name => !values.ContainsKey(name)).ToArray();
        if (missing.Length > 0) return Fail($"Missing {string.Join(", ", missing)}.", out problem);
        var assetId = values["assetId"];
        var nodeId = values["nodeId"];
        var operationId = values["operationId"];
        if (!AssetIds.IsAssetId(assetId)) return Fail("'assetId' is not an asset id (the kernel's id grammar).", out problem);
        if (!KernelNode.IsNodeId(nodeId)) return Fail("'nodeId' must be node_ followed by a 26-character ULID.", out problem);
        if (!long.TryParse(values["generation"], NumberStyles.None, CultureInfo.InvariantCulture, out var generation))
            return Fail("'generation' must be 0 or more.", out problem);
        if (!IsOperationId(operationId)) return Fail("'operationId' must be 1 to 128 of A-Z a-z 0-9 . _ : -.", out problem);
        if (!members.Contains("size")) return new NodeAssetDescriptor(assetId, nodeId, generation, 0, AssetGrant.EmptySha256, operationId);
        if (!long.TryParse(values["size"], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < minSize || size > maxSize)
            return Fail($"'size' must be between {minSize} and {maxSize}.", out problem);
        if (!AssetIds.IsSha256(values["sha256"])) return Fail("'sha256' must be 64 lower-case hex digits.", out problem);
        if (size == 0 && values["sha256"] != AssetGrant.EmptySha256)
            return Fail("A zero-byte read must use the SHA-256 of an empty file.", out problem);
        if (!members.Contains("blockSize")) return new NodeAssetDescriptor(assetId, nodeId, generation, size, values["sha256"], operationId);
        if (!long.TryParse(values["blockSize"], NumberStyles.None, CultureInfo.InvariantCulture, out var blockSize) || blockSize != AssetBlocks.BlockSize)
            return Fail($"'blockSize' must be {AssetBlocks.BlockSize}.", out problem);
        if (!AssetIds.IsSha256(values["blockListRoot"])) return Fail("'blockListRoot' must be 64 lower-case hex digits.", out problem);
        return new NodeAssetDescriptor(assetId, nodeId, generation, size, values["sha256"], operationId, blockSize, values["blockListRoot"]);
    }

    private static bool IsOperationId(string? value)
        => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-');

    internal static string Printable(string name)
        => name.Length <= 40 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? name : "(unprintable)";

    internal static NodeAssetDescriptor? Fail(string message, out string? problem)
    {
        problem = message;
        return null;
    }
}

/// <summary>A delete's request: <c>{assetId, nodeId, generation, operationId}</c>, exactly, checked as a descriptor's members.</summary>
public static class NodeAssetDeleteRequest
{
    internal static readonly string[] Members = ["assetId", "nodeId", "generation", "operationId"];

    /// <summary>The request as a descriptor of size 0 and the SHA-256 of no bytes, or null with the problem.</summary>
    public static NodeAssetDescriptor? Parse(ReadOnlyMemory<byte> json, out string? problem)
    {
        try
        {
            using var document = JsonDocument.Parse(json, NodeAssetDescriptor.Strict);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return NodeAssetDescriptor.Fail("The body must be a JSON object.", out problem);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var member in root.EnumerateObject())
            {
                if (!Members.Contains(member.Name, StringComparer.Ordinal))
                    return NodeAssetDescriptor.Fail($"Unknown member '{NodeAssetDescriptor.Printable(member.Name)}': a delete is exactly {string.Join(", ", Members)}.", out problem);
                if (values.ContainsKey(member.Name)) return NodeAssetDescriptor.Fail($"'{member.Name}' appears twice.", out problem);
                var number = member.Name == "generation";
                if (number ? member.Value.ValueKind != JsonValueKind.Number : member.Value.ValueKind != JsonValueKind.String)
                    return NodeAssetDescriptor.Fail($"'{member.Name}' must be {(number ? "an integer" : "a string")}.", out problem);
                values[member.Name] = number ? member.Value.GetRawText() : member.Value.GetString()!;
            }
            return NodeAssetDescriptor.From(values, Members, 0, out problem);
        }
        catch (JsonException)
        {
            return NodeAssetDescriptor.Fail("The body is not one JSON object.", out problem);
        }
    }
}

/// <summary>
/// A range request (S8 large media M2, design section C): one file at one generation as the kernel's location row and
/// stored block list name it, the blocks wanted (<see cref="FirstBlock"/>, <see cref="BlockCount"/>) and the kernel's
/// hash of each (<see cref="BlockSha256s"/>), against which RedCompute checks every block before a byte of it is sent.
/// </summary>
public sealed record NodeAssetRangeDescriptor(string AssetId, string NodeId, long Generation, long Size, string Sha256, int BlockSize,
    string BlockListRoot, long FirstBlock, int BlockCount, IReadOnlyList<string> BlockSha256s, string OperationId)
{
    internal static readonly string[] Members =
        ["assetId", "nodeId", "generation", "size", "sha256", "blockSize", "blockListRoot", "firstBlock", "blockCount", "blockSha256s", "operationId"];

    private static readonly string[] Numbers = ["generation", "size", "blockSize", "firstBlock", "blockCount"];

    /// <summary>The bytes the range covers: whole blocks, the file's last one short.</summary>
    public long Bytes => Math.Min(Size, (FirstBlock + BlockCount) * (long)AssetBlocks.BlockSize) - FirstBlock * AssetBlocks.BlockSize;

    /// <summary>
    /// The request in <paramref name="json"/> (at most <see cref="NodeAssetDescriptor.MaxBodyBytes"/>, parsed as strictly
    /// as a read's descriptor): exactly the eleven members, each once, with the read descriptor's rules for the id, node,
    /// generation and SHA-256, a write's size (1 byte to <see cref="AssetGrant.MaxBytes"/>, 4 GiB) and the product's
    /// operation-id grammar; <c>blockSize</c> 1048576;
    /// <c>blockListRoot</c> and each <c>blockSha256s</c> entry 64 lower-case hex; 1 to <see cref="AssetGrant.MaxRangeBlocks"/>
    /// blocks, all inside the file, one hash per block. The problem names a member, never its value.
    /// </summary>
    public static bool TryParse(ReadOnlyMemory<byte> json, out NodeAssetRangeDescriptor? descriptor, out string? problem)
    {
        descriptor = null;
        if (json.Length > NodeAssetDescriptor.MaxBodyBytes)
            return Fail($"The body must be at most {NodeAssetDescriptor.MaxBodyBytes} bytes.", out problem);
        try
        {
            using var document = JsonDocument.Parse(json, NodeAssetDescriptor.Strict);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("The body must be a JSON object.", out problem);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            List<string>? hashes = null;
            foreach (var member in root.EnumerateObject())
            {
                if (!Members.Contains(member.Name, StringComparer.Ordinal))
                    return Fail($"Unknown member '{NodeAssetDescriptor.Printable(member.Name)}': a range is exactly {string.Join(", ", Members)}.", out problem);
                if (values.ContainsKey(member.Name) || (member.Name == "blockSha256s" && hashes is not null))
                    return Fail($"'{member.Name}' appears twice.", out problem);
                if (member.Name == "blockSha256s")
                {
                    if (member.Value.ValueKind != JsonValueKind.Array) return Fail("'blockSha256s' must be an array.", out problem);
                    hashes = [];
                    foreach (var entry in member.Value.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.String || !AssetIds.IsSha256(entry.GetString()))
                            return Fail("Each 'blockSha256s' entry must be 64 lower-case hex digits.", out problem);
                        if (hashes.Count == AssetGrant.MaxRangeBlocks)
                            return Fail($"'blockSha256s' must have at most {AssetGrant.MaxRangeBlocks} entries.", out problem);
                        hashes.Add(entry.GetString()!);
                    }
                    continue;
                }
                var number = Numbers.Contains(member.Name, StringComparer.Ordinal);
                if (number ? member.Value.ValueKind != JsonValueKind.Number : member.Value.ValueKind != JsonValueKind.String)
                    return Fail($"'{member.Name}' must be {(number ? "an integer" : "a string")}.", out problem);
                values[member.Name] = number ? member.Value.GetRawText() : member.Value.GetString()!;
            }
            var missing = Members.Where(name => name == "blockSha256s" ? hashes is null : !values.ContainsKey(name)).ToArray();
            if (missing.Length > 0) return Fail($"Missing {string.Join(", ", missing)}.", out problem);

            // The read descriptor's rules, and the write's for blockSize and blockListRoot.
            if (NodeAssetDescriptor.From(values, NodeAssetDescriptor.WriteMembers, AssetGrant.MaxBytes, out problem) is not { } file) return false;
            if (!long.TryParse(values["firstBlock"], NumberStyles.None, CultureInfo.InvariantCulture, out var first))
                return Fail("'firstBlock' must be 0 or more.", out problem);
            if (!int.TryParse(values["blockCount"], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                || count is < 1 or > AssetGrant.MaxRangeBlocks)
                return Fail($"'blockCount' must be between 1 and {AssetGrant.MaxRangeBlocks}.", out problem);
            var blocks = AssetBlocks.Count(file.Size);
            if (first >= blocks || count > blocks - first)
                return Fail($"Blocks {first} to {first + count - 1} are not all inside a file of {blocks} blocks.", out problem);
            if (hashes!.Count != count) return Fail("'blockSha256s' must have one entry per block of the range.", out problem);
            descriptor = new NodeAssetRangeDescriptor(file.AssetId, file.NodeId, file.Generation, file.Size, file.Sha256, AssetBlocks.BlockSize,
                file.BlockListRoot!, first, count, hashes, file.OperationId);
            problem = null;
            return true;
        }
        catch (JsonException)
        {
            return Fail("The body is not one JSON object.", out problem);
        }
    }

    private static bool Fail(string message, out string? problem)
    {
        problem = message;
        return false;
    }
}

/// <summary>
/// The kernel's node storage routes (S8 product surface, design B9; the R2 read route generalized):
/// <list type="bullet">
/// <item><c>GET|PUT /nodes/internal/asset-storage</c>: the owner's switch as the kernel sets it (<see cref="NodeAssetStorage"/>).
/// A change of <c>enabled</c> renegotiates every link, so <c>asset.store.v1</c> is offered exactly while it is on.</item>
/// <item><c>GET /nodes/internal/asset-storage/nodes</c>: every remote node's link and the store figures it last reported.</item>
/// <item><c>POST /nodes/internal/asset-read</c> (descriptor body), <c>/asset-write</c> (descriptor query, the bytes as the
/// body), <c>/asset-delete</c> (<c>{assetId, nodeId, generation, operationId}</c>).</item>
/// <item><c>POST /nodes/internal/asset-range</c> (S8 large media M2, <see cref="NodeAssetRangeDescriptor"/>): 1 to 4 verified
/// blocks streamed as they arrive, no spool, in a pool of <see cref="MaxRangePerNode"/> per node of its own, with its own
/// bounds (<see cref="HandleRangeAsync"/>).</item>
/// </list>
/// Every route: the kernel's service identity (<see cref="SettingsEndpoints.IsRedLeafService"/>) from a direct loopback
/// peer with no forwarding header (<see cref="NodeHub.RefusePeer"/>); then, for the asset routes, the switch armed
/// (<c>asset_storage_off</c>), <see cref="NodeUse.AssetStore"/> decided before <see cref="NodeAccess"/>'s defaults, and
/// the node known, remote, confirmed, not revoked, attached now, its link end-to-end encrypted and <c>asset.store.v1</c>
/// negotiated. At most <see cref="MaxPerNode"/> transfers per node (429 <c>asset_store_busy</c>). A fresh grant (the
/// controller key the session negotiated, bound to the node, the Leaf install id, that key id and the live link session
/// id, a fresh jti, <see cref="GrantLifetime"/>) and a fresh <c>blob</c> channel per call. Bytes go through a private
/// temporary file under <see cref="SpoolDirectory"/> (deleted on close), never memory: a read is verified against the
/// descriptor before the first byte is answered; a write's body is verified against its descriptor before any channel
/// opens. A budget of <see cref="DefaultBudget"/> plus <see cref="PerMiB"/> per MiB and an idle bound of
/// <see cref="DefaultIdle"/>; either, or the kernel's abort, resets the channel. Every failure is typed JSON with none
/// of the asset's bytes. Mapped on the app, outside the endpoint registry: never in <c>/discover</c> or OpenAPI. The
/// kernel's public <c>/compute</c> proxy blocks <c>/compute/nodes/internal</c> and below.
/// </summary>
public sealed partial class NodeAssetStoreRoutes
{
    public const string StorageRoute = "/nodes/internal/asset-storage";
    public const string NodesRoute = "/nodes/internal/asset-storage/nodes";
    public const string ReadRoute = "/nodes/internal/asset-read";
    public const string WriteRoute = "/nodes/internal/asset-write";
    public const string DeleteRoute = "/nodes/internal/asset-delete";
    public const string RangeRoute = "/nodes/internal/asset-range";

    /// <summary>The fixed part of a transfer's budget, from the grant to the last byte.</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(30);

    /// <summary>What each MiB adds to the budget.</summary>
    public static readonly TimeSpan DefaultPerMiB = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait for the first byte, or between two.</summary>
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromSeconds(10);

    /// <summary>A grant only has to reach the node's OPEN check.</summary>
    public static readonly TimeSpan GrantLifetime = TimeSpan.FromSeconds(30);

    /// <summary>Transfers in flight per node, reads, writes and deletes together (design B9).</summary>
    public const int MaxPerNode = 2;

    /// <summary>Ranges in flight per node, in their own pool beside <see cref="MaxPerNode"/> (large media design 2.2).</summary>
    public const int MaxRangePerNode = 4;

    /// <summary>
    /// The fixed part of a range's budget. With <see cref="DefaultRangePerBlock"/> and <see cref="DefaultRangeIdle"/> it is
    /// inside the kernel's (10 s + 4 s per block, idle 10 s), so before the first byte the kernel gets RedCompute's 504.
    /// </summary>
    public static readonly TimeSpan DefaultRangeBudget = TimeSpan.FromSeconds(8);

    /// <summary>What each block asked adds to a range's budget.</summary>
    public static readonly TimeSpan DefaultRangePerBlock = TimeSpan.FromSeconds(4);

    /// <summary>A range's longest wait for its first block, or between two.</summary>
    public static readonly TimeSpan DefaultRangeIdle = TimeSpan.FromSeconds(8);

    private static readonly TimeSpan OfflineRetryAfter = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BusyRetryAfter = TimeSpan.FromSeconds(1);

    private readonly NodeRegistry _registry;
    private readonly NodeHub _hub;
    private readonly NodeAssetStorage _storage;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, int> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _rangeSlots = new(StringComparer.Ordinal);

    public NodeAssetStoreRoutes(NodeRegistry registry, NodeHub hub, NodeAssetStorage storage, string spoolDirectory, Action<string> log,
        TimeProvider? time = null)
    {
        _registry = registry;
        _hub = hub;
        _storage = storage;
        _log = log;
        _time = time ?? TimeProvider.System;
        SpoolDirectory = Path.GetFullPath(spoolDirectory);
        SweepSpool();
    }

    /// <summary>Where transfers in flight keep their bytes; emptied at startup.</summary>
    public string SpoolDirectory { get; }

    internal TimeSpan Budget { get; init; } = DefaultBudget;
    internal TimeSpan PerMiB { get; init; } = DefaultPerMiB;
    internal TimeSpan Idle { get; init; } = DefaultIdle;
    internal TimeSpan RangeBudget { get; init; } = DefaultRangeBudget;
    internal TimeSpan RangePerBlock { get; init; } = DefaultRangePerBlock;
    internal TimeSpan RangeIdle { get; init; } = DefaultRangeIdle;

    /// <summary>The fixed part of a write's finishing bound (<see cref="FinishingFor"/>).</summary>
    public static readonly TimeSpan DefaultFinishingFixed = TimeSpan.FromSeconds(10);

    /// <summary>The rate a write's finishing bound assumes for the node's flush and second hash: 32 MiB/s.</summary>
    public const double DefaultFinishingRate = 32.0 * 1024 * 1024;

    internal TimeSpan FinishingFixed { get; init; } = DefaultFinishingFixed;
    internal double FinishingRate { get; init; } = DefaultFinishingRate;

    /// <summary>The spool volume's room this instance draws from: the process's one for <see cref="SpoolDirectory"/> unless a test gives its own.</summary>
    internal NodeAssetSpoolRoom SpoolRoom
    {
        get => _spoolRoom ??= NodeAssetSpoolRoom.For(SpoolDirectory);
        init => _spoolRoom = value;
    }

    private NodeAssetSpoolRoom? _spoolRoom;

    /// <summary>The blob channel's receive window (tests make it small to hold a transfer mid-way); null = the class default.</summary>
    internal int? Window { get; init; }

    // Test hooks: each runs on the transfer's token (cancelled by the abort, the budget or the idle bound).
    internal Func<CancellationToken, Task>? BeforeOpen { get; set; }
    internal Func<long, CancellationToken, Task>? AfterChunk { get; set; }
    internal Func<CancellationToken, Task>? AfterVerified { get; set; }

    public static void Map(IEndpointRouteBuilder app, NodeAssetStoreRoutes routes)
    {
        app.MapGet(StorageRoute, routes.HandleStorageGetAsync).ExcludeFromDescription();
        app.MapPut(StorageRoute, routes.HandleStoragePutAsync).ExcludeFromDescription();
        app.MapGet(NodesRoute, routes.HandleNodesAsync).ExcludeFromDescription();
        app.MapPost(ReadRoute, routes.HandleReadAsync).ExcludeFromDescription();
        app.MapPost(WriteRoute, routes.HandleWriteAsync).ExcludeFromDescription();
        app.MapPost(DeleteRoute, routes.HandleDeleteAsync).ExcludeFromDescription();
        app.MapPost(RangeRoute, routes.HandleRangeAsync).ExcludeFromDescription();
        app.MapGet(SnapshotRoute, routes.HandleAssetSnapshotAsync).ExcludeFromDescription();
    }

    // ================================================================= the switch and the machines

    public async Task HandleStorageGetAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        await context.Response.WriteAsJsonAsync(StateJson(_storage.Current));
    }

    public async Task HandleStoragePutAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        var body = await ReadBodyAsync(context.Request, context.RequestAborted);
        string? problem = "The body must be one JSON object of at most 4096 bytes.";
        if (body is null || ParseSwitch(body.Value, out problem) is not { } request)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_request", problem!));
            return;
        }
        NodeAssetStorageState state;
        bool changed;
        try
        {
            (state, changed) = _storage.Set(request.Enabled, request.LeafInstallId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await RefuseAsync(context, new(StatusCodes.Status500InternalServerError, "storage_unwritable",
                "RedCompute could not record the change; nothing changed."));
            return;
        }
        if (changed) await _hub.RenegotiateAsync();
        await context.Response.WriteAsJsonAsync(StateJson(state));
    }

    /// <summary><c>{"enabled": bool, "leafInstallId": "&lt;32 hex&gt;"|null}</c>: the id required when enabled, ignored when not.</summary>
    internal static (bool Enabled, string? LeafInstallId)? ParseSwitch(ReadOnlyMemory<byte> json, out string? problem)
    {
        problem = null;
        try
        {
            using var document = JsonDocument.Parse(json, NodeAssetDescriptor.Strict);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Problem("The body must be a JSON object.", out problem);
            bool? enabled = null;
            string? installId = null;
            foreach (var member in root.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "enabled" when member.Value.ValueKind is JsonValueKind.True or JsonValueKind.False && enabled is null:
                        enabled = member.Value.GetBoolean();
                        break;
                    case "leafInstallId" when member.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null && installId is null:
                        installId = member.Value.ValueKind == JsonValueKind.String ? member.Value.GetString() : null;
                        break;
                    default:
                        return Problem($"Unexpected member '{NodeAssetDescriptor.Printable(member.Name)}': the body is {{enabled, leafInstallId}}.", out problem);
                }
            }
            if (enabled is null) return Problem("'enabled' must be true or false.", out problem);
            if (enabled == true && !NodeAssetStorage.IsInstallId(installId))
                return Problem("'leafInstallId' must be the Leaf's install id (32 lower-case hex digits) when enabling.", out problem);
            return (enabled.Value, enabled == true ? installId : null);
        }
        catch (JsonException)
        {
            return Problem("The body is not one JSON object.", out problem);
        }

        static (bool, string?)? Problem(string message, out string? problem)
        {
            problem = message;
            return null;
        }
    }

    private static object StateJson(NodeAssetStorageState state) => new
    {
        enabled = state.Enabled,
        leafInstallId = state.LeafInstallId,
        changedAt = state.ChangedAt,
    };

    public async Task HandleNodesAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return;
        }
        var nodes = _registry.Nodes
            .Where(node => node.Kind == NodeKind.Remote)
            .OrderBy(node => node.Id, StringComparer.Ordinal)
            .Select(node =>
            {
                var session = _hub.Server.FindSession(node.Id) is { IsAttached: true } live ? live : null;
                var figures = _hub.StoreFigures(node.Id);
                return new
                {
                    nodeId = node.Id,
                    attached = session is not null,
                    linkEncrypted = session is { PeerStaticKey: not null, ControllerKeyId: not null } && _registry.LinkSecurity(node.Id).E2eRequired,
                    assetStore = session?.HasFeature(LinkFeatures.AssetStoreV1) == true,
                    assetRange = session?.HasFeature(LinkFeatures.AssetStoreRangeV1) == true,
                    snapshotLinkId = session?.HasFeature(AssetSnapshotLink.Feature) == true ? session.LinkSessionId : null,
                    // Files over 64 MiB (M5): only with the store and range negotiated as well.
                    assetLarge = session is not null && session.HasFeature(LinkFeatures.AssetStoreV1)
                                 && session.HasFeature(LinkFeatures.AssetStoreRangeV1) && session.HasFeature(LinkFeatures.AssetStoreLargeV1),
                    store = figures is null ? null : new
                    {
                        quotaBytes = figures.QuotaBytes,
                        usedBytes = figures.UsedBytes,
                        freeBytes = figures.FreeBytes,
                        files = figures.Files,
                        reportedAt = figures.ReportedAt,
                    },
                };
            })
            .ToList();
        await context.Response.WriteAsJsonAsync(new { nodes });
    }

    // ================================================================= read

    public async Task HandleReadAsync(HttpContext context)
    {
        if (await AdmitAsync(context) is not { } admitted) return;
        var body = await ReadBodyAsync(context.Request, context.RequestAborted);
        if (body is null)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_descriptor",
                $"The body must be one JSON descriptor of at most {NodeAssetDescriptor.MaxBodyBytes} bytes."));
            return;
        }
        if (NodeAssetDescriptor.Parse(body.Value, out var problem) is not { } descriptor)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_descriptor", problem!));
            return;
        }
        await RunAsync(context, AssetOps.Read, descriptor, admitted, spoolBytes: descriptor.Size, bodyBytes: null, ReadAsync);
    }

    private async Task<Refusal?> ReadAsync(HttpContext context, NodeAssetDescriptor descriptor, Transfer transfer)
    {
        await using var spool = OpenSpool();
        var counting = new SpoolStream(spool, descriptor.Size, transfer.Room, transfer.Progress);
        try
        {
            if (BeforeOpen is { } before) await before(transfer.Token);
            await AssetStoreClient.ReadAsync(transfer.Session, transfer.Open(AssetOps.Read, descriptor), counting, transfer.Token, Window);
        }
        catch (OperationCanceledException) when (transfer.Token.IsCancellationRequested)
        {
            return transfer.Stopped();
        }
        catch (AssetException refused)
        {
            return Map(refused);
        }
        catch (LinkChannelResetException reset)
        {
            return NodeOffline(reset.Code);
        }

        // The kernel's values decide: the node's trailer and the grant agreed, now the bytes themselves.
        if (counting.Overflowed || counting.Length != descriptor.Size || counting.Sha256() != descriptor.Sha256)
            return new(StatusCodes.Status502BadGateway, AssetErrors.IntegrityMismatch, "The bytes differ from the descriptor's size or SHA-256.");
        try
        {
            if (AfterVerified is { } after) await after(transfer.Token);
        }
        catch (OperationCanceledException) when (transfer.Token.IsCancellationRequested)
        {
        }
        if (context.RequestAborted.IsCancellationRequested) return transfer.Stopped();

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = descriptor.Size;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        spool.Position = 0;
        await spool.CopyToAsync(context.Response.Body, context.RequestAborted);
        return null;
    }

    // ================================================================= write

    public async Task HandleWriteAsync(HttpContext context)
    {
        if (await AdmitAsync(context) is not { } admitted) return;
        if (context.Request.Query.TryGetValue("blockSize", out var sizes) && sizes.Count == 1
            && long.TryParse(sizes[0], NumberStyles.None, CultureInfo.InvariantCulture, out var asked) && asked != AssetBlocks.BlockSize)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "asset_block_size_unsupported",
                $"The only block size accepted is {AssetBlocks.BlockSize}."));
            return;
        }
        if (NodeAssetDescriptor.FromQuery(context.Request.Query, out var problem) is not { } descriptor)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_descriptor", problem!));
            return;
        }
        var expected = AssetBlocks.ListBytes(descriptor.Size) + descriptor.Size;
        // The length is declared (the kernel always sends it): it is what Kestrel's body cap is raised to, and a body of
        // unknown length is never read into the spool.
        if (context.Request.ContentLength is not { } length)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "body_mismatch",
                $"A write declares its Content-Length: the block list and the file make {expected} bytes."));
            return;
        }
        if (length != expected)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "body_mismatch",
                $"The body has {length} bytes; the block list and the file make {expected}."));
            return;
        }
        await RunAsync(context, AssetOps.Write, descriptor, admitted, spoolBytes: descriptor.Size + AssetBlocks.ListBytes(descriptor.Size),
            bodyBytes: expected, WriteAsync);
    }

    private async Task<Refusal?> WriteAsync(HttpContext context, NodeAssetDescriptor descriptor, Transfer transfer)
    {
        await using var spool = OpenSpool();
        var counting = new SpoolStream(spool, descriptor.Size, transfer.Room, (_, _) =>
        {
            transfer.Touch();
            return Task.CompletedTask;
        });
        // The body is the block list (32 bytes per block), then the file. Nothing reaches a channel unless the list
        // hashes to the descriptor's root, each block matches its list entry (only matched blocks reach the spool),
        // and, the final step, the whole file is the descriptor's size and SHA-256.
        var list = new byte[AssetBlocks.ListBytes(descriptor.Size)];
        AssetBlockChecker checker;
        try
        {
            var filled = 0;
            int read;
            while (filled < list.Length && (read = await context.Request.Body.ReadAsync(list.AsMemory(filled), transfer.Token)) > 0)
            {
                filled += read;
                transfer.Touch();
            }
            if (filled < list.Length)
                return new(StatusCodes.Status400BadRequest, "body_mismatch", "The body ends inside the block list.");
            if (AssetBlocks.Root(AssetBlocks.BlockSize, descriptor.Size, list) != descriptor.BlockListRoot)
                return new(StatusCodes.Status400BadRequest, "asset_block_list_mismatch", "The block list does not hash to blockListRoot.");
            checker = new AssetBlockChecker(descriptor.Size, list);
            var buffer = new byte[AssetStoreClient.ChunkBytes];
            while ((read = await context.Request.Body.ReadAsync(buffer, transfer.Token)) > 0)
            {
                if (await checker.AppendAsync(buffer.AsMemory(0, read), block => counting.WriteAsync(block, transfer.Token))) continue;
                if (checker.BadBlock is { } bad)
                    return new(StatusCodes.Status400BadRequest, "asset_block_mismatch", $"Block {bad} does not match its hash in the block list.");
                return new(StatusCodes.Status400BadRequest, "body_mismatch", "The body holds more than the descriptor's size.");
            }
        }
        catch (Exception error) when (error is IOException or BadHttpRequestException or OperationCanceledException)
        {
            return transfer.Token.IsCancellationRequested ? transfer.Stopped()
                : new(StatusCodes.Status400BadRequest, "body_mismatch", "The body could not be read whole.");
        }
        if (!checker.Complete)
            return new(StatusCodes.Status400BadRequest, "body_mismatch", $"The body stops at {checker.Received} of the descriptor's {descriptor.Size} bytes.");
        // The final step, after the last block: the whole file.
        if (counting.Overflowed || counting.Length != descriptor.Size || counting.Sha256() != descriptor.Sha256)
            return new(StatusCodes.Status400BadRequest, "body_mismatch", "The body differs from the descriptor's size or SHA-256.");

        spool.Position = 0;
        AssetTransferResult? result = null;
        try
        {
            if (BeforeOpen is { } before) await before(transfer.Token);
            // Once the last byte went, the node flushes, publishes and hashes the whole file before its trailer: the idle
            // bound gives way to the finishing bound (FinishingFor), inside the budget.
            result = await AssetStoreClient.WriteAsync(transfer.Session, transfer.Open(AssetOps.Write, descriptor), list, spool, transfer.Token,
                Window, async (sent, ct) =>
                {
                    await transfer.Progress(sent, ct);
                    if (sent == descriptor.Size) transfer.Finishing(FinishingFor(descriptor.Size));
                });
        }
        catch (OperationCanceledException) when (transfer.Token.IsCancellationRequested)
        {
            return transfer.Stopped();
        }
        catch (AssetException refused) when (refused.Code == AssetErrors.AlreadyStored)
        {
            // The node holds exactly this generation and these bytes already: done, as the first attempt was.
        }
        catch (AssetException refused)
        {
            return Map(refused);
        }
        catch (LinkChannelResetException reset)
        {
            return NodeOffline(reset.Code);
        }
        if (result is not null && (result.Bytes != descriptor.Size || result.Sha256 != descriptor.Sha256
                                   || result.BlockSize != descriptor.BlockSize || result.BlockListRoot != descriptor.BlockListRoot))
            return new(StatusCodes.Status502BadGateway, AssetErrors.IntegrityMismatch, "The node stored other bytes, or another block list, than the descriptor's.");
        if (context.RequestAborted.IsCancellationRequested) return transfer.Stopped();
        // The node's own figures (equal to the descriptor's, checked above); for a write it already held, the stored
        // entry's, which it compared with the grant's before answering asset_already_stored.
        await context.Response.WriteAsJsonAsync(new
        {
            bytes = result?.Bytes ?? descriptor.Size,
            sha256 = result?.Sha256 ?? descriptor.Sha256,
            generation = descriptor.Generation,
            blockSize = result?.BlockSize ?? descriptor.BlockSize,
            blockListRoot = result?.BlockListRoot ?? descriptor.BlockListRoot,
        });
        return null;
    }

    // ================================================================= delete

    public async Task HandleDeleteAsync(HttpContext context)
    {
        if (await AdmitAsync(context) is not { } admitted) return;
        var body = await ReadBodyAsync(context.Request, context.RequestAborted);
        string? problem = "The body must be one JSON object of at most 4096 bytes.";
        if (body is null || NodeAssetDeleteRequest.Parse(body.Value, out problem) is not { } descriptor)
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, "invalid_request", problem!));
            return;
        }
        await RunAsync(context, AssetOps.Delete, descriptor, admitted, spoolBytes: 0, bodyBytes: null, DeleteAsync);
    }

    private async Task<Refusal?> DeleteAsync(HttpContext context, NodeAssetDescriptor descriptor, Transfer transfer)
    {
        bool deleted;
        try
        {
            if (BeforeOpen is { } before) await before(transfer.Token);
            deleted = await AssetStoreClient.DeleteAsync(transfer.Session, transfer.Open(AssetOps.Delete, descriptor), transfer.Token, Window);
        }
        catch (OperationCanceledException) when (transfer.Token.IsCancellationRequested)
        {
            return transfer.Stopped();
        }
        catch (AssetException refused)
        {
            return Map(refused);
        }
        catch (LinkChannelResetException reset)
        {
            return NodeOffline(reset.Code);
        }
        if (context.RequestAborted.IsCancellationRequested) return transfer.Stopped();
        await context.Response.WriteAsJsonAsync(new { deleted });
        return null;
    }

    // ================================================================= range

    /// <summary>
    /// <c>POST /nodes/internal/asset-range</c> (S8 large media M2, design section C): 1 to 4 whole blocks of one file kept on a
    /// node, each checked against the kernel's hash before a byte of it is answered, streamed as they arrive (no spool).
    /// Nothing is answered before the first block is verified, so any failure until then is a clean typed refusal; after it
    /// the response has started, and a failure cuts it short of its length: the kernel holds whole verified blocks only, sees
    /// the cut, and its next request starting at the missing block gets the clean refusal. The kernel's own abort cancels
    /// the range (its channel reset) and answers nothing.
    /// </summary>
    public async Task HandleRangeAsync(HttpContext context)
    {
        if (await AdmitAsync(context) is not { } admitted) return;
        var body = await ReadBodyAsync(context.Request, context.RequestAborted);
        string? problem = $"The body must be one JSON object of at most {NodeAssetDescriptor.MaxBodyBytes} bytes.";
        if (body is null || !NodeAssetRangeDescriptor.TryParse(body.Value, out var range, out problem))
        {
            await RefuseAsync(context, new(StatusCodes.Status400BadRequest, AssetErrors.BadRequest, problem!));
            return;
        }

        var (refused, session, keyId, key) = Eligible(context, range!.NodeId);
        if (refused is null && !session!.HasFeature(LinkFeatures.AssetStoreRangeV1))
            refused = new(StatusCodes.Status409Conflict, "feature_not_negotiated", $"The node's link did not negotiate {LinkFeatures.AssetStoreRangeV1}.");
        refused ??= LargeRefusal(session!, range.Size);
        var stream = new RangeStream();
        Refusal? failure;
        if (refused is not null)
        {
            failure = refused;
        }
        else if (!TryTakeRangeSlot(range.NodeId))
        {
            failure = new(StatusCodes.Status429TooManyRequests, "asset_store_busy", $"{MaxRangePerNode} ranges with this node are in flight.", BusyRetryAfter);
        }
        else
        {
            try
            {
                using var run = new Transfer(this, context, admitted.State, session!, keyId!, key!, RangeBudget + RangePerBlock * range.BlockCount, RangeIdle);
                failure = await StreamRangeAsync(context, range, run, stream);
            }
            finally
            {
                ReleaseRangeSlot(range.NodeId);
            }
        }
        if (failure is null) return;
        if (context.RequestAborted.IsCancellationRequested)
        {
            LogRange(range, "client_aborted", null);
            return; // the kernel is gone: nothing to answer
        }
        LogRange(range, failure.Code, failure.Block);
        if (stream.Writing)
        {
            // Our own bound cancelled a block's write part-way: the kernel is not taking bytes, so there is nothing to drain
            // to it; the connection goes at once. Some of that (verified) block may already be on the wire: the kernel
            // keeps only whole blocks that hash to its list, and sees the cut.
            context.Abort();
            return;
        }
        if (stream.Started)
        {
            // The status and the length went out with the first block: a clean end would be a lie, and padding would be
            // bytes nobody verified. The route ends with the declared length unmet, written whole blocks only: Kestrel
            // reports the short response as an application error after start and closes the connection once what was
            // flushed has gone out, so the kernel gets every verified block it was sent, then the cut (a premature end,
            // never a clean one). Not HttpContext.Abort(): it drops bytes already flushed but not yet on the socket, so the
            // kernel would lose verified blocks it then asks for again (measured in NodeAssetRangeRouteTests).
            return;
        }
        await RefuseAsync(context, failure);
    }

    /// <summary>Where a range's response is: started (status and headers out with the first block), and a block's write in progress.</summary>
    private sealed class RangeStream
    {
        public bool Started;
        public bool Writing;
    }

    /// <summary>The range's blocks, each written and flushed once verified; null when every block went.</summary>
    private async Task<Refusal?> StreamRangeAsync(HttpContext context, NodeAssetRangeDescriptor range, Transfer transfer, RangeStream stream)
    {
        var response = context.Response;
        async ValueTask OnVerifiedBlock(long index, ReadOnlyMemory<byte> block, CancellationToken ct)
        {
            transfer.Touch();
            if (!stream.Started)
            {
                // The first verified block: only now do the status and the headers exist.
                stream.Started = true;
                response.StatusCode = StatusCodes.Status200OK;
                response.ContentType = "application/octet-stream";
                response.ContentLength = range.Bytes;
                response.Headers.CacheControl = "no-store";
                response.Headers["X-Content-Type-Options"] = "nosniff";
            }
            // Its bytes are valid only during this call: written whole, then flushed, before the next block is taken.
            stream.Writing = true;
            await response.Body.WriteAsync(block, ct);
            await response.Body.FlushAsync(ct);
            stream.Writing = false;
            transfer.Touch();
        }

        try
        {
            if (BeforeOpen is { } before) await before(transfer.Token);
            var result = await AssetStoreClient.RangeAsync(transfer.Session, transfer.OpenRange(range), range.BlockSha256s, OnVerifiedBlock,
                transfer.Token, Window);
            if (result.Bytes != range.Bytes)
                return new(StatusCodes.Status502BadGateway, AssetErrors.IntegrityMismatch, "The node sent another length than the range's.");
            return null;
        }
        catch (OperationCanceledException) when (transfer.Token.IsCancellationRequested)
        {
            return transfer.Stopped();
        }
        catch (AssetException refused)
        {
            return MapRange(refused);
        }
        catch (LinkChannelResetException reset)
        {
            return NodeOffline(reset.Code);
        }
        catch (IOException) when (stream.Started)
        {
            // The kernel's connection failed under a write.
            return new(499, "client_aborted", "The kernel's connection ended during the range.");
        }
    }

    private bool TryTakeRangeSlot(string nodeId)
    {
        lock (_rangeSlots)
        {
            var taken = _rangeSlots.GetValueOrDefault(nodeId);
            if (taken >= MaxRangePerNode) return false;
            _rangeSlots[nodeId] = taken + 1;
            return true;
        }
    }

    private void ReleaseRangeSlot(string nodeId)
    {
        lock (_rangeSlots)
        {
            if (_rangeSlots.GetValueOrDefault(nodeId) <= 1) _rangeSlots.Remove(nodeId);
            else _rangeSlots[nodeId]--;
        }
    }

    /// <summary>A range that did not complete, in the product's line shape: no asset id, no hash (R9 F-4); a bad block by its index.</summary>
    private void LogRange(NodeAssetRangeDescriptor range, string code, long? block)
        => _log(string.Create(CultureInfo.InvariantCulture,
            $"[AssetStore] range generation {range.Generation} on {range.NodeId} (operation {range.OperationId}) blocks {range.FirstBlock}+{range.BlockCount}: {code}")
            + (block is { } k ? string.Create(CultureInfo.InvariantCulture, $" block {k}") : ""));

    // ================================================================= shared

    private sealed record Admitted(NodeAssetStorageState State);

    /// <summary>The caller, then the switch. Null (after answering) when refused.</summary>
    private async Task<Admitted?> AdmitAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RefuseCaller(context) is { } refused)
        {
            await RefuseAsync(context, refused);
            return null;
        }
        var state = _storage.Current;
        if (!state.Armed)
        {
            await RefuseAsync(context, new(StatusCodes.Status403Forbidden, "asset_storage_off",
                "Node storage is off on this RedCompute: the Leaf's owner has not turned it on."));
            return null;
        }
        return new Admitted(state);
    }

    private static Refusal? RefuseCaller(HttpContext context)
    {
        if (!SettingsEndpoints.IsRedLeafService(context.User))
            return new(StatusCodes.Status403Forbidden, "service_only", "Only the kernel uses node storage.");
        if (NodeHub.RefusePeer(context) is { } peer)
            return new(peer.Status, peer.Code, "Only the kernel's direct loopback call uses node storage.");
        return null;
    }

    /// <summary>
    /// One bulk transfer, in this order, every refusal before any byte of a body is read: the node's eligibility, the size
    /// against the link's features (<see cref="LargeRefusal"/>), a slot of <see cref="MaxPerNode"/>, then room for
    /// <paramref name="spoolBytes"/> on the spool volume (<see cref="SpoolRoom"/>), then, for a write, Kestrel's body cap
    /// raised to exactly <paramref name="bodyBytes"/>. Slot and room are released however the transfer ends.
    /// </summary>
    private async Task RunAsync(HttpContext context, string op, NodeAssetDescriptor descriptor, Admitted admitted, long spoolBytes,
        long? bodyBytes, Func<HttpContext, NodeAssetDescriptor, Transfer, Task<Refusal?>> transfer)
    {
        var aborted = context.RequestAborted;
        Refusal? failure;
        var (refused, session, keyId, key) = Eligible(context, descriptor.NodeId);
        refused ??= LargeRefusal(session!, descriptor.Size);
        if (refused is not null)
        {
            failure = refused;
        }
        else if (!TryTakeSlot(descriptor.NodeId))
        {
            failure = new(StatusCodes.Status429TooManyRequests, "asset_store_busy", $"{MaxPerNode} transfers with this node are in flight.", BusyRetryAfter);
        }
        else
        {
            NodeAssetSpoolRoom.Reservation? room = null;
            try
            {
                string? full = null;
                if (spoolBytes > 0 && (room = SpoolRoom.TryReserve(spoolBytes, out full)) is null)
                {
                    failure = new(StatusCodes.Status507InsufficientStorage, "compute_spool_full", full!);
                }
                else if (bodyBytes is { } cap && RaiseBodyLimit(context, cap) is { } capped)
                {
                    failure = capped;
                }
                else
                {
                    var mib = (descriptor.Size + (1 << 20) - 1) >> 20;
                    using var run = new Transfer(this, context, admitted.State, session!, keyId!, key!, Budget + PerMiB * mib, Idle, room);
                    failure = await transfer(context, descriptor, run);
                }
            }
            finally
            {
                room?.Dispose();
                ReleaseSlot(descriptor.NodeId);
            }
        }
        if (failure is null) return;
        if (aborted.IsCancellationRequested)
        {
            Log(op, descriptor, "client_aborted");
            return; // the kernel is gone: nothing to answer
        }
        Log(op, descriptor, failure.Code);
        await RefuseAsync(context, failure);
    }

    private (Refusal? Refusal, LinkSession? Session, string? KeyId, NodeLink.Noise.NoiseKeyPair? Key) Eligible(HttpContext context, string nodeId)
    {
        if (_registry.Find(nodeId) is not { } node || !NodeAccess.Allows(context.User, node, NodeUse.AssetStore))
            return (new(StatusCodes.Status404NotFound, "node_not_found", "No remote node has that id."), null, null, null);
        if (node.Status == NodeStatus.Revoked || _hub.Server.IsRevoked(node.Id))
            return (new(StatusCodes.Status409Conflict, "node_revoked", "This node was revoked."), null, null, null);
        if (!node.Confirmed)
            return (new(StatusCodes.Status409Conflict, "node_not_confirmed", "This node's owner has not confirmed it."), null, null, null);
        if (_hub.Server.FindSession(node.Id) is not { IsAttached: true } session)
            return (new(StatusCodes.Status503ServiceUnavailable, "node_offline", "The node has no live link.", OfflineRetryAfter), null, null, null);
        if (session.ControllerKeyId is not { } keyId || session.PeerStaticKey is null || !_registry.LinkSecurity(node.Id).E2eRequired)
            return (new(StatusCodes.Status409Conflict, "link_not_encrypted", "The node's link is not end-to-end encrypted; node storage needs it."), null, null, null);
        if (!session.HasFeature(LinkFeatures.AssetStoreV1))
            return (new(StatusCodes.Status409Conflict, "feature_not_negotiated", $"The node's link did not negotiate {LinkFeatures.AssetStoreV1}."), null, null, null);
        if (_hub.ControllerKey(keyId) is not { } key)
            return (new(StatusCodes.Status503ServiceUnavailable, "link_key_unavailable", "RedCompute's node link key does not open.", OfflineRetryAfter), null, null, null);
        return (null, session, keyId, key);
    }

    /// <summary>
    /// A write or range of a file over <see cref="AssetGrant.MaxWholeReadBytes"/> on a link that did not negotiate
    /// <see cref="LinkFeatures.AssetStoreLargeV1"/> beside the store and range features (S8 large media M5): 409
    /// <c>feature_not_negotiated</c>, decided before a slot is taken or a byte of the body read. Such a node compiles a
    /// 64 MiB grant cap, so it would refuse only after the whole body was spooled.
    /// </summary>
    private static Refusal? LargeRefusal(LinkSession session, long size)
        => LinkFeatures.AllowsAssetSize(session.HasFeature, size) ? null
            : new(StatusCodes.Status409Conflict, "feature_not_negotiated",
                $"The node's link did not negotiate {LinkFeatures.AssetStoreLargeV1}: files over {AssetGrant.MaxWholeReadBytes} bytes need a newer Leaf Node.");

    /// <summary>
    /// Kestrel's request body cap for this request, raised from its default (30,000,000 bytes) to exactly the write's
    /// declared body, only now: the caller, the switch, the descriptor, the declared length, the node, the slot and the
    /// spool's room were all checked. A server without the feature (a test host) sets no cap to raise. A cap that can no
    /// longer change (the body was already being read) refuses rather than reading past it.
    /// </summary>
    private static Refusal? RaiseBodyLimit(HttpContext context, long bytes)
    {
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is not { } limit) return null;
        if (limit.IsReadOnly)
            return new(StatusCodes.Status500InternalServerError, "body_limit_unavailable", "The request body's size limit can no longer be set.");
        limit.MaxRequestBodySize = bytes;
        return null;
    }

    /// <summary>
    /// How long a node may take after a write's last byte to answer (S8 large media M5): it flushes the file to disk,
    /// publishes it and hashes it whole again. <see cref="FinishingFixed"/> plus the size at <see cref="FinishingRate"/>
    /// (about 138 s at 4 GiB); never less than the idle bound.
    /// </summary>
    internal TimeSpan FinishingFor(long size)
    {
        var bound = FinishingFixed + TimeSpan.FromSeconds((double)size / FinishingRate);
        return bound > Idle ? bound : Idle;
    }

    private bool TryTakeSlot(string nodeId)
    {
        lock (_slots)
        {
            var taken = _slots.GetValueOrDefault(nodeId);
            if (taken >= MaxPerNode) return false;
            _slots[nodeId] = taken + 1;
            return true;
        }
    }

    private void ReleaseSlot(string nodeId)
    {
        lock (_slots)
        {
            if (_slots.GetValueOrDefault(nodeId) <= 1) _slots.Remove(nodeId);
            else _slots[nodeId]--;
        }
    }

    /// <summary>One transfer's grant binding, budget, idle bound and token.</summary>
    private sealed class Transfer : IDisposable
    {
        private readonly NodeAssetStoreRoutes _routes;
        private readonly HttpContext _context;
        private readonly NodeAssetStorageState _state;
        private readonly string _keyId;
        private readonly NodeLink.Noise.NoiseKeyPair _key;
        private readonly CancellationTokenSource _budget;
        private readonly CancellationTokenSource _idle;
        private readonly CancellationTokenSource _linked;
        private readonly TimeSpan _budgetSpan;
        private readonly TimeSpan _idleSpan;
        private TimeSpan? _finishingSpan;

        public Transfer(NodeAssetStoreRoutes routes, HttpContext context, NodeAssetStorageState state, LinkSession session, string keyId,
            NodeLink.Noise.NoiseKeyPair key, TimeSpan budget, TimeSpan idle, NodeAssetSpoolRoom.Reservation? room = null)
        {
            Room = room;
            _routes = routes;
            _context = context;
            _state = state;
            Session = session;
            _keyId = keyId;
            _key = key;
            _budgetSpan = budget;
            _idleSpan = idle;
            _budget = new CancellationTokenSource(_budgetSpan, routes._time);
            _idle = new CancellationTokenSource(_idleSpan, routes._time);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _budget.Token, _idle.Token);
        }

        public LinkSession Session { get; }
        public CancellationToken Token => _linked.Token;

        /// <summary>This transfer's room on the spool volume (none for a delete or a range).</summary>
        public NodeAssetSpoolRoom.Reservation? Room { get; }

        /// <summary>The OPEN for <paramref name="op"/> with a fresh grant bound to this link session.</summary>
        public AssetOpen Open(string op, NodeAssetDescriptor descriptor)
        {
            var now = _routes._time.GetUtcNow();
            var write = op == AssetOps.Write;
            var grant = AssetGrant.Issue(_key, new AssetGrantBinding(descriptor.NodeId, _state.LeafInstallId!, _keyId, Session.LinkSessionId),
                AssetOps.VerbFor(op)!, descriptor.OperationId, descriptor.AssetId, descriptor.Generation, descriptor.Size, descriptor.Sha256,
                "jti_" + Guid.NewGuid().ToString("N"), now, now + GrantLifetime,
                write ? descriptor.BlockSize : null, write ? descriptor.BlockListRoot : null);
            return write ? AssetOpen.ForWrite(grant) : new AssetOpen(op, descriptor.AssetId, descriptor.OperationId, grant);
        }

        /// <summary>The range OPEN with a fresh grant bound to this link session: the file, its block list's root, and the blocks.</summary>
        public AssetOpen OpenRange(NodeAssetRangeDescriptor range)
        {
            var now = _routes._time.GetUtcNow();
            var grant = AssetGrant.Issue(_key, new AssetGrantBinding(range.NodeId, _state.LeafInstallId!, _keyId, Session.LinkSessionId),
                AssetGrant.RangeVerb, range.OperationId, range.AssetId, range.Generation, range.Size, range.Sha256,
                "jti_" + Guid.NewGuid().ToString("N"), now, now + GrantLifetime,
                range.BlockSize, range.BlockListRoot, range.FirstBlock, range.BlockCount);
            return AssetOpen.ForRange(grant);
        }

        /// <summary>A chunk moved: the idle bound starts again, then the test hook.</summary>
        public async Task Progress(long moved, CancellationToken ct)
        {
            Touch();
            if (_routes.AfterChunk is { } hook) await hook(moved, ct);
        }

        /// <summary>The idle bound starts again; once finishing, nothing moves until the node's answer, and nothing restarts it.</summary>
        public void Touch()
        {
            if (Volatile.Read(ref _finishing) != 0) return;
            try
            {
                _idle.CancelAfter(_idleSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private int _finishing;

        /// <summary>
        /// The source's last byte went: from now the node's answer is due within <paramref name="bound"/> (the idle bound's
        /// timer, rescheduled once), the budget still running.
        /// </summary>
        public void Finishing(TimeSpan bound)
        {
            if (Interlocked.Exchange(ref _finishing, 1) != 0) return;
            _finishingSpan = bound;
            try
            {
                _idle.CancelAfter(bound);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public Refusal Stopped()
        {
            if (_context.RequestAborted.IsCancellationRequested) return new(499, "client_aborted", "The kernel abandoned the transfer.");
            if (_budget.IsCancellationRequested)
                return new(StatusCodes.Status504GatewayTimeout, "asset_transfer_budget_exceeded",
                    $"The transfer did not finish within {_budgetSpan.TotalSeconds:0.###} s.");
            if (_finishingSpan is { } finishing)
                return new(StatusCodes.Status504GatewayTimeout, "asset_transfer_idle_timeout",
                    $"The node did not finish the file within {finishing.TotalSeconds:0.###} s of its last byte.");
            return new(StatusCodes.Status504GatewayTimeout, "asset_transfer_idle_timeout",
                $"Nothing moved for {_idleSpan.TotalSeconds:0.###} s.");
        }

        public void Dispose()
        {
            _linked.Dispose();
            _idle.Dispose();
            _budget.Dispose();
        }
    }

    private static Refusal Map(AssetException refused) => refused.Code switch
    {
        AssetErrors.Busy => new(StatusCodes.Status429TooManyRequests, "asset_store_busy", "The node is busy with other transfers.", BusyRetryAfter),
        AssetErrors.StoreFull => new(StatusCodes.Status507InsufficientStorage, AssetErrors.StoreFull, "The node has no room for this file within its quota."),
        AssetErrors.GenerationStale => new(StatusCodes.Status409Conflict, AssetErrors.GenerationStale, "The node holds a newer generation of this file."),
        AssetErrors.IdConflict => new(StatusCodes.Status409Conflict, AssetErrors.IdConflict,
            "The node holds another file whose id differs from this one only in case."),
        AssetErrors.Disabled or AssetErrors.Withdrawn => new(StatusCodes.Status409Conflict, AssetErrors.Disabled,
            "The node's owner has not allowed this Leaf's files there."),
        LinkErrorCodes.ClassNotSupported => new(StatusCodes.Status409Conflict, "feature_not_negotiated",
            "The node refused the operation as one its link did not negotiate."),
        LinkErrorCodes.LinkReset or LinkErrorCodes.Closed => NodeOffline(refused.Code),
        _ => new(StatusCodes.Status502BadGateway, Code(refused.Code), "The node refused or did not complete the transfer."),
    };

    /// <summary>
    /// A range's refusal (design section C): the product's <see cref="Map"/>, except where the kernel's choice depends on it.
    /// A bad block is 502 <c>asset_integrity_mismatch</c> naming the block (absolute index) when known; without one the
    /// node's stored file is not the one asked for. A file without a kept block list (moved before M1, or a case alias)
    /// and a generation the node does not hold are 409, which the kernel answers with the whole-file read or as unavailable.
    /// </summary>
    private static Refusal MapRange(AssetException refused) => refused.Code switch
    {
        AssetErrors.IntegrityMismatch => new(StatusCodes.Status502BadGateway, AssetErrors.IntegrityMismatch,
            refused.Block is { } block
                ? $"Block {block.ToString(CultureInfo.InvariantCulture)} does not match its hash."
                : "The node's stored file, or its block list, is not the one the request names.",
            Block: refused.Block),
        AssetErrors.BlockListMissing => new(StatusCodes.Status409Conflict, AssetErrors.BlockListMissing,
            "The node kept no block list it can trust for this file: read it whole."),
        AssetErrors.GenerationMismatch => new(StatusCodes.Status409Conflict, AssetErrors.GenerationMismatch,
            "The node holds another generation of this file."),
        LinkErrorCodes.ClassNotSupported => new(StatusCodes.Status409Conflict, "feature_not_negotiated",
            $"The node's link did not negotiate {LinkFeatures.AssetStoreRangeV1}."),
        _ => Map(refused),
    };

    private static Refusal NodeOffline(string code) =>
        new(StatusCodes.Status503ServiceUnavailable, "node_offline", $"The node's link ended during the transfer ({Code(code)}).", OfflineRetryAfter);

    /// <summary>A code from the node, if it is one of the link's or the asset store's; anything else is not echoed.</summary>
    private static string Code(string code)
        => code.Length <= 64 && code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '.') ? code : "asset_transfer_failed";

    /// <summary>
    /// A transfer that did not complete, in RedCompute's log. That log is forwarded to the kernel's records (compute-logs), whose
    /// contents the kernel's reference scans read, so the line names the node, the generation and the kernel's operation id, never
    /// the asset id: the kernel's own log ties its operation id to the file.
    /// </summary>
    private void Log(string op, NodeAssetDescriptor descriptor, string code)
        => _log($"[AssetStore] {op} generation {descriptor.Generation.ToString(CultureInfo.InvariantCulture)} "
                + $"on {descriptor.NodeId} (operation {descriptor.OperationId}): {code}");

    /// <summary>A private temporary file in the spool folder, deleted when closed.</summary>
    private FileStream OpenSpool()
    {
        Directory.CreateDirectory(SpoolDirectory);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(SpoolDirectory, Guid.NewGuid().ToString("N") + ".part"), options);
    }

    /// <summary>Leftovers of transfers a previous run did not finish (DeleteOnClose does not survive a crash).</summary>
    private void SweepSpool()
    {
        try
        {
            if (!Directory.Exists(SpoolDirectory)) return;
            foreach (var file in Directory.EnumerateFiles(SpoolDirectory, "*.part"))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log($"[AssetStore] the spool folder could not be swept ({error.GetType().Name})");
        }
    }

    private static async Task<ReadOnlyMemory<byte>?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > NodeAssetDescriptor.MaxBodyBytes) return null;
        var buffer = new byte[NodeAssetDescriptor.MaxBodyBytes + 1];
        var total = 0;
        try
        {
            int read;
            while (total < buffer.Length && (read = await request.Body.ReadAsync(buffer.AsMemory(total), ct)) > 0)
                total += read;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or BadHttpRequestException)
        {
            return null;
        }
        return total is 0 or > NodeAssetDescriptor.MaxBodyBytes ? null : buffer.AsMemory(0, total);
    }

    private static Task RefuseAsync(HttpContext context, Refusal refusal)
    {
        if (context.RequestAborted.IsCancellationRequested || context.Response.HasStarted) return Task.CompletedTask;
        context.Response.StatusCode = refusal.Status;
        if (refusal.RetryAfter is { } retryAfter)
            context.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return refusal.Block is { } block
            ? context.Response.WriteAsJsonAsync(new { error = refusal.Code, message = refusal.Message, block })
            : context.Response.WriteAsJsonAsync(new { error = refusal.Code, message = refusal.Message });
    }

    /// <summary>A typed refusal; <paramref name="Block"/> (a range's bad block, its index in the file) is written only when set.</summary>
    internal sealed record Refusal(int Status, string Code, string Message, TimeSpan? RetryAfter = null, long? Block = null);

    /// <summary>
    /// Where a transfer's bytes land: the spool file, counted and hashed as they are written, at most the descriptor's
    /// size (a write past it is recorded and dropped, so the verification refuses it). Never throws into the link.
    /// </summary>
    private sealed class SpoolStream(FileStream file, long capacity, NodeAssetSpoolRoom.Reservation? room,
        Func<long, CancellationToken, Task> progress) : Stream
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _length;
        private string? _digest;

        public bool Overflowed { get; private set; }
        public override long Length => _length;

        public string Sha256() => _digest ??= Convert.ToHexStringLower(_sha.GetHashAndReset());

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Overflowed) return;
            if (_length + buffer.Length > capacity)
            {
                Overflowed = true;
                return;
            }
            _sha.AppendData(buffer.Span);
            await file.WriteAsync(buffer, cancellationToken);
            _length += buffer.Length;
            room?.Wrote(buffer.Length);
            try
            {
                await progress(_length, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The transfer was given up: the client resets the channel itself, with its own code.
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => file.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
