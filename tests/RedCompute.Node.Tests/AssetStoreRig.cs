using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using RedCompute.Node.Assets;
using RedCompute.Node.Credentials;
using RedCompute.Node.Link;
using RedCompute.Node.Pairing;
using RedCompute.Node.Reports;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Noise;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// The link rig of the node store's tests (<see cref="AssetStoreTests"/>, <see cref="AssetStoreRangeHostTests"/>): a
/// pinned pairing in a temporary node home, NodeHub in miniature answering the Noise handshake with the controller key,
/// the running agent, grants the test controller signs, and the client calls with their refusal codes.
/// </summary>
public abstract class AssetStoreRig : IAsyncLifetime
{
    private protected const string NodeId = NodeAgentLinkTests.NodeId;
    private protected const string LeafInstallId = "leaf_install_01JTEST";
    private protected const int AssetBytes = 700_000;
    private protected const long Quota = 256L * 1024 * 1024;

    private protected readonly NodeHome _home = new("asset");
    private protected readonly NoiseKeyPair _controller = NoiseKeyPair.Generate();
    private protected readonly string _outside;
    private protected readonly byte[] _png = Png(AssetBytes, seed: 7);
    private protected readonly string _assetId = Guid.NewGuid().ToString("D") + ".png";
    private protected LinkServer? _server;
    private protected ServerSide? _side;
    private protected (NodeAgent Agent, Task Run, CancellationTokenSource Stop)? _running;
    private protected int _jti;

    protected AssetStoreRig()
    {
        _outside = Path.Combine(_home.Root, "outside");
        Directory.CreateDirectory(_outside);
    }

    public Task InitializeAsync() => PairPinnedAsync();

    public async Task DisposeAsync()
    {
        if (_running is { } running)
        {
            running.Stop.Cancel();
            await running.Agent.DisposeAsync();
            try { await running.Run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException) { }
        }
        if (_server is not null) await _server.DisposeAsync();
        _controller.Dispose();
        _home.Dispose(); // a recursive delete removes a junction or symlink left behind, never its target
    }

    // ================================================================= the rig

    /// <summary>One stored file as the kernel names it: id, generation, bytes.</summary>
    private protected sealed record Asset(string Id, long Generation, byte[] Bytes)
    {
        public long Size => Bytes.Length;
        public string Sha256 => Convert.ToHexStringLower(SHA256.HashData(Bytes));
    }

    /// <summary>A pinned pairing as pair leaves it: identity and link keys, the controller key pinned, the Leaf's install id.</summary>
    private protected async Task PairPinnedAsync()
    {
        await LinkedAgent.PairLocallyAsync(_home);
        var env = _home.Environment();
        var state = env.StateStore.Load();
        var pairing = state.Pairing!;
        new FileKeyStore(_home.Paths).CreateLinkKey(pairing.KeyRef, pairing.ServerOrigin, pairing.NodeId).Dispose();
        var info = NodeLinkKeyInfo.For(_controller.PublicKey);
        env.StateStore.Save(state with
        {
            Pairing = pairing with { ServerInstallId = LeafInstallId, LinkPin = new NodeLinkPin(info.PublicKey, info.Fingerprint, info.KeyId, DateTimeOffset.UtcNow) },
        });
    }

