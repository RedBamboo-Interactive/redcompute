using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
using Xunit.Abstractions;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// RedCompute's range route (S8 large media M2, design section C): <c>POST /nodes/internal/asset-range</c> streams 1 to 4
/// whole blocks of a file kept on a node, each verified against the kernel's hash before a byte of it goes out. On the
/// <see cref="NodeAssetRouteRig"/> (the real hub, a Noise link, the real <see cref="AssetStoreHost"/>), with the route hosted
/// on Kestrel and called over loopback HTTP as the kernel calls it, so headers, flushes and aborts are the real ones. Files
/// reach the node through the write route, which keeps their block list. The node is held mid-range through its
/// <c>BeforeRangeRead</c> test hook (internal to Leaf Node, set by reflection: M1's code is not changed here).
/// </summary>
public sealed class NodeAssetRangeRouteTests : NodeAssetRouteRig
{
    private const int B = AssetBlocks.BlockSize;

    private readonly ITestOutputHelper _output;
    private readonly byte[] _video = Png(3 * B + 17, seed: 31);
    private readonly string _videoId = Guid.NewGuid().ToString("D") + ".mp4";
    private readonly ConcurrentBag<string> _secrets = [];
    private readonly List<IAsyncDisposable> _cleanup = [];
    private NodeGate? _gate;

    public NodeAssetRangeRouteTests(ITestOutputHelper output)
    {
        _output = output;
        Remember(_assetId, _png);
        Remember(_videoId, _video);
    }

