using RedCompute.Node.Assets;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// S8 large media M1, the node's side of the <c>range</c> operation over the real encrypted in-process link of
/// <see cref="AssetStoreRig"/>: the feature, the block list the write keeps beside <c>files/</c>, ranges served block by
/// block against that list, every refusal with zero bytes, the separate pool of four, cancel, priority and confinement.
/// </summary>
public sealed class AssetStoreRangeHostTests : AssetStoreRig
{
    // ================================================================= the feature

    [Fact]
    public async Task The_range_feature_is_listed_exactly_while_the_store_is_on()
    {
        Assert.Equal(AgentIdentity.Features, AgentIdentity.FeaturesFor(false));
        Assert.Equal([.. AgentIdentity.Features, LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1], AgentIdentity.FeaturesFor(true));

        var session = await StartAsync();
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreRangeV1));

        EnableStore();
        var on = await RelinkAsync();
        Assert.True(on.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.True(on.HasFeature(LinkFeatures.AssetStoreRangeV1));
        Store.Disable(NodeId);
        var off = await RelinkAsync();
        Assert.False(off.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.False(off.HasFeature(LinkFeatures.AssetStoreRangeV1));
    }

    [Fact]
    public async Task A_link_without_the_range_feature_refuses_a_range_with_zero_bytes()
    {
        var asset = Seed();
        var session = await StartAsync(range: false);
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreV1));
        Assert.False(session.HasFeature(LinkFeatures.AssetStoreRangeV1));

        var received = new Received();
        var refused = await Assert.ThrowsAsync<LinkChannelResetException>(() => session.OpenChannelAsync(
            new ChannelOpenRequest(ChannelClasses.Blob.Name, Priority: 2, Meta: Open(Grant(session, asset, AssetGrant.RangeVerb)).ToMeta()),
            received, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(LinkErrorCodes.ClassNotSupported, refused.Code);
        Assert.Equal(0, received.Bytes);
        Assert.Equal(0, Agent.Assets.ActiveOperations);

        // The refusal spent nothing: the same file still reads whole on that link.
        Assert.Equal(_png, (await ReadAsync(session, Open(Grant(session, asset)))).Bytes);
    }

    // ================================================================= the list the write keeps

    private string BlocksFolder => Store.BlocksFolder(NodeId);
    private string ListPath(string id) => Path.Combine(BlocksFolder, id);

    private void AssertListKept(Asset asset)
    {
        var list = File.ReadAllBytes(ListPath(asset.Id));
        Assert.Equal(AssetBlocks.HashList(asset.Bytes), list);
        var stored = Store.Load(NodeId).Assets[asset.Id];
        Assert.Equal(stored.BlockListRoot, AssetBlocks.Root(AssetBlocks.BlockSize, asset.Size, list));
    }

    [Fact]
    public async Task A_write_keeps_its_block_list_beside_files_and_a_delete_removes_it()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(3 * AssetBlocks.BlockSize + 5);

        Assert.Null((await WriteAsync(session, asset)).Code);
        AssertListKept(asset);
        Assert.Equal([AssetPath], Directory.GetFiles(FilesFolder));
        Assert.Equal([ListPath(asset.Id)], Directory.GetFiles(BlocksFolder));
        Assert.Equal(Store.Root(NodeId), Path.GetDirectoryName(BlocksFolder));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(BlocksFolder));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(ListPath(asset.Id)));
        }
        await IdleAsync();

        // A newer generation replaces the list.
        var newer = NewAsset(AssetBlocks.BlockSize + 1, seed: 12, generation: 2);
        Assert.Null((await WriteAsync(session, newer)).Code);
        AssertListKept(newer);
        await IdleAsync();

        // A stale generation is refused and leaves it as it was.
        var before = File.GetLastWriteTimeUtc(ListPath(asset.Id));
        Assert.Equal(AssetErrors.GenerationStale, (await WriteAsync(session, NewAsset(1000, seed: 13, generation: 1))).Code);
        AssertListKept(newer);
        Assert.Equal(before, File.GetLastWriteTimeUtc(ListPath(asset.Id)));
        await IdleAsync();

        // Turning the store off deletes nothing.
        Store.Disable(NodeId);
        AssertListKept(newer);
        EnableStore();

        // A delete removes the list with the file.
        var (deleted, code) = await DeleteAsync(session, newer);
        Assert.Null(code);
        Assert.True(deleted);
        Assert.False(File.Exists(ListPath(asset.Id)));
        Assert.Empty(Directory.GetFiles(BlocksFolder));
        AssertNothingStored(asset.Id);
    }

    [Fact]
    public async Task An_asset_id_ending_in_blocks_never_meets_another_assets_list()
    {
        EnableStore();
        var session = await StartAsync();
        var first = NewAsset(AssetBlocks.BlockSize + 9, seed: 31, id: "x.png");
        var second = NewAsset(2 * AssetBlocks.BlockSize + 3, seed: 32, id: "x.png.blocks");
        Assert.True(AssetIds.IsAssetId(second.Id));

        Assert.Null((await WriteAsync(session, first)).Code);
        await IdleAsync();
        Assert.Null((await WriteAsync(session, second)).Code);
        await IdleAsync();

        // Exactly the two files in files/, exactly their two lists in blocks/, and each reads back whole.
        Assert.Equal(new[] { "x.png", "x.png.blocks" }, Directory.GetFiles(FilesFolder).Select(Path.GetFileName).Order());
        Assert.Equal(new[] { "x.png", "x.png.blocks" }, Directory.GetFiles(BlocksFolder).Select(Path.GetFileName).Order());
        AssertListKept(first);
        AssertListKept(second);
        Assert.Equal(first.Bytes, (await ReadAsync(session, Open(Grant(session, first)))).Bytes);
        await IdleAsync();
        Assert.Equal(second.Bytes, (await ReadAsync(session, Open(Grant(session, second)))).Bytes);
    }

    [Fact]
    public async Task A_store_turned_on_before_lists_were_kept_gets_its_blocks_folder_at_the_next_write()
    {
        EnableStore();
        Directory.Delete(BlocksFolder);
        var legacy = Seed(); // as a write before this slice left it: a file and its manifest entry, no list
        Assert.False(File.Exists(ListPath(legacy.Id)));
        if (Directory.Exists(BlocksFolder)) Directory.Delete(BlocksFolder); // Seed's manifest update recreated it
        var session = await StartAsync();

        // The legacy file still reads whole.
        Assert.Equal(_png, (await ReadAsync(session, Open(Grant(session, legacy)))).Bytes);
        await IdleAsync();

        var asset = NewAsset(id: Guid.NewGuid().ToString("N") + ".png");
        Assert.Null((await WriteAsync(session, asset)).Code);
        AssertListKept(asset);
        Assert.False(File.Exists(ListPath(legacy.Id)));
    }

    /// <summary>A channel handler that only counts what it receives.</summary>
    private sealed class Received : IChannelHandler
    {
        public long Bytes;

        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            Interlocked.Add(ref Bytes, data.Payload.Length);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;

        public void OnReset(LinkChannelHandle channel, string code, string message)
        {
        }
    }
}
