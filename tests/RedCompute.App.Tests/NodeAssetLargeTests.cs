using System.Collections.Concurrent;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Nodes;
using RedCompute.Node;
using RedCompute.Node.Assets;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.Tests;
using Xunit;
using static RedCompute.App.Tests.NodeTestKit;

namespace RedCompute.App.Tests;

/// <summary>
/// S8 large media M5 on RedCompute's routes (brief section 3): files up to 4 GiB may be written and read in ranges, a whole
/// read stays at 64 MiB, a node must negotiate <c>asset.store.large.v1</c> for anything larger, every write's spool bytes
/// are reserved against the spool volume before its body is read, Kestrel's body cap is raised to exactly the write's body
/// only once everything else was checked, and the node's flush and second hash after the last byte run under a finishing
/// bound instead of the idle bound. Every body-size case goes through real Kestrel over loopback HTTP, as the kernel calls
/// it (<see cref="NodeAssetRouteRig"/>'s in-process calls have no body cap: that is how U1 went unseen). Refusals that must
/// come before the body is read send <c>Expect: 100-continue</c>, so the body leaves the client only if the route reads it,
/// and the host records, per request, whether the body was read and the cap it ended with.
/// </summary>
public sealed class NodeAssetLargeTests : NodeAssetRouteRig
{
    private const long MiB = 1024 * 1024;
    private const long Mib64 = 64 * MiB;
    private const long GiB4 = 4L * 1024 * MiB;
    private const long KestrelDefaultCap = 30_000_000;

    private readonly List<IAsyncDisposable> _cleanup = [];
    private readonly ConcurrentBag<string> _secrets = [];

    public override async Task DisposeAsync()
    {
        foreach (var item in _cleanup) await item.DisposeAsync();
        await base.DisposeAsync();
        // R9 F-4: no RedCompute line names a file, its SHA-256 or its block-list root.
        foreach (var secret in _secrets)
            Assert.DoesNotContain(_rcLog, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    // ================================================================= the rig

    private string NewId(string extension = ".mp4")
    {
        var id = Guid.NewGuid().ToString("N") + extension;
        _secrets.Add(id);
        _secrets.Add(Path.GetFileNameWithoutExtension(id));
        return id;
    }

    private SyntheticAsset Asset(long size)
    {
        var asset = SyntheticAsset.Of(size);
        _secrets.Add(asset.Sha256);
        _secrets.Add(asset.Root);
        return asset;
    }

    private static string LargeQuery(SyntheticAsset asset, string id, string nodeId, long generation = 1, long? size = null)
        => "?" + string.Join('&', new (string, string)[]
        {
            ("assetId", id), ("nodeId", nodeId), ("generation", generation.ToString()), ("size", (size ?? asset.Size).ToString()),
            ("sha256", asset.Sha256), ("operationId", "asset-write-" + Guid.NewGuid().ToString("N")),
            ("blockSize", AssetBlocks.BlockSize.ToString()), ("blockListRoot", asset.Root),
        }.Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2)));

    private async Task<KernelHost> HostAsync(NodeAssetStoreRoutes routes)
    {
        var host = await KernelHost.StartAsync(routes, RedLeafService(_jwt));
        _cleanup.Add(host);
        return host;
    }

    private NodeAssetStoreRoutes LargeRoutes(NodeAssetSpoolRoom? room = null, TimeSpan? idle = null, TimeSpan? finishingFixed = null,
        double? finishingRate = null, NodeAssetStorage? storage = null)
    {
        var routes = new NodeAssetStoreRoutes(_registry, _hub, storage ?? _storage, Spool, line => _rcLog.Enqueue(line))
        {
            Idle = idle ?? NodeAssetStoreRoutes.DefaultIdle,
            FinishingFixed = finishingFixed ?? NodeAssetStoreRoutes.DefaultFinishingFixed,
            FinishingRate = finishingRate ?? NodeAssetStoreRoutes.DefaultFinishingRate,
            SpoolRoom = room ?? AmpleRoom(),
        };
        return routes;
    }

    /// <summary>A volume of 100 GiB (floor 2 GiB) with exactly <paramref name="free"/> bytes free.</summary>
    private NodeAssetSpoolRoom Room(long free) => new(Spool, _ => new SpoolVolume(free, 100L * 1024 * MiB));

    private static long Need(SyntheticAsset asset) => asset.Size + asset.List.LongLength + NodeAssetSpoolRoom.FloorFor(100L * 1024 * MiB);

    private static int Slots(NodeAssetStoreRoutes routes, string field = "_slots")
    {
        var slots = (Dictionary<string, int>)typeof(NodeAssetStoreRoutes).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(routes)!;
        lock (slots) return slots.Values.Sum();
    }

