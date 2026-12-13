using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Auth;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Nodes;
using RedCompute.Node;
using RedCompute.Node.Assets;
using RedCompute.Node.Link;
using RedCompute.Node.Reports;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Noise;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;
/// <summary>
/// The harness of RedCompute's node storage routes (moved here from <see cref="NodeAssetStoreRouteTests"/> unchanged, so
/// <see cref="NodeAssetRangeRouteTests"/> runs on the same rig): the real NodeHub with its link key, a node linked through
/// Noise to it (the agent's initiator, its identity binding checked against the kernel's SPKI) and the real node side
/// (<see cref="NodeLinkHandler"/>, <see cref="AssetStoreHost"/>, a store in a private root holding one file at generation 1),
/// the routes called in process, the node's audit and RedCompute's log.
/// </summary>
public abstract class NodeAssetRouteRig : IAsyncLifetime
{
    private protected const string LeafInstallId = "0123456789abcdef0123456789abcdef";
    private protected const int AssetBytes = 700_000;
    private protected const long Quota = 256L * 1024 * 1024;

    private protected readonly string _root = Path.Combine(Path.GetTempPath(), "rc-asset-store-" + Guid.NewGuid().ToString("N")[..10]);
    private protected readonly string _node = RemoteId(1);
    private protected readonly ECDsa _identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private protected readonly NoiseKeyPair _nodeLinkKey = NoiseKeyPair.Generate();
    private protected readonly JwtService _jwt = new(JwtOptions());
    private protected readonly byte[] _png = Png(AssetBytes, seed: 11);
    private protected readonly string _assetId = Guid.NewGuid().ToString("D") + ".png";
    private protected readonly ConcurrentQueue<string> _rcLog = new();
    private protected NodeRegistry _registry = null!;
    private protected NodeLinkKeyStore _keys = null!;
    private protected NodeHub _hub = null!;
    private protected WebApplication _app = null!;
    private protected NodePaths _paths = null!;
    private protected AuditLog _audit = null!;
    private protected AssetStore _store = null!;
    private protected AssetStoreHost _assets = null!;
    private protected NodeAssetStorage _storage = null!;
    private protected PipedNode? _link;

    private protected string StorageFile => Path.Combine(_root, "rc-state", "node-asset-storage.json");
    private protected string Spool => Path.Combine(_root, "rc-state", "node-asset-spool");
    private protected string FilesFolder => _store.FilesFolder(_node);
    private protected string AssetPath => Path.Combine(FilesFolder, _assetId);
    private protected static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public Task InitializeAsync()
    {
        _registry = Registry(Path.Combine(_root, "nodes"), trustDirectory: Path.Combine(_root, "node-trust"));
        _keys = new NodeLinkKeyStore(Path.Combine(_root, "node-link-key"), _ => { });
        _storage = NodeAssetStorage.Load(StorageFile, line => _rcLog.Enqueue(line));
        _storage.Set(true, LeafInstallId);
        _hub = NewHub();
        _app = WebApplication.CreateSlimBuilder().Build();

        // The node's side, as `leaf-node storage enable` and pairing leave it, holding one file at generation 1.
        var home = Path.Combine(_root, "node-home");
        _paths = NodePaths.Resolve(name => name == NodePaths.HomeVariable ? home : null,
            _ => throw new InvalidOperationException("an isolated home asks for no OS folder"), OperatingSystem.IsWindows());
        Directory.CreateDirectory(_root);
        _store = new AssetStore(_paths);
        _store.Enable(_node, Quota);
        Seed(_png, _assetId, 1);
        _audit = new AuditLog(_paths.Audit);
        var controller = NodeLinkKeyInfo.For(_keys.Keys()[0].PublicKey);
        var pairing = new NodePairing
        {
            NodeId = _node,
            ServerOrigin = "https://leaf.example.test",
            LinkPath = "/api/nodes/link",
            ServerInstallId = LeafInstallId,
            KeyRef = "test-key",
            CredentialStore = "file",
            Fingerprint = "test",
            PairedAt = DateTimeOffset.UtcNow,
            LinkPin = new NodeLinkPin(controller.PublicKey, controller.Fingerprint, controller.KeyId, DateTimeOffset.UtcNow),
        };
        _assets = new AssetStoreHost(_store, () => pairing, _audit, new NodeLog(_paths.LogFile));
        return Task.CompletedTask;
    }