    public override async Task DisposeAsync()
    {
        _gate?.Open(); // never leave a node thread held
        foreach (var item in _cleanup) await item.DisposeAsync();
        await base.DisposeAsync();
        // Test 13: no RedCompute log line names a file, its SHA-256, its block-list root or a block hash (R9 F-4).
        foreach (var secret in _secrets)
            Assert.DoesNotContain(_rcLog, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    // ================================================================= the rig

    /// <summary>What no log line may contain: the id (without its extension too), the SHA-256, the root and each block hash.</summary>
    private void Remember(string assetId, byte[] bytes)
    {
        _secrets.Add(assetId);
        _secrets.Add(Path.GetFileNameWithoutExtension(assetId));
        _secrets.Add(Sha(bytes));
        _secrets.Add(AssetBlocks.RootOf(bytes));
        var list = AssetBlocks.HashList(bytes);
        for (var i = 0; i < list.Length; i += AssetBlocks.HashBytes) _secrets.Add(Convert.ToHexStringLower(list.AsSpan(i, AssetBlocks.HashBytes)));
    }

    private NodeAssetStoreRoutes RangeRoutes(TimeSpan? budget = null, TimeSpan? perBlock = null, TimeSpan? idle = null, NodeAssetStorage? storage = null,
        TimeProvider? time = null)
        => new(_registry, _hub, storage ?? _storage, Spool, line => _rcLog.Enqueue(line), time)
        {
            RangeBudget = budget ?? NodeAssetStoreRoutes.DefaultRangeBudget,
            RangePerBlock = perBlock ?? NodeAssetStoreRoutes.DefaultRangePerBlock,
            RangeIdle = idle ?? NodeAssetStoreRoutes.DefaultRangeIdle,
            SpoolRoom = AmpleRoom(), // StoreVideoAsync writes through these routes
        };

    /// <summary>
    /// A range body exactly as the kernel's <c>RemoteBlockReads.Body</c> builds it: the eleven members in its order, the
    /// hashes of the asked blocks from <paramref name="bytes"/>' own list unless given, and a fresh <c>asset-range-</c> id.
    /// </summary>
    internal static string RangeBody(string assetId, string nodeId, long generation, byte[] bytes, long first, int count,
        IReadOnlyList<string>? hashes = null, string? root = null, long? size = null, string? sha = null, string? operationId = null)
    {
        var list = AssetBlocks.HashList(bytes);
        var entries = new JsonArray();
        foreach (var hash in hashes ?? Enumerable.Range(0, count).Select(i => first + i).Select(k =>
                     k >= 0 && (k + 1) * AssetBlocks.HashBytes <= list.Length
                         ? Convert.ToHexStringLower(list.AsSpan((int)(k * AssetBlocks.HashBytes), AssetBlocks.HashBytes))
                         : new string('0', 64)))
            entries.Add(hash);
        return new JsonObject
        {
            ["assetId"] = assetId,
            ["nodeId"] = nodeId,
            ["generation"] = generation,
            ["size"] = size ?? bytes.LongLength,
            ["sha256"] = sha ?? Convert.ToHexStringLower(SHA256.HashData(bytes)),
            ["blockSize"] = B,
            ["blockListRoot"] = root ?? AssetBlocks.RootOf(bytes),
            ["firstBlock"] = first,
            ["blockCount"] = count,
            ["blockSha256s"] = entries,
            ["operationId"] = operationId ?? "asset-range-" + Guid.NewGuid().ToString("N"),
        }.ToJsonString();
    }

    private string VideoBody(long first, int count, IReadOnlyList<string>? hashes = null, string? root = null, string? nodeId = null,
        long generation = 2, string? assetId = null)
        => RangeBody(assetId ?? _videoId, nodeId ?? _node, generation, _video, first, count, hashes, root);

    private static byte[] Slice(byte[] bytes, long first, int count)
        => bytes[(int)(first * B)..(int)Math.Min(bytes.LongLength, (first + count) * B)];

    /// <summary>The video stored on the node through the write route (generation 2), so the node keeps its block list.</summary>
    private async Task StoreVideoAsync(NodeAssetStoreRoutes routes, string? nodeId = null)
    {
        var query = Query(_video, _videoId, nodeId, generation: 2);
        var answer = await SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: Body(_video), query: query);
        Assert.True(answer.Status == 200, $"write: {answer.Status} {answer.Error}");
        await AssertNodeSettledAsync();
    }

    private void Corrupt(string assetId, long block, string? nodeId = null)
    {
        var path = Path.Combine(_store.FilesFolder(nodeId ?? _node), assetId);
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        file.Position = block * B + 9;
        var value = file.ReadByte();
        file.Position = block * B + 9;
        file.WriteByte((byte)(value ^ 0x5A));
    }

    private async Task RangesIdleAsync()
    {
        await WaitAsync(() => _assets.ActiveRanges == 0, "the node's range slots to be free");
        await WaitAsync(() => _hub.Server.FindSession(_node) is not { } session || session.OpenChannelCount == 0, "the range channels to retire");
    }

    private IReadOnlyList<JsonObject> RangeAudit()
        => AssetAudit().Where(line => line["name"]?.GetValue<string>() == AssetGrant.RangeVerb).ToList();

    private IReadOnlyList<string> RangeLog() => _rcLog.Where(line => line.StartsWith("[AssetStore] range ", StringComparison.Ordinal)).ToList();

    private void AssertSpoolUntouched() => Assert.True(!Directory.Exists(Spool) || Directory.GetFiles(Spool).Length == 0);

    /// <summary>
    /// Holds the node's range reads at the offsets <paramref name="holdAt"/> picks (before the file read there: every block
    /// before it was already queued to the link) until <see cref="NodeGate.Open"/>.
    /// </summary>
    private NodeGate Gate(Func<long, bool> holdAt, AssetStoreHost? host = null)
    {
        var gate = new NodeGate(holdAt);
        typeof(AssetStoreHost).GetProperty("BeforeRangeRead", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(host ?? _assets, (Action<long>)gate.Before);
        return _gate = gate;
    }

    private sealed class NodeGate(Func<long, bool> holdAt)
    {
        private readonly ManualResetEventSlim _open = new(false);
        private int _held;

        /// <summary>Reads waiting at the gate now.</summary>
        public int Held => Volatile.Read(ref _held);

        public void Before(long offset)
        {
            if (_open.IsSet || !holdAt(offset)) return;
            Interlocked.Increment(ref _held);
            try
            {
                _open.Wait(TimeSpan.FromSeconds(30));
            }
            finally
            {
                Interlocked.Decrement(ref _held);
            }
        }

        public void Open() => _open.Set();
    }

    /// <summary>The routes on Kestrel over loopback, every request as the kernel's service identity; what each answer started records.</summary>
    private async Task<RangeHost> HostAsync(NodeAssetStoreRoutes routes)
    {
        var host = await RangeHost.StartAsync(routes, RedLeafService(_jwt));
        _cleanup.Add(host);
        return host;
    }

    private sealed class RangeHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private RangeHost(WebApplication app, Uri endpoint)
        {
            _app = app;
            Endpoint = endpoint;
            Client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public Uri Endpoint { get; }
        public HttpClient Client { get; }

        /// <summary>Per request, as the server saw it after the route returned: whether the response had started (a refusal's body starts it too).</summary>
        public ConcurrentQueue<bool> Started { get; } = new();

        public static async Task<RangeHost> StartAsync(NodeAssetStoreRoutes routes, ClaimsPrincipal kernel)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            RangeHost? self = null;
            app.Use(async (context, next) =>
            {
                context.User = kernel;
                try
                {
                    await next(context);
                }
                finally
                {
                    self!.Started.Enqueue(context.Response.HasStarted);
                }
            });
            NodeAssetStoreRoutes.Map(app, routes);
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return self = new RangeHost(app, new Uri(new Uri(address), NodeAssetStoreRoutes.RangeRoute));
        }

        public HttpRequestMessage Post(string body) => new(HttpMethod.Post, Endpoint)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } },
        };

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed record RangeAnswer(int Status, HttpResponseHeaders Headers, HttpContentHeaders Content, byte[] Body, bool Broken)
    {
        public JsonNode? Json => Body.Length > 0 && Body[0] == (byte)'{' ? JsonNode.Parse(Body) : null;
        public string? Error => Json?["error"]?.GetValue<string>();
        public string? RetryAfter => Headers.RetryAfter?.ToString();
    }

    /// <summary>One range call, its body read to the end: <see cref="RangeAnswer.Broken"/> when the connection was cut.</summary>
    private static async Task<RangeAnswer> RangeAsync(RangeHost host, string body, CancellationToken ct = default)
    {
        using var response = await host.Client.SendAsync(host.Post(body), HttpCompletionOption.ResponseHeadersRead, ct);
        var bytes = new MemoryStream();
        var broken = false;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            await stream.CopyToAsync(bytes, ct);
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            broken = true;
        }
        return new RangeAnswer((int)response.StatusCode, response.Headers, response.Content.Headers, bytes.ToArray(), broken);
    }

    /// <summary>Whether the response of the host's one request so far had started, once the route returned.</summary>
    private static async Task<bool> StartedAsync(RangeHost host)
    {
        await WaitAsync(() => !host.Started.IsEmpty, "the route to return");
        return Assert.Single(host.Started);
    }

    /// <summary>A typed refusal: the status and code, no octet-stream, no byte of any stored file.</summary>
    private void AssertRefused(RangeAnswer answer, int status, string code, string? retryAfter = null)
    {
        Assert.True(answer.Status == status && answer.Error == code, $"expected {status} {code}, got {answer.Status} {answer.Error}");
        Assert.Equal(retryAfter, answer.RetryAfter);
        Assert.NotEqual("application/octet-stream", answer.Content.ContentType?.MediaType);
        Assert.False(answer.Broken);
        Assert.True(answer.Body.Length < 1024, $"{answer.Body.Length} bytes answered");
        Assert.True(answer.Body.AsSpan().IndexOf(_video.AsSpan(B, 64)) < 0);
        Assert.True(answer.Body.AsSpan().IndexOf(_png.AsSpan(0, 64)) < 0);
    }

    /// <summary>
    /// Every range slot of <paramref name="host"/>'s routes is free: four ranges held at the node at once all got there
    /// (none refused busy by RedCompute), and once let go all four answer the right bytes.
    /// </summary>
    private async Task AssertRangeSlotsFreeAsync(RangeHost host)
    {
        await RangesIdleAsync();
        var gate = Gate(offset => offset == 0);
        var held = Enumerable.Range(0, NodeAssetStoreRoutes.MaxRangePerNode).Select(_ => RangeAsync(host, VideoBody(0, 1))).ToArray();
        await WaitAsync(() => gate.Held == NodeAssetStoreRoutes.MaxRangePerNode || held.Any(t => t.IsCompleted), "four ranges held at the node");
        gate.Open();
        foreach (var answer in await Task.WhenAll(held))
        {
            Assert.True(answer.Status == 200, $"{answer.Status} {answer.Error}");
            Assert.Equal(Slice(_video, 0, 1), answer.Body);
        }
        await RangesIdleAsync();
    }

    // ================================================================= 1. the feature follows the switch

    [Fact]
    public async Task The_range_feature_is_offered_exactly_while_node_storage_is_armed()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        var first = _hub.Server.FindSession(_node)!;
        Assert.True(first.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.True(first.HasFeature(LinkFeatures.AssetStoreRangeV1));
        var node = Assert.Single((await SendAsync(routes, NodeAssetStoreRoutes.NodesRoute, "GET")).Json!["nodes"]!.AsArray())!;
        Assert.True(node["assetStore"]!.GetValue<bool>());
        Assert.True(node["assetRange"]!.GetValue<bool>());

        // Off: every link renegotiates (no new code path), the node keeps listing both, the hub neither.
        Assert.Equal(200, (await PutStorageAsync(routes, """{"enabled":false,"leafInstallId":null}""")).Status);
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true } s && s.LinkSessionId != first.LinkSessionId
                              && s.ControllerKeyId is not null, "the renegotiated link");
        var second = _hub.Server.FindSession(_node)!;
        Assert.False(second.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.False(second.HasFeature(LinkFeatures.AssetStoreRangeV1));
        node = Assert.Single((await SendAsync(routes, NodeAssetStoreRoutes.NodesRoute, "GET")).Json!["nodes"]!.AsArray())!;
        Assert.False(node["assetStore"]!.GetValue<bool>());
        Assert.False(node["assetRange"]!.GetValue<bool>());
        AssertRefused(await RangeAsync(host, RangeBody(_assetId, _node, 1, _png, 0, 1)), 403, "asset_storage_off");

        // On again: both are back.
        Assert.Equal(200, (await PutStorageAsync(routes, $$"""{"enabled":true,"leafInstallId":"{{LeafInstallId}}"}""")).Status);
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true } s && s.LinkSessionId != second.LinkSessionId
                              && s.ControllerKeyId is not null && _registry.Find(_node)?.Status == NodeStatus.Online, "the link again");
        Assert.True(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.AssetStoreRangeV1));
        Assert.True(Assert.Single((await SendAsync(routes, NodeAssetStoreRoutes.NodesRoute, "GET")).Json!["nodes"]!.AsArray())!["assetRange"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_node_from_before_ranges_keeps_the_store_and_its_ranges_are_409_with_nothing_opened()
    {
        await LinkAsync(features: [.. AgentIdentity.Features, LinkFeatures.AssetStoreV1]);
        var routes = RangeRoutes();
        var host = await HostAsync(routes);

        var node = Assert.Single((await SendAsync(routes, NodeAssetStoreRoutes.NodesRoute, "GET")).Json!["nodes"]!.AsArray())!;
        Assert.True(node["assetStore"]!.GetValue<bool>());
        Assert.False(node["assetRange"]!.GetValue<bool>());

        var answer = await RangeAsync(host, RangeBody(_assetId, _node, 1, _png, 0, 1));
        AssertRefused(answer, 409, "feature_not_negotiated");
        Assert.Contains(LinkFeatures.AssetStoreRangeV1, answer.Json!["message"]!.GetValue<string>());
        Assert.Empty(AssetAudit()); // no channel reached the node
        Assert.Equal(0, _hub.Server.FindSession(_node)!.OpenChannelCount);

        // The whole-file read, the kernel's fallback, still works.
        Assert.Equal(_png, (await ReadAsync(routes)).Body);
    }

    // ================================================================= 2. exact bytes, streamed

    [Fact]
    public async Task A_range_answers_exactly_its_blocks_streamed_with_no_spool()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);
        AssertSpoolUntouched();

        var tail = await RangeAsync(host, VideoBody(1, 3));
        Assert.Equal(200, tail.Status);
        Assert.Equal("application/octet-stream", tail.Content.ContentType!.MediaType);
        Assert.Equal(2L * B + 17, tail.Content.ContentLength);
        Assert.Equal("no-store", tail.Headers.CacheControl!.ToString());
        Assert.False(tail.Broken);
        Assert.Equal(_video[B..], tail.Body);
        AssertSpoolUntouched();

        var head = await RangeAsync(host, VideoBody(0, 1));
        Assert.Equal(200, head.Status);
        Assert.Equal(B, head.Content.ContentLength);
        Assert.Equal(_video[..B], head.Body);

        // The last, short block alone, and all four.
        Assert.Equal(_video[(3 * B)..], (await RangeAsync(host, VideoBody(3, 1))).Body);
        Assert.Equal(_video, (await RangeAsync(host, VideoBody(0, 4))).Body);

        AssertSpoolUntouched();
        await RangesIdleAsync();
        Assert.All(RangeAudit(), line => Assert.Equal("ok", line["outcome"]!.GetValue<string>()));
        Assert.Equal(4, RangeAudit().Count);
        Assert.Empty(RangeLog()); // a clean range logs nothing
    }

    // ================================================================= 3. headers wait for the first verified block

    [Fact]
    public async Task The_status_and_headers_go_out_with_the_first_verified_block_and_not_before()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);

        // Held after block 1 was read, verified and queued: the client has the headers and exactly that block.
        var gate = Gate(offset => offset == 2L * B);
        using (var response = await host.Client.SendAsync(host.Post(VideoBody(1, 3)), HttpCompletionOption.ResponseHeadersRead)
                   .WaitAsync(TimeSpan.FromSeconds(10)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2L * B + 17, response.Content.Headers.ContentLength);
            await using var stream = await response.Content.ReadAsStreamAsync();
            var block = new byte[B];
            await stream.ReadExactlyAsync(block).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(Slice(_video, 1, 1), block);
            await WaitAsync(() => gate.Held == 1, "the node held after block 1");
            var more = stream.ReadAsync(new byte[1]).AsTask();
            await Task.Delay(300);
            Assert.False(more.IsCompleted); // nothing past the verified block
            AssertSpoolUntouched();

            gate.Open();
            Assert.Equal(1, await more.WaitAsync(TimeSpan.FromSeconds(10)));
            var rest = new MemoryStream();
            await stream.CopyToAsync(rest);
            Assert.Equal(B + 17 - 1, rest.Length);
            Assert.Equal(_video[(2 * B + 1)..], rest.ToArray());
        }
        await RangesIdleAsync();

        // Held before the first block: no status at all yet.
        gate = Gate(offset => offset == (long)B);
        var pending = host.Client.SendAsync(host.Post(VideoBody(1, 1)), HttpCompletionOption.ResponseHeadersRead);
        await WaitAsync(() => gate.Held == 1, "the node held before block 1");
        await Task.Delay(300);
        Assert.False(pending.IsCompleted);
        gate.Open();
        using (var response = await pending.WaitAsync(TimeSpan.FromSeconds(10)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(Slice(_video, 1, 1), await response.Content.ReadAsByteArrayAsync());
        }
    }

    // ================================================================= 4. a strict body

    public static TheoryData<string> BadBodyCases() => new()
    {
        "missing member", "extra member", "duplicate member", "4097 bytes", "blockSize 65536", "blockCount 0", "blockCount 5",
        "firstBlock -1", "past the last block", "fewer hashes", "upper-case hash", "size 0", "size over the cap", "operationId with a space",
        "not json", "an array", "blockSha256s not an array", "a number as text",
    };

    [Theory]
    [MemberData(nameof(BadBodyCases))]
    public async Task A_body_that_is_not_exactly_a_range_is_400_with_no_slot_and_no_channel(string why)
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        var good = JsonNode.Parse(VideoBody(1, 2))!.AsObject();
        JsonObject With(string name, JsonNode? value)
        {
            var copy = good.DeepClone().AsObject();
            copy[name] = value;
            return copy;
        }
        var body = why switch
        {
            "missing member" => Remove(good, "blockListRoot"),
            "extra member" => With("path", "C:\\Users\\x\\clip.mp4").ToJsonString(),
            "duplicate member" => good.ToJsonString().Replace("\"blockCount\":2,", "\"blockCount\":2,\"blockCount\":2,"),
            "4097 bytes" => Padded(good, 4097),
            "blockSize 65536" => With("blockSize", 65536).ToJsonString(),
            "blockCount 0" => With("blockCount", 0).ToJsonString(),
            "blockCount 5" => With("blockCount", 5).ToJsonString(),
            "firstBlock -1" => With("firstBlock", -1).ToJsonString(),
            "past the last block" => VideoBody(2, 3),
            "fewer hashes" => VideoBody(1, 2, hashes: [Convert.ToHexStringLower(SHA256.HashData(Slice(_video, 1, 1)))]),
            "upper-case hash" => VideoBody(1, 2, hashes: [Sha(Slice(_video, 1, 1)).ToUpperInvariant(), Sha(Slice(_video, 2, 1))]),
            "size 0" => With("size", 0).ToJsonString(),
            "size over the cap" => With("size", AssetGrant.MaxBytes + 1).ToJsonString(),
            "operationId with a space" => With("operationId", "asset-range 1").ToJsonString(),
            "not json" => "not json",
            "an array" => "[]",
            "blockSha256s not an array" => With("blockSha256s", Sha(Slice(_video, 1, 1))).ToJsonString(),
            "a number as text" => With("firstBlock", "1").ToJsonString(),
            _ => throw new ArgumentOutOfRangeException(nameof(why)),
        };
        if (why == "duplicate member") Assert.Contains("\"blockCount\":2,\"blockCount\":2", body);
        if (why == "4097 bytes") Assert.Equal(4097, Encoding.UTF8.GetByteCount(body));

        var answer = await RangeAsync(host, body);

        AssertRefused(answer, 400, AssetErrors.BadRequest);
        Assert.DoesNotContain("Users", Encoding.UTF8.GetString(answer.Body));
        Assert.Empty(AssetAudit()); // no channel opened
        Assert.Equal(0, _hub.Server.FindSession(_node)!.OpenChannelCount);
        // No slot was taken: four ranges still go at once.
        await StoreVideoAsync(routes);
        await AssertRangeSlotsFreeAsync(host);

        static string Remove(JsonObject body, string name)
        {
            var copy = body.DeepClone().AsObject();
            copy.Remove(name);
            return copy.ToJsonString();
        }

        static string Padded(JsonObject body, int length)
        {
            // A valid range whose operation id is padded with spaces outside the strings until the body is 4097 bytes.
            var text = body.ToJsonString();
            return text[..^1] + new string(' ', length - text.Length) + "}";
        }
    }

    [Fact]
    public void The_descriptor_parser_takes_a_kernel_body_and_the_bounds_of_the_range()
    {
        var body = VideoBody(1, 3);
        Assert.True(NodeAssetRangeDescriptor.TryParse(Encoding.UTF8.GetBytes(body), out var range, out var problem), problem);
        Assert.Equal((1L, 3, 2L * B + 17), (range!.FirstBlock, range.BlockCount, range.Bytes));
        Assert.Equal(_videoId, range.AssetId);
        Assert.Equal(3, range.BlockSha256s.Count);

        // The upper bounds: a file of exactly the 4 GiB cap (M5), its last four blocks.
        var cap = RangeBody(_videoId, _node, 1, [], 4092, 4, hashes: Enumerable.Repeat(new string('a', 64), 4).ToArray(),
            root: new string('b', 64), size: AssetGrant.MaxBytes, sha: new string('c', 64));
        Assert.True(NodeAssetRangeDescriptor.TryParse(Encoding.UTF8.GetBytes(cap), out range, out problem), problem);
        Assert.Equal(4L * B, range!.Bytes);
        var past = RangeBody(_videoId, _node, 1, [], 4093, 4, hashes: Enumerable.Repeat(new string('a', 64), 4).ToArray(),
            root: new string('b', 64), size: AssetGrant.MaxBytes, sha: new string('c', 64));
        Assert.False(NodeAssetRangeDescriptor.TryParse(Encoding.UTF8.GetBytes(past), out _, out problem));
        Assert.Contains("inside", problem);
    }

    /// <summary>
    /// One body exactly as M3's <c>RemoteBlockReads.Body</c> serializes it (redleaf <c>feat/s8-media-m3</c> @ <c>a64c9a15</c>:
    /// a <c>JsonObject</c> in that member order, numbers as numbers, <c>operationId</c> <c>asset-range-</c> + 32 hex), pasted
    /// as a literal. The file is 1,500,000 bytes of <c>(i * 31 + 7) &amp; 0xFF</c>; its hashes were computed outside .NET.
    /// </summary>
    [Fact]
    public async Task The_kernels_own_body_parses_and_answers_200()
    {
        const string assetId = "3f2b8c1e-6d4a-4b7f-9c21-5e8a7d0b1c3f.mp4";
        const string literal = """{"assetId":"3f2b8c1e-6d4a-4b7f-9c21-5e8a7d0b1c3f.mp4","nodeId":"node_01JD0000000000000000000001","generation":3,"size":1500000,"sha256":"8fded0cd134ddf5d8af9fc42f62df1ae422dcad39d2042d2608464a54ef5a0d6","blockSize":1048576,"blockListRoot":"bcbb4f9b844184fdc0925b44c1642b7c166d61feb5e74ba3f56b9ca96af6f5e8","firstBlock":1,"blockCount":1,"blockSha256s":["c497bdd2b778af96c3960d47b8ac14887558d956a1a83184fb3023f53c7b236f"],"operationId":"asset-range-0f1e2d3c4b5a69788796a5b4c3d2e1f0"}""";
        var bytes = new byte[1_500_000];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)((i * 31 + 7) & 0xFF);
        Remember(assetId, bytes);
        Assert.Equal(_node, "node_01JD0000000000000000000001");
        Assert.Equal("bcbb4f9b844184fdc0925b44c1642b7c166d61feb5e74ba3f56b9ca96af6f5e8", AssetBlocks.RootOf(bytes));
        // The same members, order and values as this suite's RangeBody (built like the kernel's).
        Assert.Equal(literal, RangeBody(assetId, _node, 3, bytes, 1, 1, operationId: "asset-range-0f1e2d3c4b5a69788796a5b4c3d2e1f0"));

        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        Assert.Equal(200, (await SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: Body(bytes), query: Query(bytes, assetId, generation: 3))).Status);

        var answer = await RangeAsync(host, literal);

        Assert.Equal(200, answer.Status);
        Assert.Equal(bytes[B..], answer.Body);
    }

    // ================================================================= 6. the status table

    public enum Row
    {
        UnknownNode, Revoked, NotConfirmed, NoLink, PlaintextLink, StoreDisabled, GenerationNotHeld, NoBlockList, CaseAlias, NotHeld, OtherRoot,
    }

    [Theory]
    [InlineData(Row.UnknownNode, 404, "node_not_found", null, false)]
    [InlineData(Row.Revoked, 409, "node_revoked", null, false)]
    [InlineData(Row.NotConfirmed, 409, "node_not_confirmed", null, false)]
    [InlineData(Row.NoLink, 503, "node_offline", "5", false)]
    [InlineData(Row.PlaintextLink, 409, "link_not_encrypted", null, false)]
    [InlineData(Row.StoreDisabled, 409, AssetErrors.Disabled, null, true)]
    [InlineData(Row.GenerationNotHeld, 409, AssetErrors.GenerationMismatch, null, true)]
    [InlineData(Row.NoBlockList, 409, AssetErrors.BlockListMissing, null, true)]
    [InlineData(Row.CaseAlias, 409, AssetErrors.BlockListMissing, null, true)]
    [InlineData(Row.NotHeld, 502, AssetErrors.Missing, null, true)]
    [InlineData(Row.OtherRoot, 502, AssetErrors.IntegrityMismatch, null, true)]
    public async Task Each_refusal_has_its_status_code_and_retry_after(Row row, int status, string code, string? retryAfter, bool reachesNode)
    {
        var nodeId = _node;
        var routes = RangeRoutes();
        var body = (Func<string>)(() => VideoBody(1, 2, nodeId: nodeId));
        switch (row)
        {
            case Row.UnknownNode:
                await LinkAsync();
                nodeId = RemoteId(2);
                break;
            case Row.Revoked:
                await LinkAsync();
                await _hub.RevokeAsync(_node, "revoked_by_owner");
                break;
            case Row.NotConfirmed:
                await LinkAsync();
                _registry.ApplyKernelNodes([Kernel(_node, confirmed: false) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = true }]);
                break;
            case Row.NoLink:
                _registry.ApplyKernelNodes([Kernel(_node) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = true }]);
                break;
            case Row.PlaintextLink:
                await LinkAsync(plaintext: true);
                break;
            case Row.StoreDisabled:
                await LinkAsync();
                await StoreVideoAsync(routes);
                _store.Disable(_node);
                break;
            case Row.GenerationNotHeld:
                await LinkAsync();
                await StoreVideoAsync(routes);
                body = () => VideoBody(1, 2, generation: 3);
                break;
            case Row.NoBlockList:
                // An entry from before M1: the file and its manifest entry, no block size, root or kept list.
                await LinkAsync();
                File.WriteAllBytes(Path.Combine(FilesFolder, _videoId), _video);
                _store.RecordWrite(_node, _videoId, new StoredAsset(2, _video.Length, Sha(_video), DateTimeOffset.UtcNow));
                break;
            case Row.CaseAlias:
                // An older agent's manifest holding the id twice, in two cases (one file on a case-insensitive folder).
                await LinkAsync();
                await StoreVideoAsync(routes);
                _store.Update(_node, state => state with
                {
                    Assets = new Dictionary<string, StoredAsset>(state.Assets, StringComparer.Ordinal) { [_videoId.ToUpperInvariant()] = state.Assets[_videoId] },
                });
                Remember(_videoId.ToUpperInvariant(), _video);
                break;
            case Row.NotHeld:
                await LinkAsync();
                break;
            case Row.OtherRoot:
                // The kernel's hashes are the stored blocks', but the root it names is not the stored one's.
                await LinkAsync();
                await StoreVideoAsync(routes);
                body = () => VideoBody(1, 2, root: AssetBlocks.RootOf(Png(B, seed: 5)));
                break;
        }
        var host = await HostAsync(routes);

        var answer = await RangeAsync(host, body());

        AssertRefused(answer, status, code, retryAfter);
        Assert.Null(answer.Json!["block"]); // no block named: the file is not the one asked for, or not there
        if (reachesNode)
        {
            await RangesIdleAsync();
            Assert.Equal(code, Assert.Single(RangeAudit())["outcome"]!.GetValue<string>());
            Assert.Contains(RangeLog(), line => line.EndsWith(": " + code, StringComparison.Ordinal));
        }
        else
        {
            Assert.Empty(AssetAudit());
        }
        if (row == Row.CaseAlias)
        {
            // The other case of the id gets the same answer; neither opened the file.
            AssertRefused(await RangeAsync(host, VideoBody(1, 2)), 409, AssetErrors.BlockListMissing);
        }
        AssertSpoolUntouched();
    }

    // ================================================================= 7. a bad first block is a clean 502

    [Fact]
    public async Task A_bad_first_block_is_a_clean_502_naming_it()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);
        Corrupt(_videoId, 1);

        var answer = await RangeAsync(host, VideoBody(1, 2));

        AssertRefused(answer, 502, AssetErrors.IntegrityMismatch);
        Assert.Equal(1, answer.Json!["block"]!.GetValue<long>());
        Assert.Equal(new[] { "error", "message", "block" }, answer.Json.AsObject().Select(m => m.Key));
        var line = Assert.Single(RangeLog());
        Assert.EndsWith(": asset_integrity_mismatch block 1", line);
        Assert.Contains($"range generation 2 on {_node} (operation asset-range-", line);
        Assert.Contains("blocks 1+2", line);
        await RangesIdleAsync();
        Assert.Equal(AssetErrors.IntegrityMismatch, Assert.Single(RangeAudit())["outcome"]!.GetValue<string>());
        AssertFileClosed(_videoId);
    }

    private void AssertFileClosed(string assetId)
        => new FileStream(Path.Combine(FilesFolder, assetId), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();

    // ================================================================= 8. a bad later block aborts after whole verified blocks

    [Fact]
    public async Task A_bad_later_block_aborts_the_response_after_the_verified_blocks_and_the_next_request_names_it()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);
        Corrupt(_videoId, 2);

        var answer = await RangeAsync(host, VideoBody(1, 3));

        Assert.Equal(200, answer.Status);
        Assert.Equal(2L * B + 17, answer.Content.ContentLength);
        Assert.True(answer.Broken, "the cut must be seen, never a clean end");
        Assert.Equal(Slice(_video, 1, 1), answer.Body); // exactly the verified block 1, never a byte of block 2
        Assert.Contains(RangeLog(), line => line.EndsWith(": asset_integrity_mismatch block 2", StringComparison.Ordinal));
        Assert.True(await StartedAsync(host));

        // The kernel's next request starts at the missing block: the clean 502 that marks the damage.
        var next = await RangeAsync(host, VideoBody(2, 1));
        AssertRefused(next, 502, AssetErrors.IntegrityMismatch);
        Assert.Equal(2, next.Json!["block"]!.GetValue<long>());

        await AssertRangeSlotsFreeAsync(host);
        AssertFileClosed(_videoId);
    }

    // ================================================================= 9. RedCompute checks the bytes itself

    [Fact]
    public async Task A_node_that_sends_other_bytes_for_the_first_block_gets_a_clean_502_naming_it()
    {
        var lying = new RangeLyingNode(_video, badBlock: 1);
        await LinkAsync(handler: lying);
        var host = await HostAsync(RangeRoutes());

        var answer = await RangeAsync(host, VideoBody(1, 2));

        AssertRefused(answer, 502, AssetErrors.IntegrityMismatch);
        Assert.Equal(1, answer.Json!["block"]!.GetValue<long>());
        Assert.Equal(1, lying.Opens);
        Assert.Contains(RangeLog(), line => line.EndsWith(": asset_integrity_mismatch block 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_node_that_sends_other_bytes_for_a_later_block_is_cut_after_the_verified_ones()
    {
        var lying = new RangeLyingNode(_video, badBlock: 3);
        await LinkAsync(handler: lying);
        var host = await HostAsync(RangeRoutes());

        var answer = await RangeAsync(host, VideoBody(1, 3));

        Assert.Equal(200, answer.Status);
        Assert.True(answer.Broken);
        Assert.Equal(_video[B..(3 * B)], answer.Body); // blocks 1 and 2, verified; nothing of block 3
        Assert.Contains(RangeLog(), line => line.EndsWith(": asset_integrity_mismatch block 3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_kernel_hash_unlike_the_nodes_list_reads_as_a_bad_block()
    {
        // RedCompute trusts the kernel's hashes (the kernel derives them from the list that hashes to the root it sends).
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);

        var answer = await RangeAsync(host, VideoBody(1, 2, hashes: [Sha(Png(B, seed: 6)), Sha(Slice(_video, 2, 1))]));

        AssertRefused(answer, 502, AssetErrors.IntegrityMismatch);
        Assert.Equal(1, answer.Json!["block"]!.GetValue<long>());
    }

    /// <summary>A node that accepts a range OPEN and sends the asked blocks, one of them other bytes, with an honest trailer.</summary>
    private sealed class RangeLyingNode(byte[] real, long badBlock) : LinkHandler
    {
        public int Opens;

        public override ChannelAcceptance? AcceptChannel(LinkSession session, ChannelOpenInfo info)
        {
            if (info.Class != ChannelClasses.Blob.Name) return base.AcceptChannel(session, info);
            Interlocked.Increment(ref Opens);
            var open = AssetOpen.Parse(info.Meta) ?? throw new LinkChannelResetException(AssetErrors.BadRequest, "not an asset OPEN");
            return new ChannelAcceptance(new Sender(real, badBlock, open.Grant.FirstBlock!.Value, (int)open.Grant.BlockCount!.Value));
        }

        private sealed class Sender(byte[] real, long badBlock, long first, int count) : IChannelHandler, IChannelOpenedHandler
        {
            public void OnOpened(LinkChannelHandle channel) => _ = Task.Run(async () =>
            {
                try
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long sent = 0;
                    for (var k = first; k < first + count; k++)
                    {
                        var block = Slice(real, k, 1);
                        if (k == badBlock) block = Png(block.Length, seed: 99);
                        sha.AppendData(block);
                        for (var at = 0; at < block.Length; at += 64 * 1024)
                            await channel.SendAsync(block.AsMemory(at, Math.Min(64 * 1024, block.Length - at)).ToArray(), CancellationToken.None);
                        sent += block.Length;
                    }
                    channel.Close(new ForwardTrailer(sent, Convert.ToHexStringLower(sha.GetHashAndReset())).Encode());
                }
                catch (Exception error) when (error is LinkChannelResetException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
                {
                }
            });

            public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct) => ValueTask.CompletedTask;
            public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;
            public void OnReset(LinkChannelHandle channel, string code, string message) { }
        }
    }

    // ================================================================= 10. the pools are separate

    [Fact]
    public async Task Ranges_have_their_own_pool_of_four_beside_the_two_transfers_and_per_node()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);
        var (other, otherAssets) = await LinkSecondNodeAsync(routes);

        // Four ranges held at the node; a fifth is RedCompute's 429, never sent.
        var gate = Gate(offset => offset == 0);
        var held = Enumerable.Range(0, 4).Select(_ => RangeAsync(host, VideoBody(0, 1))).ToArray();
        await WaitAsync(() => gate.Held == 4, "four ranges held at the node");
        var accepted = RangeAudit().Count + _assets.ActiveRanges;
        var busy = await RangeAsync(host, VideoBody(0, 1));
        AssertRefused(busy, 429, "asset_store_busy", "1");
        Assert.Contains($"{NodeAssetStoreRoutes.MaxRangePerNode} ranges", busy.Json!["message"]!.GetValue<string>());
        Assert.Equal(accepted, RangeAudit().Count + _assets.ActiveRanges); // the fifth never reached the node
        Assert.Contains(RangeLog(), line => line.EndsWith(": asset_store_busy", StringComparison.Ordinal));

        // Meanwhile two whole-file reads run (held mid-transfer), and a third is the bulk pool's 429.
        using var stopReads = new CancellationTokenSource();
        var reads = HoldTwoReads(routes, stopReads);
        await reads.BothHeld.WaitAsync(TimeSpan.FromSeconds(10));
        var third = await ReadAsync(routes);
        Assert.Equal(429, third.Status);
        Assert.Equal("asset_store_busy", third.Error);
        Assert.Contains($"{NodeAssetStoreRoutes.MaxPerNode} transfers", third.Json!["message"]!.GetValue<string>());

        // A range to another machine is not counted against this one.
        var elsewhere = await RangeAsync(host, VideoBody(0, 2, nodeId: other));
        Assert.True(elsewhere.Status == 200, $"{elsewhere.Status} {elsewhere.Error}");
        Assert.Equal(Slice(_video, 0, 2), elsewhere.Body);

        // Everything let go: the held ranges answer, the held reads end, and every slot is free.
        gate.Open();
        foreach (var answer in await Task.WhenAll(held)) Assert.Equal(Slice(_video, 0, 1), answer.Body);
        reads.Release();
        stopReads.Cancel();
        await Task.WhenAll(reads.Requests);
        await AssertNodeSettledAsync();
        Assert.Equal(0, otherAssets.ActiveRanges);

        var again = Gate(offset => offset == 0);
        var ranges = Enumerable.Range(0, 4).Select(_ => RangeAsync(host, VideoBody(0, 1))).ToArray();
        await WaitAsync(() => again.Held == 4, "four ranges held again");
        var readsAgain = HoldTwoReads(routes, null);
        await readsAgain.BothHeld.WaitAsync(TimeSpan.FromSeconds(10));
        readsAgain.Release();
        again.Open();
        foreach (var answer in await Task.WhenAll(ranges)) Assert.Equal(200, answer.Status);
        foreach (var read in await Task.WhenAll(readsAgain.Requests))
        {
            Assert.Equal(200, read.Status);
            Assert.Equal(_png, read.Body);
        }
    }

    private sealed record HeldReads(Task BothHeld, Task<Answer>[] Requests, Action Release);

    /// <summary>Two whole-file reads held after their first chunk (on RedCompute's side) until released.</summary>
    private HeldReads HoldTwoReads(NodeAssetStoreRoutes routes, CancellationTokenSource? abort)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var holding = 1;
        routes.AfterChunk = async (_, ct) =>
        {
            if (Volatile.Read(ref holding) == 0) return;
            if (Interlocked.Increment(ref started) == 2) bothHeld.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        var requests = new[] { ReadAsync(routes, abort: abort), ReadAsync(routes, abort: abort) };
        return new HeldReads(bothHeld.Task, requests, () =>
        {
            Volatile.Write(ref holding, 0);
            release.TrySetResult();
        });
    }

    /// <summary>A second node, linked and storing the video through the write route; its own pairing and keys, the same store root.</summary>
    private async Task<(string NodeId, AssetStoreHost Assets)> LinkSecondNodeAsync(NodeAssetStoreRoutes routes)
    {
        var nodeId = RemoteId(2);
        var identity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var linkKey = NoiseKeyPair.Generate();
        _store.Enable(nodeId, Quota);
        var controller = NodeLinkKeyInfo.For(_keys.Keys()[0].PublicKey);
        var pairing = new NodePairing
        {
            NodeId = nodeId, ServerOrigin = "https://leaf.example.test", LinkPath = "/api/nodes/link", ServerInstallId = LeafInstallId,
            KeyRef = "test-key-2", CredentialStore = "file", Fingerprint = "test-2", PairedAt = DateTimeOffset.UtcNow,
            LinkPin = new NodeLinkPin(controller.PublicKey, controller.Fingerprint, controller.KeyId, DateTimeOffset.UtcNow),
        };
        var assets = new AssetStoreHost(_store, () => pairing, _audit, new NodeLog(_paths.LogFile));
        _registry.ApplyKernelNodes(
        [
            Kernel(_node) with { PublicKeySpki = _identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = true },
            Kernel(nodeId, name: "Laptop") with { PublicKeySpki = identity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = true },
        ]);
        var handler = new NodeLinkHandler(nodeId, new NodeReporter(new LocalExecutionHost("node_asset_test_2"), new NoClis()),
            _audit, new NodeLog(_paths.LogFile), () => "file", assets: assets);
        var link = new PipedNode(_hub, nodeId, nodeHandler: handler, features: AgentIdentity.FeaturesFor(true),
            secure: async (transport, ct) => await NoiseLink.InitiateAsync(transport, new NoiseInitiatorOptions
            {
                NodeId = nodeId,
                LocalStatic = linkKey,
                ServerStatic = _keys.Keys()[0].PublicKey,
                Binding = binding => NoiseBinding.Payload(binding,
                    bytes => identity.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
            }, ct));
        _cleanup.Add(link);
        _cleanup.Add(new Disposer(() =>
        {
            identity.Dispose();
            linkKey.Dispose();
        }));
        await WaitAsync(() => _hub.Server.FindSession(nodeId) is { IsAttached: true, ControllerKeyId: not null }
                              && _registry.Find(nodeId)?.Status == NodeStatus.Online, "the second node's link");
        var write = await SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: Body(_video), query: Query(_video, _videoId, nodeId, generation: 2));
        Assert.True(write.Status == 200, $"write to the second node: {write.Status} {write.Error}");
        await WaitAsync(() => assets.ActiveOperations == 0, "the second node's write to end");
        return (nodeId, assets);
    }

    private sealed class Disposer(Action dispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            dispose();
            return ValueTask.CompletedTask;
        }
    }

    // ================================================================= 11. the kernel aborting

    [Fact]
    public async Task A_kernel_abort_after_the_headers_resets_the_channel_frees_the_slot_and_answers_nothing_more()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);
        var gate = Gate(offset => offset == (long)B);

        using (var abort = new CancellationTokenSource())
        {
            var response = await host.Client.SendAsync(host.Post(VideoBody(0, 3)), HttpCompletionOption.ResponseHeadersRead, abort.Token)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var stream = await response.Content.ReadAsStreamAsync(abort.Token);
            await stream.ReadExactlyAsync(new byte[B], abort.Token);
            abort.Cancel();
            response.Dispose(); // the kernel walks away mid-range
        }

        await WaitAsync(() => _rcLog.Any(line => line.EndsWith(": client_aborted", StringComparison.Ordinal)), "the abort's log line");
        await WaitAsync(() => _hub.Server.FindSession(_node)!.OpenChannelCount == 0, "the channel reset");
        gate.Open();
        var line = await WaitForAuditAsync(outcome => outcome.StartsWith("reset:", StringComparison.Ordinal));
        Assert.Equal(AssetGrant.RangeVerb, line["name"]!.GetValue<string>());
        Assert.Equal("reset:" + LinkErrorCodes.Closed, line["outcome"]!.GetValue<string>());
        await RangesIdleAsync();
        AssertFileClosed(_videoId);
        Assert.Single(RangeLog());
        Assert.EndsWith(": client_aborted", Assert.Single(RangeLog()));
        await AssertRangeSlotsFreeAsync(host);
    }

    [Fact]
    public async Task A_kernel_abort_before_the_first_block_answers_nothing()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);
        var gate = Gate(offset => offset == 0);

        using (var abort = new CancellationTokenSource())
        {
            var request = host.Client.SendAsync(host.Post(VideoBody(0, 2)), HttpCompletionOption.ResponseHeadersRead, abort.Token);
            await WaitAsync(() => gate.Held == 1, "the node held before block 0");
            abort.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }

        await WaitAsync(() => _rcLog.Any(line => line.EndsWith(": client_aborted", StringComparison.Ordinal)), "the abort's log line");
        Assert.False(await StartedAsync(host)); // no status, no header went out
        gate.Open();
        var line = await WaitForAuditAsync(outcome => outcome.StartsWith("reset:", StringComparison.Ordinal));
        Assert.Contains("bytes 0", line["detail"]!.GetValue<string>());
        await RangesIdleAsync();
        AssertFileClosed(_videoId);
        Assert.EndsWith(": client_aborted", Assert.Single(RangeLog()));
        await AssertRangeSlotsFreeAsync(host);
    }

    // ================================================================= 12. bounds

    [Fact]
    public async Task A_node_silent_before_the_first_block_is_504_idle_or_budget_with_no_bytes()
    {
        await LinkAsync();
        var store = RangeRoutes();
        await StoreVideoAsync(store);
        var gate = Gate(offset => offset == 0);

        var idle = await RangeAsync(await HostAsync(RangeRoutes(budget: TimeSpan.FromSeconds(30), idle: TimeSpan.FromMilliseconds(500))), VideoBody(0, 1));
        AssertRefused(idle, 504, "asset_transfer_idle_timeout");

        var budget = await RangeAsync(await HostAsync(RangeRoutes(budget: TimeSpan.FromMilliseconds(500), perBlock: TimeSpan.Zero,
            idle: TimeSpan.FromSeconds(30))), VideoBody(0, 1));
        AssertRefused(budget, 504, "asset_transfer_budget_exceeded");

        gate.Open();
        await RangesIdleAsync();
        Assert.All(RangeAudit(), line => Assert.StartsWith("reset:", line["outcome"]!.GetValue<string>()));
        Assert.Contains(RangeLog(), line => line.EndsWith(": asset_transfer_idle_timeout", StringComparison.Ordinal));
        Assert.Contains(RangeLog(), line => line.EndsWith(": asset_transfer_budget_exceeded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_node_silent_after_the_first_block_aborts_the_response()
    {
        await LinkAsync();
        // The idle bound also covers the wait for the first block, so it must leave that block time to arrive under a
        // loaded machine (the release gate runs suites in parallel); the node is then held for good after it.
        var routes = RangeRoutes(idle: TimeSpan.FromSeconds(5));
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);
        var gate = Gate(offset => offset == (long)B);

        var answer = await RangeAsync(host, VideoBody(0, 3));

        Assert.Equal(200, answer.Status);
        Assert.True(answer.Broken);
        Assert.Equal(Slice(_video, 0, 1), answer.Body);
        Assert.Contains(RangeLog(), line => line.EndsWith(": asset_transfer_idle_timeout", StringComparison.Ordinal));
        gate.Open();
        await RangesIdleAsync();
        await AssertRangeSlotsFreeAsync(host);
    }

    [Fact]
    public async Task The_range_budget_grows_by_the_per_block_allowance()
    {
        await LinkAsync();
        // 200 ms + 2 s per block on a clock only the test moves, with the node's first read held until the test lets it go:
        // the budget runs out exactly when the test says, never because a loaded machine fired a timer late (a real-time
        // hold against a real-time budget left a 300 ms margin, and a late timer let the held block start a 200).
        var clock = new ManualClock(DateTimeOffset.UtcNow); // the node checks the grants it signs against its own real clock
        var routes = RangeRoutes(budget: TimeSpan.FromMilliseconds(200), perBlock: TimeSpan.FromSeconds(2), idle: TimeSpan.FromSeconds(20), time: clock);
        var host = await HostAsync(routes);
        await StoreVideoAsync(routes);
        var holdNext = 0;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        typeof(AssetStoreHost).GetProperty("BeforeRangeRead", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_assets, (Action<long>)(offset =>
            {
                if (offset % B != 0 || Interlocked.Exchange(ref holdNext, 0) != 1) return;
                held.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            }));

        // One block (2.2 s) cannot wait out a node held 2.5 s before its first read: the budget ends it before any byte.
        Volatile.Write(ref holdNext, 1);
        var one = RangeAsync(host, VideoBody(0, 1));
        Assert.True(held.Wait(TimeSpan.FromSeconds(60)), "the node never reached its first read");
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        var refused = await one;
        release.Set();
        AssertRefused(refused, 504, "asset_transfer_budget_exceeded");
        await RangesIdleAsync();

        // Three blocks (6.2 s) can: the same 2.5 s hold leaves 3.7 s of budget, and the clock does not move past it.
        held.Reset();
        release.Reset();
        Volatile.Write(ref holdNext, 1);
        var pending = RangeAsync(host, VideoBody(0, 3));
        Assert.True(held.Wait(TimeSpan.FromSeconds(60)), "the node never reached its first read");
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        release.Set();
        var three = await pending;
        Assert.True(three.Status == 200, $"{three.Status} {three.Error}");
        Assert.Equal(_video[..(3 * B)], three.Body);
        Assert.Equal(new TimeSpan(0, 0, 0, 8), NodeAssetStoreRoutes.DefaultRangeBudget);
        Assert.Equal(TimeSpan.FromSeconds(4), NodeAssetStoreRoutes.DefaultRangePerBlock);
        Assert.Equal(TimeSpan.FromSeconds(8), NodeAssetStoreRoutes.DefaultRangeIdle);
    }

    // ================================================================= measured (report only)

    [Fact]
    public async Task Measure_first_byte_and_throughput_over_the_piped_link()
    {
        await LinkAsync();
        var routes = RangeRoutes();
        var host = await HostAsync(routes);
        var big = Png(16 * B, seed: 41);
        var id = Guid.NewGuid().ToString("N") + ".mp4";
        Remember(id, big);
        Assert.Equal(200, (await SendAsync(routes, NodeAssetStoreRoutes.WriteRoute, body: Body(big), query: Query(big, id, generation: 1))).Status);
        await AssertNodeSettledAsync();
        await RangeAsync(host, RangeBody(id, _node, 1, big, 0, 1)); // warm-up

        var firstBytes = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            var watch = Stopwatch.StartNew();
            using var response = await host.Client.SendAsync(host.Post(RangeBody(id, _node, 1, big, i % 16, 1)), HttpCompletionOption.ResponseHeadersRead);
            await using var stream = await response.Content.ReadAsStreamAsync();
            Assert.Equal(1, await stream.ReadAsync(new byte[1]));
            firstBytes.Add(watch.Elapsed.TotalMilliseconds);
            await stream.CopyToAsync(Stream.Null);
        }

        var total = Stopwatch.StartNew();
        long bytes = 0;
        for (var i = 0; i < 8; i++)
        {
            var answer = await RangeAsync(host, RangeBody(id, _node, 1, big, (i % 4) * 4, 4));
            Assert.Equal(200, answer.Status);
            bytes += answer.Body.Length;
        }
        var seconds = total.Elapsed.TotalSeconds;
        firstBytes.Sort();
        _output.WriteLine($"first byte of a 1-block range: median {firstBytes[firstBytes.Count / 2]:0.0} ms, min {firstBytes[0]:0.0}, max {firstBytes[^1]:0.0}");
        _output.WriteLine($"4-block ranges, sequential: {bytes / (1024.0 * 1024.0) / seconds:0.0} MiB/s ({bytes} bytes in {seconds:0.000} s)");
    }
}
