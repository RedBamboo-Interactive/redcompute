using System.Reflection;
using RedCompute.Node.Assets;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Noise;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// Leaf Node's side of S8 large media M5: <c>asset.store.large.v1</c> is listed exactly while the store is on (beside the
/// store and range features); on a link that did not negotiate it, a write or range grant over 64 MiB is refused at OPEN
/// like an un-negotiated operation, before anything is checked or spent; with it, write and range grants go to 4 GiB
/// inclusive while a whole read stays at 64 MiB (a signed grant past either is <c>asset_grant_invalid</c>); and the quota,
/// the volume floor and the bytes of writes in flight are counted at 4 GiB sizes without any 4 GiB of data.
/// </summary>
public sealed class AssetStoreLargeTests : AssetStoreRig
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;
    private const long Mib64 = 64 * MiB;
    private const long GiB4 = 4 * GiB;

    /// <summary>A block list of <paramref name="size"/> (any hashes) and its root: what a write's OPEN and first bytes carry.</summary>
    private static (byte[] List, string Root) ListOf(long size)
    {
        var list = new byte[AssetBlocks.ListBytes(size)];
        for (var i = 0; i < list.Length; i++) list[i] = (byte)(i * 7);
        return (list, AssetBlocks.Root(AssetBlocks.BlockSize, size, list));
    }

    /// <summary>A grant past the per-verb cap that <see cref="AssetGrant.Issue"/> would refuse to sign, signed anyway.</summary>
    private AssetGrant SignedAnyway(AssetGrant grant, long size)
    {
        var forged = grant with { Size = size };
        return forged with { Signature = NodeLinkKeyInfo.Base64Url(_controller.SignControllerGrant(forged.SigningBytes(AssetGrant.Domain))) };
    }

    /// <summary>The agent's store measures a volume of <paramref name="free"/> of <paramref name="total"/> bytes (its own test hook).</summary>
    private void Volume(long free, long total)
        => typeof(AssetStore).GetProperty("VolumeOverride", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Agent.AssetStore, (Func<string, (long Free, long Total)>)(_ => (free, total)));

    /// <summary>A source that yields nothing until cancelled: a write held after its block list, its bytes reserved on the node.</summary>
    private sealed class HeldSource : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Opens a write of <paramref name="size"/> bytes for <paramref name="id"/> and holds it after its list: its bytes are reserved.</summary>
    private async Task<(Task Write, CancellationTokenSource Stop)> HoldWriteAsync(LinkSession session, string id, long size)
    {
        var (list, root) = ListOf(size);
        var asset = new Asset(id, 1, [1, 2, 3]);
        var grant = Grant(session, asset, AssetGrant.WriteVerb, size: size, blockListRoot: root);
        var stop = new CancellationTokenSource();
        var write = AssetStoreClient.WriteAsync(session, Open(grant), list, new HeldSource(), stop.Token);
        await Wait.UntilAsync(() => File.Exists(Path.Combine(FilesFolder, AssetStoreHost.TemporaryName(id, 1))) || write.IsCompleted,
            "the held write's temporary file");
        Assert.False(write.IsCompleted, write.Exception?.InnerException?.Message);
        return (write, stop);
    }

    // ================================================================= the feature

    [Fact]
    public async Task The_large_feature_is_listed_exactly_while_the_store_is_on()
    {
        Assert.Equal(AgentIdentity.Features, AgentIdentity.FeaturesFor(false));
        Assert.Contains(LinkFeatures.AssetStoreLargeV1, AgentIdentity.FeaturesFor(true));
        Assert.DoesNotContain(LinkFeatures.AssetStoreLargeV1, AgentIdentity.Features);

        var session = await StartAsync();
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreLargeV1));
        EnableStore();
        var on = await RelinkAsync();
        Assert.True(on.HasFeature(LinkFeatures.AssetStoreV1) && on.HasFeature(LinkFeatures.AssetStoreRangeV1) && on.HasFeature(LinkFeatures.AssetStoreLargeV1));
        Store.Disable(NodeId);
        var off = await RelinkAsync();
        Assert.False(off.HasFeature(LinkFeatures.AssetStoreLargeV1));
    }

    [Fact]
    public void The_size_rule_needs_all_three_features_above_64_mib()
    {
        static Func<string, bool> Has(params string[] features) => features.Contains;
        Assert.True(LinkFeatures.AllowsAssetSize(Has(), Mib64));
        Assert.False(LinkFeatures.AllowsAssetSize(Has(LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1), Mib64 + 1));
        Assert.False(LinkFeatures.AllowsAssetSize(Has(LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreLargeV1), Mib64 + 1));
        Assert.False(LinkFeatures.AllowsAssetSize(Has(LinkFeatures.AssetStoreRangeV1, LinkFeatures.AssetStoreLargeV1), Mib64 + 1));
        Assert.True(LinkFeatures.AllowsAssetSize(Has(LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1, LinkFeatures.AssetStoreLargeV1), GiB4));
    }

    // ================================================================= a link without it (an RC from before M5)

    [Fact]
    public async Task On_a_link_without_the_large_feature_a_write_or_range_over_64_mib_is_refused_at_open_and_nothing_is_spent()
    {
        EnableStore();
        var stored = Seed();
        var session = await StartAsync(large: false);
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreRangeV1));
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreLargeV1));

        var (list, root) = ListOf(Mib64 + 1);
        var id = Guid.NewGuid().ToString("N") + ".mp4";
        var write = Grant(session, new Asset(id, 1, [1]), AssetGrant.WriteVerb, size: Mib64 + 1, blockListRoot: root, jti: "jti-large");
        var (result, code) = await WriteAsync(session, Open(write), [], list: list);
        Assert.Null(result);
        Assert.Equal(LinkErrorCodes.ClassNotSupported, code);
        AssertNothingStored(id);

        var range = Grant(session, new Asset(id, 1, [1]), AssetGrant.RangeVerb, size: Mib64 + 1, blockListRoot: root, firstBlock: 64, blockCount: 1);
        var refused = await Assert.ThrowsAsync<AssetException>(() => AssetStoreClient.RangeAsync(session, Open(range), [new string('a', 64)],
            (_, _, _) => ValueTask.CompletedTask, CancellationToken.None));
        Assert.Equal(LinkErrorCodes.ClassNotSupported, refused.Code);

        // Nothing was spent: the same jti opens a 64 MiB-or-less write on the same link, and no slot is held.
        Assert.Equal(0, Agent.Assets.ActiveOperations);
        Assert.Equal(0, Agent.Assets.ActiveRanges);
        var small = NewAsset(1_200_000, id: Guid.NewGuid().ToString("N") + ".png");
        Assert.Null((await WriteAsync(session, Open(Grant(session, small, AssetGrant.WriteVerb, jti: "jti-large")), small.Bytes)).Code);
        await IdleAsync();
        Assert.Equal(stored.Sha256, Store.Load(NodeId).Assets[stored.Id].Sha256);
    }

    // ================================================================= per-verb caps on a large link

    [Fact]
    public async Task On_a_large_link_a_signed_grant_past_its_verbs_cap_is_invalid()
    {
        EnableStore();
        var stored = Seed();
        var session = await StartAsync();
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreLargeV1));

        // A write of 4 GiB + 1: signed by the pinned key, still invalid.
        var (list, root) = ListOf(GiB4);
        var id = Guid.NewGuid().ToString("N") + ".mp4";
        var write = SignedAnyway(Grant(session, new Asset(id, 1, [1]), AssetGrant.WriteVerb, size: GiB4, blockListRoot: root), GiB4 + 1);
        var (_, code) = await WriteAsync(session, Open(write), [], list: list);
        Assert.Equal(AssetErrors.GrantInvalid, code);
        AssertNothingStored(id);

        // A whole read of 64 MiB + 1 (a larger file is read in ranges).
        var read = SignedAnyway(Grant(session, stored), Mib64 + 1);
        Assert.Equal(AssetErrors.GrantInvalid, (await ReadAsync(session, Open(read))).Code);

        // A range of a 4 GiB + 1 file.
        var range = SignedAnyway(Grant(session, stored, AssetGrant.RangeVerb, size: GiB4, blockListRoot: root, firstBlock: 4095, blockCount: 1), GiB4 + 1);
        var refused = await Assert.ThrowsAsync<AssetException>(() => AssetStoreClient.RangeAsync(session, Open(range), [new string('a', 64)],
            (_, _, _) => ValueTask.CompletedTask, CancellationToken.None));
        Assert.Equal(AssetErrors.GrantInvalid, refused.Code);
        await AuditLineAsync(AssetErrors.GrantInvalid, count: 3);
    }

    // ================================================================= the node's room at 4 GiB

    [Fact]
    public void The_quota_and_the_volume_floor_count_4_gib_writes_without_their_bytes()
    {
        var store = new AssetStore(_home.Paths) { VolumeOverride = _ => (Free: 100 * GiB, Total: 200 * GiB) };
        store.Enable(NodeId, GiB4);
        var state = store.Load(NodeId);
        // The quota, inclusive.
        Assert.Null(store.SpaceProblem(NodeId, state, GiB4, replacing: 0, pending: 0));
        Assert.NotNull(store.SpaceProblem(NodeId, state, GiB4 + 1, replacing: 0, pending: 0));
        Assert.NotNull(store.SpaceProblem(NodeId, state, GiB4, replacing: 0, pending: 1)); // a write in flight counts
        Assert.Null(store.SpaceProblem(NodeId, state, GiB4, replacing: GiB4, pending: 0)); // a replacement counts what it replaces

        // The 2% floor of a 100 GiB volume (2 GiB): 4 GiB fits with 6 GiB + 1 MiB free, not with 6 GiB - 1 MiB, nor beside
        // another 4 GiB in flight.
        var floor = new AssetStore(_home.Paths) { VolumeOverride = _ => (Free: 6 * GiB + MiB, Total: 100 * GiB) };
        floor.Enable(NodeId, 64 * GiB);
        var big = floor.Load(NodeId);
        Assert.Null(floor.SpaceProblem(NodeId, big, GiB4, replacing: 0, pending: 0));
        Assert.NotNull(floor.SpaceProblem(NodeId, big, GiB4 + 2 * MiB, replacing: 0, pending: 0));
        Assert.NotNull(floor.SpaceProblem(NodeId, big, GiB4, replacing: 0, pending: GiB4));
    }

    [Fact]
    public async Task Two_4_gib_writes_in_flight_that_cross_the_quota_the_second_is_refused_full_until_the_first_ends()
    {
        EnableStore(quota: 6 * GiB);
        var session = await StartAsync();
        Volume(free: 1L << 45, total: 1L << 46); // the volume is never the limit here: the quota is
        var first = Guid.NewGuid().ToString("N") + ".mp4";
        var second = Guid.NewGuid().ToString("N") + ".mp4";

        var (held, stop) = await HoldWriteAsync(session, first, GiB4);

        var (list, root) = ListOf(GiB4);
        var grant = Grant(session, new Asset(second, 1, [1]), AssetGrant.WriteVerb, size: GiB4, blockListRoot: root);
        var (_, code) = await WriteAsync(session, Open(grant), [], list: list);
        Assert.Equal(AssetErrors.StoreFull, code);
        AssertNothingStored(second);

        // The first is abandoned: its reservation goes with it, and the second's bytes are reserved now.
        stop.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => held);
        await IdleAsync();
        AssertNothingStored(first);
        var (again, stopAgain) = await HoldWriteAsync(session, second, GiB4);
        stopAgain.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => again);
        await IdleAsync();
        AssertNothingStored(second);
    }
}