    /// <summary>The node's own test hook (internal to Leaf Node, set by reflection as the range tests do).</summary>
    private void BeforePublish(Func<CancellationToken, Task> hook)
        => typeof(AssetStoreHost).GetProperty("BeforePublish", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_assets, hook);

    private void AssertNothingStoredFor(string id)
    {
        Assert.False(_store.Load(_node).Assets.ContainsKey(id));
        Assert.DoesNotContain(Directory.GetFiles(FilesFolder), path => Path.GetFileName(path).Contains(id, StringComparison.OrdinalIgnoreCase));
    }

    private void AssertReleased(NodeAssetStoreRoutes routes)
    {
        Assert.Equal(0, routes.SpoolRoom.Held);
        Assert.Equal(0, routes.SpoolRoom.Outstanding);
        Assert.Equal(0, Slots(routes));
        AssertSpoolEmpty();
    }

    /// <summary>A refusal that came before the body: typed, the body never read, the cap never raised, nothing opened.</summary>
    private static void AssertRefusedUnread(KernelAnswer answer, int status, string code)
    {
        Assert.True(answer.Status == status && answer.Error == code, $"expected {status} {code}, got {answer.Status} {answer.Error}");
        Assert.False(answer.Probe.BodyRead, "the route read the body");
        Assert.Equal(KestrelDefaultCap, answer.Probe.Cap);
        Assert.NotEqual("application/octet-stream", answer.ContentType);
        Assert.True(answer.Body.Length < 1024);
    }

    // ================================================================= 1. through Kestrel, by size (U1, A1)

