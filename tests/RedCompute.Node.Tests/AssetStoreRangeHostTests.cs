using System.Diagnostics;
using System.Security.Cryptography;
using RedCompute.Node.Assets;
using RedCompute.Node.Link;
using RedCompute.Node.Reports;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// S8 large media M1, the node's side of the <c>range</c> operation over the real encrypted in-process link of
/// <see cref="AssetStoreRig"/>: the feature, the block list the write keeps beside <c>files/</c>, ranges served block by
/// block against that list, every refusal with zero bytes, the separate pool of four, cancel, priority and confinement.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class AssetStoreRangeHostTests : AssetStoreRig
{
    // ================================================================= the feature

    [Fact]
    public async Task The_range_feature_is_listed_exactly_while_the_store_is_on()
    {
        Assert.Equal(AgentIdentity.Features, AgentIdentity.FeaturesFor(false));
        Assert.Equal([.. AgentIdentity.Features, LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1, LinkFeatures.AssetStoreLargeV1],
            AgentIdentity.FeaturesFor(true));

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

    // ================================================================= ranges served

    private sealed record RangeOutcome(AssetTransferResult? Result, AssetException? Error, List<(long Index, byte[] Bytes)> Blocks)
    {
        public string? Code => Error?.Code;
        public byte[] Bytes => Blocks.SelectMany(b => b.Bytes).ToArray();
    }

    /// <summary>
    /// A range of <paramref name="asset"/> as RedCompute will ask for it: the expected hashes from the asset's own bytes
    /// (the kernel's list), each verified block recorded, then <paramref name="onBlock"/>.
    /// </summary>
    private static async Task<RangeOutcome> RangeAsync(LinkSession session, AssetGrant grant, Asset asset, CancellationToken ct = default,
        int? window = null, Func<long, ReadOnlyMemory<byte>, CancellationToken, ValueTask>? onBlock = null)
    {
        var list = AssetBlocks.HashList(asset.Bytes);
        var expected = Enumerable.Range((int)grant.FirstBlock!.Value, (int)grant.BlockCount!.Value)
            .Select(i => Convert.ToHexStringLower(list.AsSpan(i * AssetBlocks.HashBytes, AssetBlocks.HashBytes))).ToArray();
        var blocks = new List<(long, byte[])>();
        try
        {
            var result = await AssetStoreClient.RangeAsync(session, Open(grant), expected, async (index, bytes, token) =>
            {
                lock (blocks) blocks.Add((index, bytes.ToArray()));
                if (onBlock is not null) await onBlock(index, bytes, token);
            }, ct, window).WaitAsync(TimeSpan.FromSeconds(30), ct);
            return new RangeOutcome(result, null, blocks);
        }
        catch (AssetException refused)
        {
            return new RangeOutcome(null, refused, blocks);
        }
    }

    private Task<RangeOutcome> RangeAsync(LinkSession session, Asset asset, long first, long count, CancellationToken ct = default,
        int? window = null, Func<long, ReadOnlyMemory<byte>, CancellationToken, ValueTask>? onBlock = null) =>
        RangeAsync(session, Grant(session, asset, AssetGrant.RangeVerb, firstBlock: first, blockCount: count), asset, ct, window, onBlock);

    private static byte[] Slice(Asset asset, long first, long count)
    {
        var start = first * AssetBlocks.BlockSize;
        var end = Math.Min(asset.Size, (first + count) * AssetBlocks.BlockSize);
        return asset.Bytes.AsSpan((int)start, (int)(end - start)).ToArray();
    }

    private Task RangesIdleAsync() =>
        Wait.UntilAsync(() => Agent.Assets.ActiveOperations == 0 && Agent.Assets.ActiveRanges == 0, "the operations' slots");

    /// <summary>An asset written through the node (so its list is kept), with a fresh id.</summary>
    private async Task<Asset> WrittenAsync(LinkSession session, int length, int seed = 41)
    {
        var asset = NewAsset(length, seed, id: Guid.NewGuid().ToString("N") + ".mp4");
        Assert.Null((await WriteAsync(session, asset)).Code);
        await RangesIdleAsync();
        return asset;
    }

    public static TheoryData<int, long, long> Ranges => new()
    {
        { 1, 0, 1 },
        { AssetBlocks.BlockSize, 0, 1 },
        { AssetBlocks.BlockSize + 1, 0, 2 },
        { AssetBlocks.BlockSize + 1, 1, 1 },
        { 5 * AssetBlocks.BlockSize + 17, 0, 1 },
        { 5 * AssetBlocks.BlockSize + 17, 1, 4 },
        { 5 * AssetBlocks.BlockSize + 17, 5, 1 },
    };

    [Theory]
    [MemberData(nameof(Ranges))]
    public async Task A_range_sends_exactly_its_blocks_and_a_trailer_of_those_bytes(int size, long first, long count)
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, size);
        var priorities = new List<int>();
        Agent.Assets.RangeAccepted = info => { lock (priorities) priorities.Add(info.Priority); };

        var range = await RangeAsync(session, asset, first, count);

        Assert.Null(range.Code);
        var expected = Slice(asset, first, count);
        Assert.Equal(expected, range.Bytes);
        Assert.Equal(new AssetTransferResult(expected.Length, Convert.ToHexStringLower(SHA256.HashData(expected))), range.Result);
        Assert.Equal(Enumerable.Range((int)first, (int)count).Select(i => (long)i), range.Blocks.Select(b => b.Index));
        var line = await AuditLineAsync("ok", 2); // the write, then the range
        Assert.Equal(AssetGrant.RangeVerb, line["name"]!.GetValue<string>());
        Assert.Contains($"bytes {expected.Length}", line["detail"]!.GetValue<string>());
        // The node saw the range channel at priority 2, above the blob default.
        Assert.Equal([AssetStoreClient.RangePriority], priorities);
        Assert.Equal(2, AssetStoreClient.RangePriority);
        Assert.Equal(3, ChannelClasses.Blob.Priority);
        await RangesIdleAsync();
    }

    [Fact]
    public async Task A_file_stored_without_a_list_reads_whole_and_refuses_a_range_with_zero_bytes()
    {
        var legacy = Seed(Png(AssetBlocks.BlockSize + 3, seed: 5)); // a file and its entry, as a write before this slice left them
        var session = await StartAsync();

        var range = await RangeAsync(session, legacy, 0, 1);
        Assert.Equal(AssetErrors.BlockListMissing, range.Code);
        Assert.Empty(range.Bytes);
        Assert.Contains("bytes 0", (await AuditLineAsync(AssetErrors.BlockListMissing))["detail"]!.GetValue<string>());
        await RangesIdleAsync();
        Assert.Equal(legacy.Bytes, (await ReadAsync(session, Open(Grant(session, legacy)))).Bytes);
        await RangesIdleAsync();

        // An entry from before block lists at all (no root in the manifest) is the same refusal.
        Store.RecordWrite(NodeId, legacy.Id, new StoredAsset(2, legacy.Size, legacy.Sha256, DateTimeOffset.UtcNow));
        range = await RangeAsync(session, legacy with { Generation = 2 }, 0, 1);
        Assert.Equal(AssetErrors.BlockListMissing, range.Code);
        Assert.Empty(range.Bytes);
    }

    [Fact]
    public async Task A_tampered_or_short_list_is_refused_before_any_byte()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, 3 * AssetBlocks.BlockSize + 1);
        var listPath = ListPath(asset.Id);
        var list = File.ReadAllBytes(listPath);

        var tampered = list.ToArray();
        tampered[40] ^= 0x01; // one byte of block 1's entry
        File.WriteAllBytes(listPath, tampered);
        var range = await RangeAsync(session, asset, 0, 1);
        Assert.Equal(AssetErrors.IntegrityMismatch, range.Code);
        Assert.Empty(range.Bytes);
        Assert.Contains("bytes 0", (await AuditLineAsync(AssetErrors.IntegrityMismatch))["detail"]!.GetValue<string>());
        await RangesIdleAsync();

        File.WriteAllBytes(listPath, list[..^32]);
        range = await RangeAsync(session, asset, 0, 1);
        Assert.Equal(AssetErrors.IntegrityMismatch, range.Code);
        Assert.Empty(range.Bytes);
        await RangesIdleAsync();

        File.WriteAllBytes(listPath, list);
        Assert.Equal(Slice(asset, 0, 1), (await RangeAsync(session, asset, 0, 1)).Bytes);
    }

    [Fact]
    public async Task A_byte_flipped_in_block_two_stops_the_range_after_block_one_and_none_of_block_two_is_sent()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, 5 * AssetBlocks.BlockSize + 17);
        var path = Path.Combine(FilesFolder, asset.Id);
        var onDisk = File.ReadAllBytes(path);
        onDisk[2 * AssetBlocks.BlockSize + 1000] ^= 0x01;
        File.WriteAllBytes(path, onDisk);
        // What is tested is that the node waits for block 1's acknowledgment before refusing block 2, not how long it would
        // wait: a drain bound a loaded machine cannot outlast, so block 1 is never reset away before the client has it.
        Agent.Assets.BadBlockDrainBound = TimeSpan.FromMinutes(5);

        var range = await RangeAsync(session, asset, 1, 3);

        // The callback had exactly block 1; the client throws with block 2.
        var (index, bytes) = Assert.Single(range.Blocks);
        Assert.Equal(1, index);
        Assert.Equal(Slice(asset, 1, 1), bytes);
        Assert.Equal(AssetErrors.IntegrityMismatch, range.Code);
        Assert.Equal(2, range.Error!.Block);
        // The node's own check refused it (not the client's reset), and it sent block 1 only.
        var line = await AuditLineAsync(AssetErrors.IntegrityMismatch);
        Assert.Equal(AssetGrant.RangeVerb, line["name"]!.GetValue<string>());
        Assert.Contains($"bytes {AssetBlocks.BlockSize}", line["detail"]!.GetValue<string>());
        Assert.Equal("block 2", range.Error.Message);
        await RangesIdleAsync();

        // A range of good blocks only still goes (the node marks nothing; the kernel's damage mark is M3's).
        Assert.Equal(Slice(asset, 3, 2), (await RangeAsync(session, asset, 3, 2)).Bytes);
    }

    /// <summary>
    /// The case rule (main's <see cref="AssetStore.CaseAlias"/>): a range names the manifest's exact id (ordinal), and an
    /// id an older agent left beside another that differs only in case gets no range, with nothing opened.
    /// </summary>
    [Fact]
    public async Task A_range_takes_only_the_manifests_exact_id_and_none_of_a_case_alias()
    {
        EnableStore();
        var session = await StartAsync();
        var lower = NewAsset(2 * AssetBlocks.BlockSize + 3, seed: 81, id: "clip-" + Guid.NewGuid().ToString("N") + ".mp4");
        Assert.Null((await WriteAsync(session, lower)).Code);
        await RangesIdleAsync();
        var reads = 0;
        Agent.Assets.BeforeRangeRead = _ => Interlocked.Increment(ref reads);

        // Another case of the id, with no such entry: refused as missing, nothing read.
        var upper = lower with { Id = lower.Id.ToUpperInvariant() };
        var range = await RangeAsync(session, upper, 0, 1);
        Assert.Equal(AssetErrors.Missing, range.Code);
        Assert.Empty(range.Bytes);
        await RangesIdleAsync();

        // An older agent's manifest holding both cases (on a case-insensitive folder, one file and one list).
        Store.Update(NodeId, state => state with
        {
            Assets = new Dictionary<string, StoredAsset>(state.Assets, StringComparer.Ordinal) { [upper.Id] = state.Assets[lower.Id] },
        });
        foreach (var alias in new[] { lower, upper })
        {
            range = await RangeAsync(session, alias, 0, 1);
            Assert.Equal(AssetErrors.BlockListMissing, range.Code);
            Assert.Empty(range.Bytes);
            await RangesIdleAsync();
        }
        Assert.Equal(0, Volatile.Read(ref reads));
        // The whole read stays the fallback for the id whose file it is.
        Assert.Equal(lower.Bytes, (await ReadAsync(session, Open(Grant(session, lower)))).Bytes);
        await RangesIdleAsync();

        // Deleting one alias keeps the file and the list (they may be the other's); deleting the last removes both.
        Assert.True((await DeleteAsync(session, upper)).Deleted);
        Assert.True(File.Exists(ListPath(lower.Id)));
        Assert.True(File.Exists(Path.Combine(FilesFolder, lower.Id)));
        await RangesIdleAsync();
        Assert.Equal(Slice(lower, 1, 2), (await RangeAsync(session, lower, 1, 2)).Bytes);
        await RangesIdleAsync();
        Assert.True((await DeleteAsync(session, lower)).Deleted);
        Assert.False(File.Exists(ListPath(lower.Id)));
        AssertNothingStored(lower.Id);
    }

    public enum Denial { Generation, Size, Sha256, Root, UnknownId, WrongLinkSession, WrongNode }

    [Theory]
    [InlineData(Denial.Generation, AssetErrors.GenerationMismatch)]
    [InlineData(Denial.Size, AssetErrors.IntegrityMismatch)]
    [InlineData(Denial.Sha256, AssetErrors.IntegrityMismatch)]
    [InlineData(Denial.Root, AssetErrors.IntegrityMismatch)]
    [InlineData(Denial.UnknownId, AssetErrors.Missing)]
    [InlineData(Denial.WrongLinkSession, AssetErrors.GrantMismatch)]
    [InlineData(Denial.WrongNode, AssetErrors.GrantMismatch)]
    public async Task A_range_unlike_the_stored_file_or_for_another_link_gets_a_typed_refusal_and_zero_bytes(Denial denial, string expected)
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, 2 * AssetBlocks.BlockSize + 5);
        var grant = denial switch
        {
            Denial.Generation => Grant(session, asset, AssetGrant.RangeVerb, generation: 2, firstBlock: 0, blockCount: 1),
            Denial.Size => Grant(session, asset, AssetGrant.RangeVerb, size: asset.Size - 1, firstBlock: 0, blockCount: 1),
            Denial.Sha256 => Grant(session, asset, AssetGrant.RangeVerb, sha: Convert.ToHexStringLower(SHA256.HashData("other"u8)), firstBlock: 0, blockCount: 1),
            Denial.Root => Grant(session, asset, AssetGrant.RangeVerb, blockListRoot: asset.Sha256, firstBlock: 0, blockCount: 1),
            Denial.UnknownId => Grant(session, asset, AssetGrant.RangeVerb, assetId: Guid.NewGuid() + ".mp4", firstBlock: 0, blockCount: 1),
            Denial.WrongLinkSession => Grant(session, asset, AssetGrant.RangeVerb, linkSessionId: "ls_another_link", firstBlock: 0, blockCount: 1),
            _ => Grant(session, asset, AssetGrant.RangeVerb, nodeId: "node_01JOTHEROTHEROTHEROTHEROT", firstBlock: 0, blockCount: 1),
        };

        var range = await RangeAsync(session, grant, asset);

        Assert.Equal(expected, range.Code);
        Assert.Empty(range.Bytes);
        Assert.Contains("bytes 0", (await AuditLineAsync(expected))["detail"]!.GetValue<string>());
        await RangesIdleAsync();
        Assert.Equal(Slice(asset, 0, 1), (await RangeAsync(session, asset, 0, 1)).Bytes);
    }

    [Fact]
    public async Task A_store_turned_off_refuses_a_range_and_ends_one_in_flight_with_its_handle_closed()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, 5 * AssetBlocks.BlockSize + 17);
        Store.Disable(NodeId);
        var refused = await RangeAsync(session, asset, 0, 1);
        Assert.Equal(AssetErrors.Disabled, refused.Code);
        Assert.Empty(refused.Bytes);
        await RangesIdleAsync();
        EnableStore();

        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var range = RangeAsync(session, asset, 0, 4, window: 16 * 1024, onBlock: async (_, _, _) =>
        {
            first.TrySetResult();
            await release.Task;
        });
        await first.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, Agent.Assets.ActiveRanges);

        Store.Disable(NodeId);
        Assert.Equal(1, Agent.AssetsChanged());
        release.TrySetResult();

        Assert.Equal(AssetErrors.Withdrawn, (await range).Code);
        await RangesIdleAsync();
        new FileStream(Path.Combine(FilesFolder, asset.Id), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
        Assert.True(File.Exists(ListPath(asset.Id))); // turning it off deletes nothing
    }

    [Fact]
    public async Task A_replayed_jti_or_operation_id_gets_no_bytes_and_a_full_guard_is_busy()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, AssetBlocks.BlockSize + 1);
        var once = Grant(session, asset, AssetGrant.RangeVerb, op: "op-once", jti: "jti-once", firstBlock: 0, blockCount: 1);
        Assert.Null((await RangeAsync(session, once, asset)).Code);
        await RangesIdleAsync();

        foreach (var replay in new[]
                 {
                     once,
                     Grant(session, asset, AssetGrant.RangeVerb, op: "op-once", jti: "jti-fresh", firstBlock: 0, blockCount: 1),
                     Grant(session, asset, AssetGrant.RangeVerb, op: "op-fresh", jti: "jti-once", firstBlock: 1, blockCount: 1),
                 })
        {
            var range = await RangeAsync(session, replay, asset);
            Assert.Equal(AssetErrors.GrantReplayed, range.Code);
            Assert.Empty(range.Bytes);
        }
        await RangesIdleAsync();

        // Fill the link's guard to its 4096 entries: the next range is busy, and nothing spent was forgotten.
        var guard = Agent.Assets.ReplayGuard;
        for (var i = 0; guard.Count < 4096; i++)
            Assert.Null(guard.TrySpend(session.LinkSessionId, once with { Jti = $"fill-jti-{i}", OperationId = $"fill-op-{i}" }));
        var full = await RangeAsync(session, asset, 0, 1);
        Assert.Equal(AssetErrors.Busy, full.Code);
        Assert.Empty(full.Bytes);
        Assert.Equal(AssetErrors.GrantReplayed, (await RangeAsync(session, once, asset)).Code);
        Assert.Equal(0, Agent.Assets.ActiveRanges);
    }

    // ================================================================= the pools

    [Fact]
    public async Task Four_ranges_run_beside_two_bulk_operations_and_neither_pool_blocks_the_other()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, 5 * AssetBlocks.BlockSize + 17);

        // Four ranges, each holding its first block in the callback.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var ranges = Enumerable.Range(0, AssetStoreHost.MaxConcurrentRanges).Select(_ => RangeAsync(session, asset, 0, 4, window: 16 * 1024,
            onBlock: async (_, _, _) =>
            {
                Interlocked.Increment(ref started);
                await release.Task;
            })).ToArray();
        await Wait.UntilAsync(() => Volatile.Read(ref started) == AssetStoreHost.MaxConcurrentRanges, "four ranges in flight");
        Assert.Equal(4, AssetStoreHost.MaxConcurrentRanges);
        Assert.Equal(AssetStoreHost.MaxConcurrentRanges, Agent.Assets.ActiveRanges);
        Assert.Equal(0, Agent.Assets.ActiveOperations);

        var fifth = await RangeAsync(session, asset, 0, 1);
        Assert.Equal(AssetErrors.Busy, fifth.Code);
        Assert.Empty(fifth.Bytes);
        // A write still gets a bulk slot and completes while the four hold theirs.
        var moved = NewAsset(AssetBlocks.BlockSize + 7, seed: 51, id: Guid.NewGuid().ToString("N") + ".png");
        Assert.Null((await WriteAsync(session, moved)).Code);
        Assert.Equal(AssetStoreHost.MaxConcurrentRanges, Agent.Assets.ActiveRanges);

        release.TrySetResult();
        foreach (var range in await Task.WhenAll(ranges)) Assert.Equal(Slice(asset, 0, 4), range.Bytes);
        await RangesIdleAsync();

        // Two bulk reads holding their slots: a range still runs, a third bulk operation is busy.
        var gates = new[] { new AssetStoreTests.GatedStream(), new AssetStoreTests.GatedStream() };
        var reads = gates.Select(gate => AssetStoreClient.ReadAsync(session, Open(Grant(session, moved)), gate, CancellationToken.None, window: 16 * 1024))
            .ToArray();
        await Task.WhenAll(gates.Select(g => g.FirstWrite)).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(AssetStoreHost.MaxConcurrent, Agent.Assets.ActiveOperations);
        Assert.Equal(Slice(asset, 2, 3), (await RangeAsync(session, asset, 2, 3)).Bytes);
        Assert.Equal(AssetErrors.Busy, (await ReadAsync(session, Open(Grant(session, moved)))).Code);
        foreach (var gate in gates) gate.Release();
        await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(30));
    }

    // ================================================================= cancel

    [Fact]
    public async Task A_range_cancelled_mid_way_stops_the_reads_closes_the_file_and_frees_its_slot()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, 5 * AssetBlocks.BlockSize + 17);
        var reads = 0;
        Agent.Assets.BeforeRangeRead = _ => Interlocked.Increment(ref reads);
        using var cancel = new CancellationTokenSource();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A 16 KiB window and a callback that holds block 0: the node blocks sending block 1 with the file open.
        var range = RangeAsync(session, asset, 0, 4, cancel.Token, window: 16 * 1024, onBlock: async (_, _, ct) =>
        {
            first.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        await first.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, Agent.Assets.ActiveRanges);
        if (OperatingSystem.IsWindows())
            Assert.Throws<IOException>(() =>
                new FileStream(Path.Combine(FilesFolder, asset.Id), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => range);
        await RangesIdleAsync();
        var stopped = Volatile.Read(ref reads);
        Assert.InRange(stopped, 1, 3); // block 0 and at most the block it was sending; never all four
        await Task.Delay(300);
        Assert.Equal(stopped, Volatile.Read(ref reads));
        new FileStream(Path.Combine(FilesFolder, asset.Id), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
        Assert.StartsWith("reset:", (await Wait.AuditAsync(_home.Environment().Audit,
                a => a.Any(l => l["name"]!.GetValue<string>() == AssetGrant.RangeVerb)))
            .Last(l => l["name"]!.GetValue<string>() == AssetGrant.RangeVerb)["outcome"]!.GetValue<string>());

        // The slot is free again.
        Agent.Assets.BeforeRangeRead = null;
        Assert.Equal(Slice(asset, 4, 2), (await RangeAsync(session, asset, 4, 2)).Bytes);
    }

    // ================================================================= confinement

    /// <summary>
    /// A link at <c>blocks/</c> or at <c>blocks/&lt;id&gt;</c> pointing at an identical copy of the list: only
    /// confinement can refuse (Windows: a junction and a hard link; elsewhere symbolic links, and a hard link).
    /// </summary>
    [Fact]
    public async Task A_link_at_the_blocks_folder_or_at_a_list_gets_zero_bytes()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = await WrittenAsync(session, 2 * AssetBlocks.BlockSize + 9);
        var decoyFolder = Path.Combine(_outside, "blocks-copy");
        Directory.CreateDirectory(decoyFolder);
        var decoy = Path.Combine(decoyFolder, asset.Id);
        File.Copy(ListPath(asset.Id), decoy);

        async Task AssertUnsafeAsync()
        {
            var range = await RangeAsync(session, asset, 0, 1);
            Assert.Equal(AssetErrors.UnsafePath, range.Code);
            Assert.Empty(range.Bytes);
            await RangesIdleAsync();
        }

        // 1. The blocks folder replaced by a link to the copy.
        var aside = BlocksFolder + ".aside";
        Directory.Move(BlocksFolder, aside);
        AssetStoreTests.LinkFolder(BlocksFolder, decoyFolder);
        await AssertUnsafeAsync();
        Assert.Contains("bytes 0", (await AuditLineAsync(AssetErrors.UnsafePath))["detail"]!.GetValue<string>());
        // A write is refused the same way, before any byte; the copy is not written.
        Assert.Equal(AssetErrors.UnsafePath, (await WriteAsync(session, NewAsset(1000, seed: 61, id: Guid.NewGuid().ToString("N") + ".png"))).Code);
        Assert.Equal([decoy], Directory.GetFiles(decoyFolder));
        await RangesIdleAsync();
        Directory.Delete(BlocksFolder);
        Directory.Move(aside, BlocksFolder);

        // 2. The list replaced by a link to the copy (a hard link on Windows, a symbolic link elsewhere).
        File.Move(ListPath(asset.Id), ListPath(asset.Id) + ".aside");
        AssetStoreTests.LinkFile(ListPath(asset.Id), decoy);
        await AssertUnsafeAsync();
        File.Delete(ListPath(asset.Id));

        // 3. The list replaced by a folder link of the same name (a junction on Windows, a symbolic link elsewhere).
        AssetStoreTests.LinkFolder(ListPath(asset.Id), decoyFolder);
        await AssertUnsafeAsync();
        Directory.Delete(ListPath(asset.Id));

        if (!OperatingSystem.IsWindows())
        {
            // 4. Off Windows, a hard link to the copy too.
            using (var ln = Process.Start("ln", [decoy, ListPath(asset.Id)]))
            {
                ln.WaitForExit(5000);
                Assert.Equal(0, ln.ExitCode);
            }
            await AssertUnsafeAsync();
            File.Delete(ListPath(asset.Id));
        }

        // Put back: the range is served again.
        File.Move(ListPath(asset.Id) + ".aside", ListPath(asset.Id));
        Assert.Equal(Slice(asset, 0, 1), (await RangeAsync(session, asset, 0, 1)).Bytes);
    }

    // ================================================================= plaintext

    [Fact]
    public async Task A_plaintext_link_gets_no_range_even_with_a_pinned_pairing_and_a_valid_grant()
    {
        EnableStore();
        var bytes = Png(AssetBlocks.BlockSize + 2, seed: 71);
        var asset = new Asset(Guid.NewGuid().ToString("N") + ".mp4", 1, bytes);
        // As a write leaves it: the file, its list, its entry.
        File.WriteAllBytes(Path.Combine(FilesFolder, asset.Id), bytes);
        File.WriteAllBytes(ListPath(asset.Id), AssetBlocks.HashList(bytes));
        Store.RecordWrite(NodeId, asset.Id, new StoredAsset(1, asset.Size, asset.Sha256, DateTimeOffset.UtcNow, AssetBlocks.BlockSize,
            AssetBlocks.RootOf(bytes)));
        var pairing = _home.Environment().StateStore.Load().Pairing!;
        var env = _home.Environment();
        await using var server = new LinkServer(new LinkServerOptions
        {
            ServerEpoch = "epoch-1",
            HandlerFactory = _ => new ServerSide(),
            Features = [LinkFeatures.AssetStoreV1, LinkFeatures.AssetStoreRangeV1],
        });
        var assets = new AssetStoreHost(Store, () => pairing, env.Audit, env.Log);
        var handler = new NodeLinkHandler(NodeId, new NodeReporter(_home.Host, new ScriptedProbes(), TimeProvider.System), env.Audit, env.Log,
            () => "file", assets: assets);
        await using var client = new LinkClient(new LinkClientOptions
        {
            NodeId = NodeId,
            Agent = AgentIdentity.Info,
            Handler = handler,
            Features = AgentIdentity.FeaturesFor(true),
            Dial = token =>
            {
                var (node, hub) = LinkPipe.Create();
                _ = server.RunAsync(hub, NodeId, CancellationToken.None);
                return Task.FromResult(node);
            },
        });
        using var stop = new CancellationTokenSource();
        var run = client.RunAsync(stop.Token);
        await Wait.UntilAsync(() => server.IsOnline(NodeId), "the plaintext link");
        var session = server.FindSession(NodeId)!;
        Assert.True(session.HasFeature(LinkFeatures.AssetStoreRangeV1));

        var range = await RangeAsync(session, asset, 0, 2);
        Assert.Equal(AssetErrors.LinkNotEncrypted, range.Code);
        Assert.Empty(range.Bytes);
        await AuditLineAsync(AssetErrors.LinkNotEncrypted);
        stop.Cancel();
        try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException) { }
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