    public virtual async Task DisposeAsync()
    {
        if (_link is not null) await _link.DisposeAsync();
        await _hub.DisposeAsync();
        await _app.DisposeAsync();
        _keys.Dispose();
        _identity.Dispose();
        _nodeLinkKey.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    // ================================================================= the rig

    private protected NodeHub NewHub(Func<bool>? offers = null)
        => new(_registry, _ => { }, new NodeHubOptions { LinkKeys = _keys, AssetStore = offers ?? (() => _storage.Armed) });

    private protected NodeAssetStoreRoutes Routes(TimeSpan? budget = null, TimeSpan? perMiB = null, TimeSpan? idle = null, int? window = null,
        NodeAssetStorage? storage = null)
        => new(_registry, _hub, storage ?? _storage, Spool, line => _rcLog.Enqueue(line))
        {
            Budget = budget ?? NodeAssetStoreRoutes.DefaultBudget,
            PerMiB = perMiB ?? NodeAssetStoreRoutes.DefaultPerMiB,
            Idle = idle ?? NodeAssetStoreRoutes.DefaultIdle,
            Window = window,
            SpoolRoom = AmpleRoom(),
        };

    /// <summary>
    /// A spool room on a fake volume with room for anything: the route tests that are not about the room (M5) never depend
    /// on the test disk's free space or its 1 GiB floor. NodeAssetLargeTests covers the room, and the real measurement.
    /// </summary>
    private protected NodeAssetSpoolRoom AmpleRoom() => new(Spool, _ => new SpoolVolume(1L << 50, 1L << 52));

    private protected void Seed(byte[] bytes, string id, long generation)
    {
        File.WriteAllBytes(Path.Combine(FilesFolder, id), bytes);
        _store.RecordWrite(_node, id, new StoredAsset(generation, bytes.Length, Sha(bytes), DateTimeOffset.UtcNow, AssetBlocks.BlockSize,
            AssetBlocks.RootOf(bytes)));
    }

    /// <summary>
    /// The node linked to the hub: encrypted to RedCompute's key unless <paramref name="plaintext"/>, listing asset.store.v1
    /// (and its range operation) unless told not to, or exactly <paramref name="features"/> when given.
    /// </summary>
    private protected async Task LinkAsync(bool plaintext = false, bool listAssetStore = true, LinkHandler? handler = null,
        IReadOnlyList<string>? features = null)
    {
        _registry.ApplyKernelNodes([Kernel(_node) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = !plaintext }]);
        var nodeHandler = handler ?? new NodeLinkHandler(_node, new NodeReporter(new LocalExecutionHost("node_asset_test"), new NoClis()),
            _audit, new NodeLog(_paths.LogFile), () => "file", assets: _assets);
        _link = new PipedNode(_hub, _node, nodeHandler: nodeHandler, features: features ?? AgentIdentity.FeaturesFor(listAssetStore),
            secure: plaintext ? null : Pinned());
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true } session
                              && (plaintext || session.ControllerKeyId is not null)
                              && _registry.Find(_node)?.Status == NodeStatus.Online, "the node's link");
    }

    private protected Func<ILinkTransport, CancellationToken, Task<ILinkTransport>> Pinned()
        => async (transport, ct) => await NoiseLink.InitiateAsync(transport, new NoiseInitiatorOptions
        {
            NodeId = _node,
            LocalStatic = _nodeLinkKey,
            ServerStatic = _keys.Keys()[0].PublicKey,
            Binding = binding => NoiseBinding.Payload(binding,
                bytes => _identity.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        }, ct);

    private protected string Descriptor(string? assetId = null, string? nodeId = null, long? generation = null, long? size = null, string? sha = null,
        string? operationId = null)
        => new JsonObject
        {
            ["assetId"] = assetId ?? _assetId,
            ["nodeId"] = nodeId ?? _node,
            ["generation"] = generation ?? 1,
            ["size"] = size ?? AssetBytes,
            ["sha256"] = sha ?? Sha(_png),
            ["operationId"] = operationId ?? "op_" + Guid.NewGuid().ToString("N"),
        }.ToJsonString();

    private protected string Query(byte[] bytes, string? assetId = null, string? nodeId = null, long generation = 1, long? size = null, string? sha = null,
        string? root = null, string blockSize = "1048576")
        => "?" + string.Join('&', new (string, string)[]
        {
            ("assetId", assetId ?? _assetId), ("nodeId", nodeId ?? _node), ("generation", generation.ToString()),
            ("size", (size ?? bytes.Length).ToString()), ("sha256", sha ?? Sha(bytes)), ("operationId", "op_" + Guid.NewGuid().ToString("N")),
            ("blockSize", blockSize), ("blockListRoot", root ?? AssetBlocks.RootOf(bytes)),
        }.Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2)));

    /// <summary>A write's body: the block list (default: <paramref name="bytes"/>' own), then the bytes.</summary>
    private protected static byte[] Body(byte[] bytes, byte[]? list = null) => [.. list ?? AssetBlocks.HashList(bytes), .. bytes];

    private protected string DeleteBody(long generation, string? assetId = null, string? nodeId = null)
        => new JsonObject
        {
            ["assetId"] = assetId ?? _assetId, ["nodeId"] = nodeId ?? _node, ["generation"] = generation,
            ["operationId"] = "op_" + Guid.NewGuid().ToString("N"),
        }.ToJsonString();

    private protected sealed record Answer(int Status, IHeaderDictionary Headers, byte[] Body)
    {
        public JsonNode? Json => Body.Length > 0 && Body[0] == (byte)'{' ? JsonNode.Parse(Body) : null;
        public string? Error => Json?["error"]?.GetValue<string>();
    }

    private protected async Task<Answer> SendAsync(NodeAssetStoreRoutes routes, string route, string method = "POST", byte[]? body = null,
        string? query = null, ClaimsPrincipal? user = null, CancellationTokenSource? abort = null, IPAddress? peer = null,
        (string Name, string Value)? header = null, long? contentLength = null)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        NodeAssetStoreRoutes.Map(app, routes);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext { RequestServices = app.Services, User = user ?? RedLeafService(_jwt) };
        context.Request.Method = method;
        if (route == NodeAssetStoreRoutes.SnapshotRoute) context.Request.RouteValues["nodeId"] = _node;
        context.Connection.RemoteIpAddress = peer ?? IPAddress.Loopback;
        if (header is { } h) context.Request.Headers[h.Name] = h.Value;
        if (abort is not null) context.RequestAborted = abort.Token;
        if (query is not null) context.Request.QueryString = new QueryString(query);
        body ??= [];
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = contentLength == -1 ? null : contentLength ?? body.Length; // -1: no declared length
        context.Request.ContentType = route == NodeAssetStoreRoutes.WriteRoute ? "application/octet-stream" : "application/json";
        var response = new MemoryStream();
        context.Response.Body = response;
        await endpoint.RequestDelegate!(context).WaitAsync(TimeSpan.FromSeconds(60));
        await app.DisposeAsync();
        return new Answer(context.Response.StatusCode, context.Response.Headers, response.ToArray());
    }

    private protected Task<Answer> ReadAsync(NodeAssetStoreRoutes routes, string? descriptor = null, CancellationTokenSource? abort = null)
        => SendAsync(routes, NodeAssetStoreRoutes.ReadRoute, body: Encoding.UTF8.GetBytes(descriptor ?? Descriptor()), abort: abort);

    private protected Task<Answer> WriteAsync(NodeAssetStoreRoutes routes, byte[] bytes, string? assetId = null, long generation = 1,
        CancellationTokenSource? abort = null, string? query = null, long? contentLength = null)
        => SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: Body(bytes), query: query ?? Query(bytes, assetId, generation: generation),
            abort: abort, contentLength: contentLength);

    private protected Task<Answer> DeleteAsync(NodeAssetStoreRoutes routes, long generation, string? assetId = null)
        => SendAsync(routes, NodeAssetStoreRoutes.DeleteRoute, body: Encoding.UTF8.GetBytes(DeleteBody(generation, assetId)));

    private protected Task<Answer> PutStorageAsync(NodeAssetStoreRoutes routes, string body)
        => SendAsync(routes, NodeAssetStoreRoutes.StorageRoute, "PUT", Encoding.UTF8.GetBytes(body));

    /// <summary>The node's audit lines for asset operations (one per OPEN that reached <see cref="AssetStoreHost"/>).</summary>
    private protected IReadOnlyList<JsonObject> AssetAudit()
        => _audit.Read().Where(line => line["kind"]?.GetValue<string>() == AssetStoreHost.AuditKind).ToList();

    /// <summary>No byte of the stored file in an answer: a JSON error, or nothing at all.</summary>
    private protected void AssertNoAssetBytes(Answer answer)
    {
        Assert.True(answer.Body.Length < 1024, $"{answer.Body.Length} bytes answered");
        Assert.NotEqual("application/octet-stream", answer.Headers.ContentType.ToString());
        Assert.True(answer.Body.AsSpan().IndexOf(_png.AsSpan(0, 64)) < 0);
    }

    /// <summary>The node's store holds exactly the seeded file, nothing more (no other file, no temporary file).</summary>
    private protected void AssertStoreUnchanged()
    {
        var state = _store.Load(_node);
        Assert.Equal([_assetId], state.Assets.Keys);
        Assert.Equal(1, state.Assets[_assetId].Generation);
        Assert.Equal([AssetPath], Directory.GetFiles(FilesFolder));
        Assert.Equal(_png, File.ReadAllBytes(AssetPath));
    }

    private protected async Task AssertNodeSettledAsync()
    {
        await WaitAsync(() => _assets.ActiveOperations == 0, "the node's slot to be free");
        await WaitAsync(() => _hub.Server.FindSession(_node) is not { } session || session.OpenChannelCount == 0, "the blob channel to retire");
    }

    /// <summary>RedCompute's log reaches the kernel's records (compute-logs): no line names a file (R9 F-4).</summary>
    private protected void AssertNoAssetIdLogged(string assetId)
    {
        Assert.NotEmpty(_rcLog);
        Assert.DoesNotContain(_rcLog, line => line.Contains(Path.GetFileNameWithoutExtension(assetId), StringComparison.OrdinalIgnoreCase));
    }

    private protected void AssertSpoolEmpty() => Assert.True(!Directory.Exists(Spool) || Directory.GetFiles(Spool).Length == 0);

    internal static byte[] Png(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        byte[] head = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        head.AsSpan(0, Math.Min(head.Length, length)).CopyTo(bytes);
        return bytes;
    }

    private protected async Task<JsonObject> WaitForAuditAsync(Func<string, bool> outcome)
    {
        await WaitAsync(() => AssetAudit().Any(line => outcome(line["outcome"]!.GetValue<string>())), "the node's audit line");
        return AssetAudit().First(line => outcome(line["outcome"]!.GetValue<string>()));
    }

    /// <summary>The node no longer holds the file: on Windows it opens exclusively.</summary>
    private protected void AssertFileClosed() => new FileStream(AssetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();

    /// <summary>A probe runner that finds no CLI and starts nothing.</summary>
    private protected sealed class NoClis : IProbeRunner
    {
        public Task<ProbeOutput> RunAsync(string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment,
            TimeSpan timeout, CancellationToken ct)
            => Task.FromResult(new ProbeOutput(false, -1, "", "not installed"));
    }
}
