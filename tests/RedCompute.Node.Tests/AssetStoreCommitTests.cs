using RedCompute.Node.Assets;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// A write's end on the node (S8 large media M5 pre-gate review): the staged file is read back and hashed through the
/// confinement while a RESET still stops everything, before anything is published; then one short commit under
/// <c>store.lock</c> renames it over the id, checks it, keeps its block list and records it, or withdraws what it
/// published. So a RESET, the owner turning the store off, or a delete never leaves bytes at the id that the manifest does
/// not name, and a delete of an id being written waits for that write to end. Held deterministically through the
/// agent's own hooks (<see cref="AssetStoreHost.BeforePublish"/> before the hash, <see cref="AssetStoreHost.BeforeCommit"/>
/// just before the commit).
/// </summary>
public sealed class AssetStoreCommitTests : AssetStoreRig
{
    private string BlockListPath(string id) => Path.Combine(Store.BlocksFolder(NodeId), id);

    /// <summary>Generation 1 of the default id is stored; generation 2 of it is what the tests write.</summary>
    private (Asset Old, Asset New) TwoGenerations()
    {
        EnableStore();
        var old = Seed();
        return (old, NewAsset(1_500_000, seed: 23, generation: 2));
    }

    /// <summary>The store holds exactly <paramref name="old"/> at its id: entry, bytes, and no staged file left.</summary>
    private void AssertOldIntact(Asset old)
    {
        var entry = Store.Load(NodeId).Assets[old.Id];
        Assert.Equal((old.Generation, old.Sha256), (entry.Generation, entry.Sha256));
        Assert.Equal(old.Bytes, File.ReadAllBytes(Path.Combine(FilesFolder, old.Id)));
        Assert.Empty(Directory.GetFiles(FilesFolder, "*.tmp"));
    }

    /// <summary>Nothing of <paramref name="id"/>: no entry, no file, no staged file, no block list.</summary>
    private void AssertNoTrace(string id)
    {
        AssertNothingStored(id);
        Assert.False(File.Exists(BlockListPath(id)));
        Assert.Empty(Directory.GetFiles(FilesFolder, "*.tmp"));
    }

    [Fact]
    public async Task The_staged_bytes_are_verified_before_anything_is_published()
    {
        var (old, next) = TwoGenerations();
        var session = await StartAsync();
        byte[]? atCommit = null;
        long? recordedAtCommit = null;
        Agent.Assets.BeforeCommit = () =>
        {
            // The full hash is done; the id still holds the stored generation, the manifest still names it.
            atCommit = File.ReadAllBytes(Path.Combine(FilesFolder, old.Id));
            recordedAtCommit = Store.Load(NodeId).Assets[old.Id].Generation;
        };

        Assert.Null((await WriteAsync(session, next)).Code);

        Assert.Equal(old.Bytes, atCommit);
        Assert.Equal(1, recordedAtCommit);
        Assert.Equal(next.Bytes, File.ReadAllBytes(AssetPath));
        Assert.Equal(2, Store.Load(NodeId).Assets[next.Id].Generation);
        Assert.Equal(AssetBlocks.HashList(next.Bytes), File.ReadAllBytes(BlockListPath(next.Id)));
        Assert.Empty(Directory.GetFiles(FilesFolder, "*.tmp"));
    }