    /// <summary>
    /// Pairs again the way <c>leaf-node pair</c> does (S8 R3a), against a kernel whose answer pins the controller key as
    /// the server link key and carries <paramref name="serverInstallId"/> (none when null), replacing the rig's pairing.
    /// </summary>
    private protected async Task PairThroughKernelAsync(string? serverInstallId)
    {
        var info = NodeLinkKeyInfo.For(_controller.PublicKey);
        var http = new StubHttp((request, body) =>
        {
            if (request.RequestUri!.AbsolutePath != NodeServerClient.PairPath)
                return PairingTests.Json(HttpStatusCode.OK, new JsonObject { ["ok"] = true });
            var answer = new JsonObject
            {
                ["nodeId"] = NodeId,
                ["fingerprint"] = NodeCrypto.Fingerprint(Convert.FromBase64String(JsonNode.Parse(body)!["publicKey"]!.GetValue<string>())),
                ["linkKey"] = new JsonObject
                {
                    ["protocol"] = info.Protocol, ["publicKey"] = info.PublicKey, ["fingerprint"] = info.Fingerprint, ["keyId"] = info.KeyId,
                },
            };
            if (serverInstallId is not null) answer["serverInstallId"] = serverInstallId;
            return PairingTests.Json(HttpStatusCode.Created, answer);
        });
        var env = _home.Environment(server: () => new NodeServerClient(http));
        env.StateStore.Save(NodeState.Empty);
        Assert.Equal(0, await new NodeCommands(env, new StringWriter())
            .RunAsync(["pair", "--server", "https://leaf.example.test", "--code", "ABCD-EFGH"], CancellationToken.None));
        Assert.Equal(serverInstallId, env.StateStore.Load().Pairing!.ServerInstallId);
    }

    private protected AssetStore Store => new(_home.Paths);
    private protected string FilesFolder => Store.FilesFolder(NodeId);
    private protected string AssetPath => Path.Combine(FilesFolder, _assetId);

    private protected void EnableStore(long quota = Quota) => Store.Enable(NodeId, quota);

    /// <summary>A file the store holds, put there directly (as a finished write leaves it).</summary>
    private protected Asset Seed(byte[]? bytes = null, string? id = null, long generation = 1)
    {
        var asset = new Asset(id ?? _assetId, generation, bytes ?? _png);
        if (!Store.IsEnabled(NodeId)) EnableStore();
        File.WriteAllBytes(Path.Combine(FilesFolder, asset.Id), asset.Bytes);
        Store.RecordWrite(NodeId, asset.Id, new StoredAsset(generation, asset.Size, asset.Sha256, DateTimeOffset.UtcNow,
            AssetBlocks.BlockSize, AssetBlocks.RootOf(asset.Bytes)));
        return asset;
    }

    private protected Asset NewAsset(int length = AssetBytes, int seed = 11, long generation = 1, string? id = null) =>
        new(id ?? _assetId, generation, Png(length, seed));

    /// <summary>Nothing of <paramref name="id"/> is in the store: no manifest entry, no file, no temporary file.</summary>
    private protected void AssertNothingStored(string id)
    {
        Assert.False(Store.Load(NodeId).Assets.ContainsKey(id));
        Assert.Empty(Directory.GetFiles(FilesFolder, id + "*"));
        Assert.Empty(Directory.GetFiles(FilesFolder, "." + id + "*"));
    }

    private protected byte[] NodeSpki()
    {
        var pairing = _home.Environment().StateStore.Load().Pairing!;
        using var key = new FileKeyStore(_home.Paths).Open(pairing.KeyRef, pairing.ServerOrigin)!;
        return key.ExportSubjectPublicKeyInfo();
    }