    /// <summary>
    /// Writes over Kestrel's default body cap of 30,000,000 bytes succeed, up to and over 64 MiB on an M5 node. Fail-first:
    /// on the base commit the 30,000,001-byte write reads past Kestrel's default cap and answers 400 body_mismatch.
    /// </summary>
    [Theory]
    [InlineData(30_000_000L)]
    [InlineData(30_000_001L)]
    [InlineData(Mib64)]
    [InlineData(Mib64 + 1)]
    public async Task A_write_through_Kestrel_over_its_default_body_cap_is_stored(long size)
    {
        await LinkAsync();
        var routes = LargeRoutes();
        var host = await HostAsync(routes);
        var asset = Asset(size);
        var id = NewId();

        var answer = await host.WriteAsync(LargeQuery(asset, id, _node), new SyntheticWriteContent(asset));

        Assert.True(answer.Status == 200, $"{answer.Status} {answer.Error}: {Encoding.UTF8.GetString(answer.Body)}");
        var json = JsonNode.Parse(answer.Body)!;
        Assert.Equal(size, json["bytes"]!.GetValue<long>());
        Assert.Equal(asset.Sha256, json["sha256"]!.GetValue<string>());
        Assert.Equal(asset.Root, json["blockListRoot"]!.GetValue<string>());
        Assert.True(answer.Probe.BodyRead);
        Assert.Equal(asset.BodyLength, answer.Probe.Cap); // exactly this body, nothing more
        var stored = _store.Load(_node).Assets[id];
        Assert.Equal((size, asset.Sha256, asset.Root), (stored.Size, stored.Sha256, stored.BlockListRoot));
        await using (var file = File.OpenRead(Path.Combine(FilesFolder, id)))
            Assert.Equal(asset.Sha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(file)));
        await AssertNodeSettledAsync();
        AssertReleased(routes);
    }

    // ================================================================= 2. boundaries: descriptor, grant, arithmetic (no bytes)

    [Fact]
    public void The_size_rules_per_operation_and_their_arithmetic_at_4_gib()
    {
        static IQueryCollection Write(long size) => new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["assetId"] = "a1b2.mp4", ["nodeId"] = RemoteId(1), ["generation"] = "1", ["size"] = size.ToString(),
            ["sha256"] = new string('a', 64), ["operationId"] = "op-1", ["blockSize"] = "1048576", ["blockListRoot"] = new string('b', 64),
        });
        static ReadOnlyMemory<byte> Read(long size) => Encoding.UTF8.GetBytes(new JsonObject
        {
            ["assetId"] = "a1b2.png", ["nodeId"] = RemoteId(1), ["generation"] = 1, ["size"] = size, ["sha256"] = new string('a', 64),
            ["operationId"] = "op-1",
        }.ToJsonString());
        static bool Range(long size, long first)
        {
            var body = NodeAssetRangeRouteTests.RangeBody("a1b2.mp4", RemoteId(1), 1, [], first, 1, hashes: [new string('a', 64)],
                root: new string('b', 64), size: size, sha: new string('c', 64));
            return NodeAssetRangeDescriptor.TryParse(Encoding.UTF8.GetBytes(body), out _, out _);
        }

        // Write: 1 byte to 4 GiB inclusive.
        foreach (var size in new[] { 1L, Mib64, Mib64 + 1, GiB4 - 1, GiB4 })
            Assert.True(NodeAssetDescriptor.FromQuery(Write(size), out var problem) is not null, $"{size}: {problem}");
        foreach (var size in new[] { 0L, GiB4 + 1 })
            Assert.Null(NodeAssetDescriptor.FromQuery(Write(size), out _));
        // Whole read: 1 byte to 64 MiB inclusive (a larger file is read in ranges).
        Assert.NotNull(NodeAssetDescriptor.Parse(Read(Mib64), out _));
        Assert.Null(NodeAssetDescriptor.Parse(Read(Mib64 + 1), out var readProblem));
        Assert.Contains(Mib64.ToString(), readProblem);
        // Range: a file of 4 GiB - 1 or 4 GiB, its last block; 4 GiB + 1 is refused.
        Assert.True(Range(GiB4 - 1, 4095));
        Assert.True(Range(GiB4, 4095));
        Assert.False(Range(GiB4, 4096));
        Assert.False(Range(GiB4 + 1, 4096));
        Assert.False(Range(GiB4 + 1, 0));

        // The arithmetic, in long: 4096 blocks, a 131,072-byte list, a 4,295,098,368-byte body; 4 GiB + 1 is 4097 blocks.
        Assert.Equal(4096, AssetBlocks.Count(GiB4));
        Assert.Equal(4097, AssetBlocks.Count(GiB4 + 1));
        Assert.Equal(131_072, AssetBlocks.ListBytes(GiB4));
        Assert.Equal(4_295_098_368L, AssetBlocks.ListBytes(GiB4) + GiB4);
        var last = NodeAssetRangeRouteTests.RangeBody("a1b2.mp4", RemoteId(1), 1, [], 4095, 1, hashes: [new string('a', 64)],
            root: new string('b', 64), size: GiB4 - 1, sha: new string('c', 64));
        Assert.True(NodeAssetRangeDescriptor.TryParse(Encoding.UTF8.GetBytes(last), out var range, out _));
        Assert.Equal(MiB - 1, range!.Bytes);

        // The bounds at 4 GiB: the budget (30 s + 1 s per started MiB) and the finishing bound (10 s + size at 32 MiB/s).
        var routes = new NodeAssetStoreRoutes(_registry, _hub, _storage, Spool, _ => { });
        Assert.Equal(TimeSpan.FromSeconds(10 + 128), routes.FinishingFor(GiB4));
        Assert.Equal(NodeAssetStoreRoutes.DefaultIdle, routes.FinishingFor(1)); // never under the idle bound
        Assert.Equal(TimeSpan.FromSeconds(30 + 4096), NodeAssetStoreRoutes.DefaultBudget + NodeAssetStoreRoutes.DefaultPerMiB * ((GiB4 + MiB - 1) / MiB));
    }

    [Fact]
    public async Task A_write_over_4_gib_or_without_a_length_is_refused_before_its_body()
    {
        await LinkAsync();
        var routes = LargeRoutes();
        var host = await HostAsync(routes);
        var asset = Asset(3 * MiB + 5);
        var id = NewId();

        // 4 GiB + 1: invalid_descriptor, the declared body never read and Kestrel's cap untouched.
        var over = await host.WriteAsync(LargeQuery(asset, id, _node, size: GiB4 + 1),
            new SyntheticWriteContent(asset, declaredLength: AssetBlocks.ListBytes(GiB4 + 1) + GiB4 + 1), expectContinue: true);
        AssertRefusedUnread(over, 400, "invalid_descriptor");

        // No Content-Length (chunked): body_mismatch, unread.
        var chunked = await host.WriteAsync(LargeQuery(asset, id, _node), new SyntheticWriteContent(asset), expectContinue: true, chunked: true);
        AssertRefusedUnread(chunked, 400, "body_mismatch");

        Assert.Empty(AssetAudit());
        AssertNothingStoredFor(id);
        AssertReleased(routes);
    }

    // ================================================================= 3. one real 4 GiB transfer (M6 runs it; opt-in here)

    /// <summary>
    /// One whole 4 GiB write through Kestrel, RedCompute's spool and the node (8 GiB of disk), then the file's last block as
    /// a range, then a range of a 4 GiB + 1 file refused. Opt-in (<c>REDCOMPUTE_LARGE_MEDIA_TESTS=1</c>): the coordinator's
    /// decision keeps multi-GiB disk transfers out of the default release gate; M6 runs them on the VPS lab.
    /// </summary>
    [LargeMediaFact]
    [Trait("Size", "Large")]
    public async Task One_4_gib_file_is_written_and_its_last_block_read_as_a_range()
    {
        _store.Enable(_node, 5L * 1024 * MiB);
        await LinkAsync();
        var routes = new NodeAssetStoreRoutes(_registry, _hub, _storage, Spool, line => _rcLog.Enqueue(line));
        var host = await HostAsync(routes);
        var asset = Asset(GiB4);
        var id = NewId();

        var write = await host.WriteAsync(LargeQuery(asset, id, _node), new SyntheticWriteContent(asset));
        Assert.True(write.Status == 200, $"{write.Status} {write.Error}");
        Assert.Equal(GiB4, _store.Load(_node).Assets[id].Size);
        Assert.Equal(asset.BodyLength, write.Probe.Cap);

        var body = NodeAssetRangeRouteTests.RangeBody(id, _node, 1, [], 4095, 1, hashes: [asset.BlockSha256(4095)], root: asset.Root,
            size: GiB4, sha: asset.Sha256);
        var range = await host.PostJsonAsync(NodeAssetStoreRoutes.RangeRoute, body);
        Assert.True(range.Status == 200, $"{range.Status} {range.Error}");
        Assert.Equal(MiB, range.Body.Length);
        Assert.Equal(asset.BlockSha256(4095), Convert.ToHexStringLower(SHA256.HashData(range.Body)));

        var over = NodeAssetRangeRouteTests.RangeBody(id, _node, 1, [], 4096, 1, hashes: [new string('a', 64)], root: asset.Root,
            size: GiB4 + 1, sha: asset.Sha256);
        var refused = await host.PostJsonAsync(NodeAssetStoreRoutes.RangeRoute, over);
        Assert.Equal((400, AssetErrors.BadRequest), (refused.Status, refused.Error));
        await AssertNodeSettledAsync();
        AssertSpoolEmpty();
    }

    // ================================================================= 4. a node from before M5 (range, no large)

    [Fact]
    public async Task A_node_without_the_large_feature_gets_64_mib_and_a_typed_refusal_above_before_any_slot_or_byte()
    {
        await LinkAsync(features: [.. AgentIdentity.Features, LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1]);
        var routes = LargeRoutes();
        var host = await HostAsync(routes);
        var node = Assert.Single((await host.GetJsonAsync(NodeAssetStoreRoutes.NodesRoute))!["nodes"]!.AsArray())!;
        Assert.True(node["assetRange"]!.GetValue<bool>());
        Assert.False(node["assetLarge"]!.GetValue<bool>());

        // 64 MiB + 1: 409 before a slot, a reservation, the cap or a byte; nothing reaches the node.
        var large = Asset(Mib64 + 1);
        var largeId = NewId();
        var refused = await host.WriteAsync(LargeQuery(large, largeId, _node), new SyntheticWriteContent(large), expectContinue: true);
        AssertRefusedUnread(refused, 409, "feature_not_negotiated");
        Assert.Contains(LinkFeatures.AssetStoreLargeV1, refused.Message);
        Assert.Empty(AssetAudit());
        Assert.Equal(0, _hub.Server.FindSession(_node)!.OpenChannelCount);
        AssertReleased(routes);

        // A range of such a file: the same 409, before a range slot.
        var rangeBody = NodeAssetRangeRouteTests.RangeBody(largeId, _node, 1, [], 64, 1, hashes: [large.BlockSha256(64)], root: large.Root,
            size: large.Size, sha: large.Sha256);
        var range = await host.PostJsonAsync(NodeAssetStoreRoutes.RangeRoute, rangeBody);
        Assert.Equal((409, "feature_not_negotiated"), (range.Status, range.Error));
        Assert.Equal(0, Slots(routes, "_rangeSlots"));
        Assert.Empty(AssetAudit());

        // Exactly 64 MiB still goes, whole, on the old node (its grant is within its compiled cap).
        var small = Asset(Mib64);
        var smallId = NewId();
        var written = await host.WriteAsync(LargeQuery(small, smallId, _node), new SyntheticWriteContent(small));
        Assert.True(written.Status == 200, $"{written.Status} {written.Error}");
        Assert.Equal(Mib64, _store.Load(_node).Assets[smallId].Size);
        AssertNothingStoredFor(largeId);
        await AssertNodeSettledAsync();
        AssertReleased(routes);
    }

    // ================================================================= 5. the large feature follows the switch

    [Fact]
    public async Task The_large_feature_is_offered_exactly_while_node_storage_is_armed()
    {
        await LinkAsync();
        var routes = LargeRoutes();
        var host = await HostAsync(routes);
        var first = _hub.Server.FindSession(_node)!;
        Assert.True(first.HasFeature(LinkFeatures.AssetStoreLargeV1));
        Assert.True(Assert.Single((await host.GetJsonAsync(NodeAssetStoreRoutes.NodesRoute))!["nodes"]!.AsArray())!["assetLarge"]!.GetValue<bool>());

        Assert.Equal(200, (await PutStorageAsync(routes, """{"enabled":false,"leafInstallId":null}""")).Status);
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true } s && s.LinkSessionId != first.LinkSessionId
                              && s.ControllerKeyId is not null, "the renegotiated link");
        var second = _hub.Server.FindSession(_node)!;
        Assert.False(second.HasFeature(LinkFeatures.AssetStoreLargeV1));
        Assert.False(Assert.Single((await host.GetJsonAsync(NodeAssetStoreRoutes.NodesRoute))!["nodes"]!.AsArray())!["assetLarge"]!.GetValue<bool>());
        var asset = Asset(2 * MiB);
        AssertRefusedUnread(await host.WriteAsync(LargeQuery(asset, NewId(), _node), new SyntheticWriteContent(asset), expectContinue: true),
            403, "asset_storage_off");

        Assert.Equal(200, (await PutStorageAsync(routes, $$"""{"enabled":true,"leafInstallId":"{{LeafInstallId}}"}""")).Status);
        await WaitAsync(() => _hub.Server.FindSession(_node) is { IsAttached: true } s && s.LinkSessionId != second.LinkSessionId
                              && s.ControllerKeyId is not null && _registry.Find(_node)?.Status == NodeStatus.Online, "the link again");
        Assert.True(_hub.Server.FindSession(_node)!.HasFeature(LinkFeatures.AssetStoreLargeV1));
        Assert.True(Assert.Single((await host.GetJsonAsync(NodeAssetStoreRoutes.NodesRoute))!["nodes"]!.AsArray())!["assetLarge"]!.GetValue<bool>());
    }

    // ================================================================= 6. the spool's room

    [Fact]
    public async Task A_write_the_spool_volume_has_no_room_for_is_refused_507_unread_and_one_that_fits_goes()
    {
        await LinkAsync();
        var asset = Asset(2 * MiB + 9);

        var shortRoutes = LargeRoutes(room: Room(Need(asset) - 1));
        var shortHost = await HostAsync(shortRoutes);
        var id = NewId();
        var refused = await shortHost.WriteAsync(LargeQuery(asset, id, _node), new SyntheticWriteContent(asset), expectContinue: true);
        AssertRefusedUnread(refused, 507, "compute_spool_full");
        Assert.Empty(AssetAudit());
        AssertNothingStoredFor(id);
        AssertReleased(shortRoutes);

        var exactRoutes = LargeRoutes(room: Room(Need(asset)));
        var exactHost = await HostAsync(exactRoutes);
        var written = await exactHost.WriteAsync(LargeQuery(asset, id, _node), new SyntheticWriteContent(asset));
        Assert.True(written.Status == 200, $"{written.Status} {written.Error}");
        await AssertNodeSettledAsync();
        AssertReleased(exactRoutes);
    }

    [Fact]
    public async Task Two_writes_the_spool_cannot_hold_together_the_second_is_refused_until_the_first_ends()
    {
        await LinkAsync();
        var a = Asset(2 * MiB + 9);
        var b = Asset(3 * MiB + 1);
        // Room for either alone, not both.
        var routes = LargeRoutes(room: Room(NodeAssetSpoolRoom.FloorFor(100L * 1024 * MiB) + a.BodyLength + b.BodyLength - 1));
        var host = await HostAsync(routes);

        // A is held after its list and a few bytes: it has reserved everything and written nothing to the spool yet.
        var heldContent = new SyntheticWriteContent(a, holdAt: a.List.Length + 1000);
        var aId = NewId();
        var first = host.WriteAsync(LargeQuery(a, aId, _node), heldContent);
        await heldContent.Held.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitAsync(() => routes.SpoolRoom.Held == 1, "the first write's reservation");

        var bId = NewId();
        var second = await host.WriteAsync(LargeQuery(b, bId, _node), new SyntheticWriteContent(b), expectContinue: true);
        AssertRefusedUnread(second, 507, "compute_spool_full");

        heldContent.Release();
        var done = await first;
        Assert.True(done.Status == 200, $"{done.Status} {done.Error}");
        await AssertNodeSettledAsync();
        AssertReleased(routes);

        var again = await host.WriteAsync(LargeQuery(b, bId, _node), new SyntheticWriteContent(b));
        Assert.True(again.Status == 200, $"{again.Status} {again.Error}");
        await AssertNodeSettledAsync();
        AssertReleased(routes);
    }

    [Fact]
    public void The_room_reserves_against_free_space_less_what_others_have_not_written_and_releases_once()
    {
        var total = 100L * 1024 * MiB;
        var floor = NodeAssetSpoolRoom.FloorFor(total);
        Assert.Equal(2L * total / 100, floor);
        Assert.Equal(NodeAssetSpoolRoom.MinimumFloorBytes, NodeAssetSpoolRoom.FloorFor(10L * 1024 * MiB)); // 2% of 10 GiB < 1 GiB
        var need = GiB4 + AssetBlocks.ListBytes(GiB4);

        Assert.Null(new NodeAssetSpoolRoom(Spool, _ => new SpoolVolume(floor + need - 1, total)).TryReserve(need, out var problem));
        Assert.Contains(need.ToString(), problem);
        var room = new NodeAssetSpoolRoom(Spool, _ => new SpoolVolume(floor + need + need / 2, total));
        using (var first = room.TryReserve(need, out problem))
        {
            Assert.NotNull(first);
            Assert.Equal(need, room.Outstanding);
            Assert.Null(room.TryReserve(need, out _));      // both 4 GiB at once: no
            first!.Wrote(need / 2);                         // half of it is on the disk now (the volume would say so)
            Assert.Equal(need - need / 2, room.Outstanding);
            first.Dispose();
            first.Dispose();                                // once
            Assert.Equal(0, room.Held);
        }
        Assert.NotNull(room.TryReserve(need, out _));

        // A volume it cannot measure refuses, never guesses.
        Assert.Null(new NodeAssetSpoolRoom(Spool, _ => null).TryReserve(1, out problem));
        Assert.Null(new NodeAssetSpoolRoom(Spool, _ => throw new IOException("gone")).TryReserve(1, out problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void The_room_measures_the_spool_directory_itself_never_its_drive_or_a_prefix()
    {
        var asked = new ConcurrentQueue<string>();
        var nested = Path.Combine(Spool, "a", "..", "deeper");
        var room = new NodeAssetSpoolRoom(nested, path =>
        {
            asked.Enqueue(path);
            return new SpoolVolume(1L << 40, 1L << 41);
        });
        using (room.TryReserve(1, out _)) { }
        Assert.Equal(Path.GetFullPath(nested), Assert.Single(asked)); // the directory, normalized, not Path.GetPathRoot of it
        Assert.NotEqual(Path.GetPathRoot(Path.GetFullPath(nested)), asked.Single());

        // The real measurement: the directory is created, and the figures are those of a filesystem with a size.
        var real = Path.Combine(Spool, "measured");
        var volume = NodeAssetSpoolRoom.Measure(real);
        Assert.True(Directory.Exists(real));
        Assert.NotNull(volume);
        Assert.True(volume!.TotalBytes > 0 && volume.FreeBytes >= 0 && volume.FreeBytes <= volume.TotalBytes, $"{volume}");

        // One room per spool folder in the process, however the path is spelled.
        Assert.Same(NodeAssetSpoolRoom.For(Spool), NodeAssetSpoolRoom.For(Path.Combine(Spool, "x", "..")));
    }

    /// <summary>
    /// The filesystem of the directory itself, links followed: <c>/proc</c> reports no size, so a spool there, or reached
    /// through a link to it, measures null and the room refuses. Matching mount points by path prefix would have answered
    /// with the figures of <c>/</c> or of the link's own folder.
    /// </summary>
    [NonWindowsFact("statvfs of a pseudo filesystem and a symbolic link to it")]
    public void Off_windows_the_room_measures_the_target_filesystem_and_refuses_one_without_a_size()
    {
        Assert.Null(NodeAssetSpoolRoom.Measure("/proc"));
        Directory.CreateDirectory(Spool);
        var link = Path.Combine(Spool, "to-proc");
        Directory.CreateSymbolicLink(link, "/proc");
        Assert.Null(NodeAssetSpoolRoom.Measure(link));
        Assert.Null(new NodeAssetSpoolRoom(link).TryReserve(1, out var problem));
        Assert.Contains("could not measure", problem);
        Assert.NotNull(NodeAssetSpoolRoom.Measure(Spool)); // the link's own folder does have a size
    }

    [Fact]
    public async Task Concurrent_reservations_never_promise_more_than_the_volume_has()
    {
        var total = 100L * 1024 * MiB;
        var room = new NodeAssetSpoolRoom(Spool, _ => new SpoolVolume(NodeAssetSpoolRoom.FloorFor(total) + 10 * GiB4 + 7, total));
        var granted = new ConcurrentBag<NodeAssetSpoolRoom.Reservation>();
        await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
        {
            if (room.TryReserve(GiB4, out _) is { } reservation) granted.Add(reservation);
        })));
        Assert.Equal(10, granted.Count);
        foreach (var reservation in granted) reservation.Dispose();
        Assert.Equal(0, room.Held);
    }

    // ================================================================= 8. the finishing bound after the last byte

    [Fact]
    public async Task A_node_that_takes_longer_than_the_idle_bound_to_publish_still_answers_within_the_finishing_bound()
    {
        await LinkAsync();
        var idle = TimeSpan.FromSeconds(3); // comfortably above any gap between two chunks under load
        var routes = LargeRoutes(idle: idle, finishingFixed: TimeSpan.FromSeconds(20));
        var host = await HostAsync(routes);
        BeforePublish(ct => Task.Delay(idle + TimeSpan.FromSeconds(3), ct));
        var asset = Asset(2 * MiB + 3);
        var id = NewId();

        var answer = await host.WriteAsync(LargeQuery(asset, id, _node), new SyntheticWriteContent(asset));

        Assert.True(answer.Status == 200, $"{answer.Status} {answer.Error}");
        Assert.Equal(asset.Size, _store.Load(_node).Assets[id].Size);
        await AssertNodeSettledAsync();
        AssertReleased(routes);
    }

    /// <summary>The mutant's behaviour, configured: with the finishing bound no longer than the idle bound, the same node times out.</summary>
    [Fact]
    public async Task Without_a_finishing_bound_the_same_node_times_out_and_keeps_nothing()
    {
        await LinkAsync();
        var idle = TimeSpan.FromSeconds(3); // comfortably above any gap between two chunks under load
        var routes = LargeRoutes(idle: idle, finishingFixed: TimeSpan.Zero, finishingRate: double.PositiveInfinity);
        var host = await HostAsync(routes);
        BeforePublish(ct => Task.Delay(idle + TimeSpan.FromSeconds(3), ct));
        var asset = Asset(2 * MiB + 3);
        var id = NewId();

        var answer = await host.WriteAsync(LargeQuery(asset, id, _node), new SyntheticWriteContent(asset));

        Assert.Equal((504, "asset_transfer_idle_timeout"), (answer.Status, answer.Error));
        Assert.Contains("did not finish", answer.Message);
        await AssertNodeSettledAsync();
        await WaitForAuditAsync(outcome => outcome.StartsWith("reset:", StringComparison.Ordinal));
        AssertNothingStoredFor(id);
        Assert.Empty(Directory.GetFiles(FilesFolder, "*.tmp"));
        AssertReleased(routes);
    }

    // ================================================================= 9. cancel: everything is released

    [Fact]
    public async Task The_kernel_abandoning_a_write_mid_body_releases_the_room_and_the_slot_and_opens_nothing()
    {
        await LinkAsync();
        var routes = LargeRoutes();
        var host = await HostAsync(routes);
        var asset = Asset(5 * MiB + 1);
        var content = new SyntheticWriteContent(asset, holdAt: asset.List.Length + 2 * MiB);
        using var abort = new CancellationTokenSource();
        var id = NewId();

        var request = host.WriteAsync(LargeQuery(asset, id, _node), content, ct: abort.Token);
        await content.Held.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitAsync(() => routes.SpoolRoom.Held == 1 && Directory.GetFiles(Spool, "*.part").Length == 1, "the spooled part");
        // Partly spooled: the two verified blocks are on the disk, so only the rest is still counted against the volume.
        await WaitAsync(() => routes.SpoolRoom.Outstanding == asset.BodyLength - 2 * MiB, "the two spooled blocks to be counted as written");
        abort.Cancel();
        content.Fail();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        await WaitAsync(() => routes.SpoolRoom.Held == 0 && Slots(routes) == 0, "the room and the slot to be released");
        await WaitAsync(() => Directory.GetFiles(Spool, "*.part").Length == 0, "the spool file to go");
        Assert.Empty(AssetAudit()); // the body never completed: no channel was opened
        AssertNothingStoredFor(id);
        AssertReleased(routes);
    }

    [Fact]
    public async Task The_kernel_abandoning_a_write_while_it_goes_to_the_node_resets_the_channel_and_releases_everything()
    {
        await LinkAsync();
        var routes = LargeRoutes();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        routes.AfterChunk = async (moved, ct) =>
        {
            if (moved < 2 * MiB) return;
            sent.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        var host = await HostAsync(routes);
        var asset = Asset(5 * MiB + 1);
        using var abort = new CancellationTokenSource();
        var id = NewId();

        var request = host.WriteAsync(LargeQuery(asset, id, _node), new SyntheticWriteContent(asset), ct: abort.Token);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitAsync(() => Directory.GetFiles(FilesFolder, "*.tmp").Length == 1, "the node's temporary file");
        abort.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        await AssertNodeSettledAsync();
        var line = await WaitForAuditAsync(outcome => outcome.StartsWith("reset:", StringComparison.Ordinal));
        Assert.Equal(AssetGrant.WriteVerb, line["name"]!.GetValue<string>());
        AssertNothingStoredFor(id);
        Assert.Empty(Directory.GetFiles(FilesFolder, "*.tmp"));
        await WaitAsync(() => routes.SpoolRoom.Held == 0 && Slots(routes) == 0, "the room and the slot to be released");
        AssertReleased(routes);
        Assert.Contains(_rcLog, l => l.EndsWith(": client_aborted", StringComparison.Ordinal));
    }

    // ================================================================= the host

    private sealed record Probe(string Path, bool BodyRead, long? Cap);

    private sealed record KernelAnswer(int Status, string? ContentType, byte[] Body, Probe Probe)
    {
        public JsonNode? Json => Body.Length > 0 && Body[0] == (byte)'{' ? JsonNode.Parse(Body) : null;
        public string? Error => Json?["error"]?.GetValue<string>();
        public string Message => Json?["message"]?.GetValue<string>() ?? "";
    }

    /// <summary>
    /// The routes on Kestrel over loopback with Kestrel's defaults (its 30,000,000-byte body cap included), every request
    /// as the kernel's service identity; per request, once the route returned: whether its body was read (the cap feature
    /// is read-only from the first read) and the cap it ended with.
    /// </summary>
    private sealed class KernelHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Uri _base;
        private readonly ConcurrentDictionary<string, Probe> _probes = new(StringComparer.Ordinal);

        private KernelHost(WebApplication app, Uri @base)
        {
            _app = app;
            _base = @base;
            Client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                Expect100ContinueTimeout = TimeSpan.FromSeconds(60), // a refusal never gets the body
            })
            { Timeout = Timeout.InfiniteTimeSpan };
        }

        public HttpClient Client { get; }

        public static async Task<KernelHost> StartAsync(NodeAssetStoreRoutes routes, ClaimsPrincipal kernel)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            KernelHost? self = null;
            app.Use(async (context, next) =>
            {
                context.User = kernel;
                var key = context.Request.Headers["X-Test-Request"].ToString();
                try
                {
                    await next(context);
                }
                finally
                {
                    var cap = context.Features.Get<IHttpMaxRequestBodySizeFeature>()!;
                    self!._probes[key] = new Probe(context.Request.Path, cap.IsReadOnly, cap.MaxRequestBodySize);
                }
            });
            NodeAssetStoreRoutes.Map(app, routes);
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return self = new KernelHost(app, new Uri(address));
        }

        public Task<KernelAnswer> WriteAsync(string query, SyntheticWriteContent content, bool expectContinue = false, bool chunked = false,
            CancellationToken ct = default)
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, NodeAssetStoreRoutes.WriteRoute + query)) { Content = content };
            if (expectContinue) request.Headers.ExpectContinue = true;
            if (chunked)
            {
                request.Headers.TransferEncodingChunked = true;
                content.Headers.ContentLength = null;
            }
            return SendAsync(request, ct, content);
        }

        public Task<KernelAnswer> PostJsonAsync(string route, string json, CancellationToken ct = default)
            => SendAsync(new HttpRequestMessage(HttpMethod.Post, new Uri(_base, route))
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            }, ct);

        public async Task<JsonNode?> GetJsonAsync(string route)
            => (await SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(_base, route)), CancellationToken.None)).Json;

        private async Task<KernelAnswer> SendAsync(HttpRequestMessage request, CancellationToken ct, SyntheticWriteContent? content = null)
        {
            var key = Guid.NewGuid().ToString("N");
            request.Headers.Add("X-Test-Request", key);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
                var body = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                await WaitAsync(() => _probes.ContainsKey(key), "the route to return");
                return new KernelAnswer((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, body, _probes[key]);
            }
            finally
            {
                content?.Fail(); // a body the route never took is never sent
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}

/// <summary>Skipped unless REDCOMPUTE_LARGE_MEDIA_TESTS=1: a real multi-GiB transfer through the spool and a node store (about 8 GiB of disk).</summary>
public sealed class LargeMediaFactAttribute : FactAttribute
{
    public LargeMediaFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("REDCOMPUTE_LARGE_MEDIA_TESTS") != "1")
            Skip = "Set REDCOMPUTE_LARGE_MEDIA_TESTS=1 to run the 4 GiB transfer (about 8 GiB of disk); M6 runs it on the VPS lab";
    }
}