    [Fact]
    public async Task A_reset_while_the_staged_file_is_verified_publishes_nothing_and_the_same_write_then_goes()
    {
        var (old, next) = TwoGenerations();
        var session = await StartAsync();
        var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Agent.Assets.BeforePublish = async ct =>
        {
            verifying.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct); // the cancellable stage, as a long hash of a 4 GiB file is
        };
        using var cancel = new CancellationTokenSource();
        var write = AssetStoreClient.WriteAsync(session, Open(Grant(session, next, AssetGrant.WriteVerb)), AssetBlocks.HashList(next.Bytes),
            new MemoryStream(next.Bytes), cancel.Token);
        await verifying.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(10)));
        await IdleAsync();

        AssertOldIntact(old); // not even renamed over: the stored generation's bytes are untouched
        Assert.StartsWith("reset:", (await Wait.AuditAsync(_home.Environment().Audit,
            a => a.Any(l => l["name"]!.GetValue<string>() == AssetGrant.WriteVerb)))
            .Last(l => l["name"]!.GetValue<string>() == AssetGrant.WriteVerb)["outcome"]!.GetValue<string>());

        // The same write again (a fresh grant, same generation) goes through.
        Agent.Assets.BeforePublish = null;
        Assert.Null((await WriteAsync(session, next)).Code);
        Assert.Equal(2, Store.Load(NodeId).Assets[next.Id].Generation);
        Assert.Equal(next.Bytes, File.ReadAllBytes(AssetPath));
    }

    /// <summary>
    /// Fail-first on c128fb6: the owner turning the store off after the write's last byte made the record refuse
    /// (<c>asset_withdrawn</c>) only after the rename and the block list, so the bytes and the list stayed at the id,
    /// named by no entry.
    /// </summary>
    [Fact]
    public async Task The_owner_turning_the_store_off_before_the_commit_leaves_nothing_at_the_id()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(1_500_000, seed: 29);
        Agent.Assets.BeforePublish = _ =>
        {
            Store.Disable(NodeId); // the owner's CLI, under the same lock
            return Task.CompletedTask;
        };

        var (result, code) = await WriteAsync(session, asset);

        Assert.Null(result);
        Assert.Equal(AssetErrors.Withdrawn, code);
        await IdleAsync();
        AssertNoTrace(asset.Id);
        Assert.False(File.Exists(AssetPath));
    }

    [Fact]
    public async Task A_staged_file_changed_after_its_hash_is_withdrawn_whole_at_the_commit()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(1_500_000, seed: 31);
        Agent.Assets.BeforeCommit = () =>
            File.AppendAllBytes(Path.Combine(FilesFolder, AssetStoreHost.TemporaryName(asset.Id, asset.Generation)), [0x42]);

        var (result, code) = await WriteAsync(session, asset);

        Assert.Null(result);
        Assert.Equal(AssetErrors.IntegrityMismatch, code);
        await IdleAsync();
        AssertNoTrace(asset.Id); // renamed, found the wrong length, and withdrawn under the lock: no file, no list, no entry

        Agent.Assets.BeforeCommit = null;
        Assert.Null((await WriteAsync(session, asset)).Code);
        Assert.Equal(asset.Bytes, File.ReadAllBytes(AssetPath));
    }

    /// <summary>
    /// The server gives up on a write that has already reached its commit, and withdraws it with a delete at once: the
    /// commit is not interrupted (the write is recorded whole), and the delete waits for it, then deletes exactly it. It
    /// never answers "absent" while the write is about to record its file.
    /// </summary>
    [Fact]
    public async Task A_delete_racing_a_write_at_its_commit_waits_for_it_and_removes_what_it_recorded()
    {
        EnableStore();
        var session = await StartAsync();
        var asset = NewAsset(1_500_000, seed: 37);
        var atCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        Agent.Assets.BeforeCommit = () =>
        {
            atCommit.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        using var cancel = new CancellationTokenSource();
        var write = AssetStoreClient.WriteAsync(session, Open(Grant(session, asset, AssetGrant.WriteVerb)), AssetBlocks.HashList(asset.Bytes),
            new MemoryStream(asset.Bytes), cancel.Token);
        await atCommit.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cancel.Cancel(); // the RESET reaches the node while it is at the commit
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(TimeSpan.FromSeconds(10)));
        var delete = DeleteAsync(session, asset);
        await Task.Delay(500);
        Assert.False(delete.IsCompleted, "the delete answered while the write was still at its commit");

        release.Set();
        var (deleted, code) = await delete.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(code);
        Assert.True(deleted);
        await IdleAsync();
        AssertNoTrace(asset.Id);
    }

    [Fact]
    public async Task A_delete_of_an_id_whose_write_stays_in_flight_is_refused_busy_and_the_write_is_untouched()
    {
        var (old, next) = TwoGenerations();
        var session = await StartAsync();
        var verifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new CancellationTokenSource();
        Agent.Assets.BeforePublish = async ct =>
        {
            verifying.TrySetResult();
            await Task.Delay(Timeout.Infinite, CancellationTokenSource.CreateLinkedTokenSource(ct, release.Token).Token)
                .ContinueWith(_ => { }, TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
        };
        var write = WriteAsync(session, next);
        await verifying.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var started = DateTime.UtcNow;
        var (deleted, code) = await DeleteAsync(session, old);
        Assert.Null(deleted);
        Assert.Equal(AssetErrors.Busy, code);
        Assert.True(DateTime.UtcNow - started >= AssetStoreHost.DeleteWaitsForWrite - TimeSpan.FromMilliseconds(200));
        // The stored generation is untouched; the write in flight holds only its own staged file.
        var entry = Store.Load(NodeId).Assets[old.Id];
        Assert.Equal((old.Generation, old.Sha256), (entry.Generation, entry.Sha256));
        Assert.Equal(old.Bytes, File.ReadAllBytes(Path.Combine(FilesFolder, old.Id)));
        Assert.Equal([AssetStoreHost.TemporaryName(next.Id, next.Generation)],
            Directory.GetFiles(FilesFolder, "*.tmp").Select(Path.GetFileName).ToArray());

        release.Cancel();
        Assert.Null((await write).Code);
        await IdleAsync();
        Assert.Equal(2, Store.Load(NodeId).Assets[next.Id].Generation);
        // The delete of generation 1, retried now, finds generation 2: nothing to delete, nothing touched.
        Assert.False((await DeleteAsync(session, old)).Deleted);
        Assert.Equal(next.Bytes, File.ReadAllBytes(AssetPath));
    }
}