    /// <summary>
    /// NodeHub in miniature: the controller key answers the Noise handshake and the server lists asset.store.v1, and
    /// asset.store.range.v1 unless <paramref name="range"/> is false, and asset.store.large.v1 (M5) with it unless
    /// <paramref name="large"/> is false (an RC from before M5).
    /// </summary>
    private protected async Task<LinkSession> StartAsync(bool range = true, bool large = true)
    {
        _server = new LinkServer(new LinkServerOptions
        {
            ServerEpoch = "epoch-1",
            HandlerFactory = _ => _side = new ServerSide(),
            Features = range && large
                ? [.. LinkedAgent.Phase4Features, LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1, LinkFeatures.AssetStoreLargeV1]
                : range
                    ? [.. LinkedAgent.Phase4Features, LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1]
                    : [.. LinkedAgent.Phase4Features, LinkFeatures.AssetStoreV1],
            Secure = async (transport, nodeId, ct) => (await NoiseLink.AcceptAsync(transport, new NoiseResponderOptions
            {
                NodeId = nodeId,
                LocalStatics = [_controller],
                Verify = (binding, payload, _) => ValueTask.FromResult(NoiseBinding.Verify(NodeSpki(), binding, payload)),
                AllowPlaintext = _ => ValueTask.FromResult(false),
            }, ct)).Transport,
        });
        var server = _server;
        var env = _home.Environment(dial: (pairing, key) => token =>
        {
            var (node, hub) = LinkPipe.Create();
            _ = server.RunAsync(hub, pairing.NodeId, CancellationToken.None);
            return Task.FromResult(node);
        });
        var agent = new NodeAgent(env);
        var stop = new CancellationTokenSource();
        _running = (agent, agent.RunAsync(stop.Token), stop);
        await Wait.UntilAsync(() => server.IsOnline(NodeId) && agent.Client?.Status == LinkClientStatus.Online, "the encrypted link");
        return server.FindSession(NodeId)!;
    }

    private protected NodeAgent Agent => _running!.Value.Agent;

    /// <summary>The owner changed the store: the agent sets the link up again; the new session.</summary>
    private protected async Task<LinkSession> RelinkAsync()
    {
        var before = _server!.FindSession(NodeId)!.LinkSessionId;
        Agent.AssetsChanged();
        await Wait.UntilAsync(() => _server.FindSession(NodeId) is { IsAttached: true } s && s.LinkSessionId != before
                                    && Agent.Client?.Status == LinkClientStatus.Online, "the new link");
        return _server.FindSession(NodeId)!;
    }

    private protected Task IdleAsync() => Wait.UntilAsync(() => Agent.Assets.ActiveOperations == 0, "the operation's slot");

    private protected AssetGrant Grant(LinkSession session, Asset asset, string verb = AssetGrant.ReadVerb, string? assetId = null, string? op = null,
        string? jti = null, long? generation = null, long? size = null, string? sha = null, int notBefore = 0, int lifetime = 30,
        string? nodeId = null, string? leaf = null, string? keyId = null, string? linkSessionId = null, NoiseKeyPair? key = null,
        string? blockListRoot = null, long? firstBlock = null, long? blockCount = null)
    {
        var binding = new AssetGrantBinding(nodeId ?? NodeId, leaf ?? LeafInstallId, keyId ?? NodeLinkKeyInfo.For(_controller.PublicKey).KeyId,
            linkSessionId ?? session.LinkSessionId);
        var now = DateTimeOffset.UtcNow;
        var n = Interlocked.Increment(ref _jti);
        var delete = verb == AssetGrant.DeleteVerb;
        var blocks = verb is AssetGrant.WriteVerb or AssetGrant.RangeVerb;
        var range = verb == AssetGrant.RangeVerb;
        return AssetGrant.Issue(key ?? _controller, binding, verb, op ?? $"op-{n}", assetId ?? asset.Id, generation ?? asset.Generation,
            size ?? (delete ? 0 : asset.Size), sha ?? (delete ? AssetGrant.EmptySha256 : asset.Sha256), jti ?? $"jti-{n}",
            now.AddSeconds(notBefore), now.AddSeconds(notBefore + lifetime),
            blocks ? AssetBlocks.BlockSize : null,
            blocks ? blockListRoot ?? AssetBlocks.RootOf(asset.Bytes) : null,
            range ? firstBlock ?? 0 : null, range ? blockCount ?? 1 : null);
    }

    private protected static string OpFor(string verb) => verb switch
    {
        AssetGrant.ReadVerb => AssetOps.Read,
        AssetGrant.WriteVerb => AssetOps.Write,
        AssetGrant.RangeVerb => AssetOps.Range,
        _ => AssetOps.Delete,
    };

    private protected static AssetOpen Open(AssetGrant grant) =>
        grant.Verb == AssetGrant.WriteVerb ? AssetOpen.ForWrite(grant)
        : grant.Verb == AssetGrant.RangeVerb ? AssetOpen.ForRange(grant)
        : new(OpFor(grant.Verb), grant.AssetId, grant.OperationId, grant);

    private protected static async Task<(AssetTransferResult? Result, string? Code, byte[] Bytes)> ReadAsync(LinkSession session, AssetOpen open,
        CancellationToken ct = default, int? window = null, Stream? destination = null)
    {
        var received = destination ?? new MemoryStream();
        try
        {
            var result = await AssetStoreClient.ReadAsync(session, open, received, ct, window).WaitAsync(TimeSpan.FromSeconds(30), ct);
            return (result, null, (received as MemoryStream)?.ToArray() ?? []);
        }
        catch (AssetException refused)
        {
            return (null, refused.Code, (received as MemoryStream)?.ToArray() ?? []);
        }
    }

    /// <summary>The message of the last write the node refused (the block index of a bad block is in it).</summary>
    private protected string? _refusal;

    /// <summary>Sends <paramref name="list"/> (default: <paramref name="body"/>'s own block list), then <paramref name="body"/>.</summary>
    private protected async Task<(AssetTransferResult? Result, string? Code)> WriteAsync(LinkSession session, AssetOpen open, byte[] body,
        CancellationToken ct = default, Func<long, CancellationToken, Task>? progress = null, byte[]? list = null)
    {
        try
        {
            return (await AssetStoreClient.WriteAsync(session, open, list ?? AssetBlocks.HashList(body), new MemoryStream(body), ct, progress: progress)
                .WaitAsync(TimeSpan.FromSeconds(30), ct), null);
        }
        catch (AssetException refused)
        {
            _refusal = refused.Message;
            return (null, refused.Code);
        }
    }

    private protected Task<(AssetTransferResult? Result, string? Code)> WriteAsync(LinkSession session, Asset asset) =>
        WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), asset.Bytes);

    private protected async Task<(bool? Deleted, string? Code)> DeleteAsync(LinkSession session, Asset asset, long? generation = null)
    {
        try
        {
            return (await AssetStoreClient.DeleteAsync(session, Open(Grant(session, asset, AssetGrant.DeleteVerb, generation: generation)),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)), null);
        }
        catch (AssetException refused)
        {
            return (null, refused.Code);
        }
    }

    /// <summary>The <paramref name="count"/>-th audit line with this outcome (waited for).</summary>
    private protected async Task<JsonObject> AuditLineAsync(string outcome, int count = 1)
    {
        static bool Matches(JsonObject l, string outcome) =>
            l["kind"]!.GetValue<string>() == AssetStoreHost.AuditKind && l["outcome"]!.GetValue<string>() == outcome;
        var lines = await Wait.AuditAsync(_home.Environment().Audit, a => a.Count(l => Matches(l, outcome)) >= count);
        var matching = lines.Where(l => Matches(l, outcome)).ToList();
        Assert.True(matching.Count >= count, $"{count} audit line(s) {outcome}, found {matching.Count}");
        return matching[count - 1];
    }

    private protected IEnumerable<JsonObject> StoreReports() => TimedStoreReports().Select(r => r.Store);

    private protected IEnumerable<(DateTime At, JsonObject Store)> TimedStoreReports() =>
        _side?.TimedReports.Where(r => r.Report["assetStore"] is JsonObject).Select(r => (r.At, r.Report["assetStore"]!.AsObject())) ?? [];

    /// <summary>A PNG signature and IHDR chunk header, then seeded bytes.</summary>
    internal static byte[] Png(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        byte[] head = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        head.AsSpan(0, Math.Min(head.Length, length)).CopyTo(bytes);
        return bytes;
    }
}
