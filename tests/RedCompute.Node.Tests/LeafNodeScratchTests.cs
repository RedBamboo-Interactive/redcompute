using RedCompute.Core.Storage;
using Xunit;

namespace RedCompute.Node.Tests;

public sealed class LeafNodeScratchTests : IDisposable
{
    private readonly NodeHome _home = new("session-scratch");

    [Fact]
    public void A_new_root_only_changes_new_allocations()
    {
        Directory.CreateDirectory(_home.Paths.Data);
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var first = scratch.Prepare("node", "runtime", "session", 0);
        var marker = Path.Combine(first, "sentinel.txt");
        File.WriteAllText(marker, "keep me");

        var selected = Path.Combine(_home.Root, "custom-scratch");
        Assert.Equal(selected, scratch.SetRoot(selected));

        var reopened = new LeafNodeScratch(_home.Paths.Data);
        Assert.Equal(selected, reopened.Root);
        Assert.Equal(first, reopened.Prepare("node", "runtime", "session", 0));
        Assert.Equal(first, reopened.ReadActive("node", "runtime", "session", 0));
        Assert.Equal("keep me", File.ReadAllText(marker));
        Assert.Equal(selected, Path.GetDirectoryName(reopened.Prepare("node", "runtime", "session", 1)));
        Assert.Equal(selected, Path.GetDirectoryName(reopened.Prepare("other-node", "runtime", "session", 0)));
    }

    [Fact]
    public void An_unavailable_selected_root_does_not_fall_back()
    {
        Directory.CreateDirectory(_home.Paths.Data);
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var parent = Directory.CreateDirectory(Path.Combine(_home.Root, "volume")).FullName;
        var root = scratch.SetRoot(Path.Combine(parent, "scratch"));
        Directory.Delete(root);
        Directory.Delete(parent);

        Assert.Throws<IOException>(() => scratch.Prepare("node", "runtime", "session", 0));
        Assert.False(Directory.Exists(Path.Combine(_home.Paths.Data, "scratch")));
        Assert.Throws<ArgumentException>(() => scratch.SetRoot("relative/scratch"));
        Assert.Equal(root, scratch.Root);
    }

    [Fact]
    public void An_existing_allocation_does_not_gain_a_new_lease_retroactively()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var directory = scratch.Prepare("node", "runtime", "session", 0);
        var leaseDirectory = Path.Combine(Path.GetDirectoryName(directory)!, ".leaf-node-scratch-leases");
        foreach (var file in Directory.EnumerateFiles(leaseDirectory)) File.Delete(file);

        Assert.Equal(directory, scratch.Prepare("node", "runtime", "session", 0));
        Assert.Null(LeafNodeScratch.OpenProcessLease(directory));
        Assert.Empty(Directory.GetFiles(leaseDirectory));
    }

    [Fact]
    public void ScratchRootCannotBeReassignedInsideAnAllocation()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var allocation = scratch.Prepare("node", "runtime", "session", 0);
        Assert.Throws<IOException>(() => scratch.SetRoot(Path.Combine(allocation, "nested")));
        Assert.Equal(Path.Combine(_home.Paths.Data, "scratch"), scratch.Root);
    }

    [Fact]
    public void Expiry_keeps_an_allocation_with_a_registered_recovery_root()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var allocation = scratch.Prepare("node", "runtime", "session", 0);
        var recovery = Path.Combine(allocation, "pending-save");
        Directory.CreateDirectory(recovery);
        var draft = Path.Combine(recovery, "draft.json");
        File.WriteAllText(draft, "only copy");
        var placement = System.Text.Json.JsonSerializer.Serialize(new
        {
            version = 1,
            generation = 1,
            currentWorkspaceLocationId = Guid.Empty.ToString("N"),
            workspaceLocations = new[] { new { id = Guid.Empty.ToString("N"), mountRoot = Path.Combine(_home.Root, "mount"), recoveryRoot = recovery } }
        });
        File.WriteAllText(Path.Combine(_home.Paths.Data, NodeStorageRoots.StateFileName), placement);
        var due = DateTimeOffset.UtcNow;
        using var writer = LeafNodeScratch.TrackProcessUse(allocation);
        Assert.NotNull(writer);
        Assert.True(scratch.RecordRetirement("node", "runtime", "session", 0, due));
        writer.Complete(confirmed: true);

        Assert.False(scratch.TryExpire("node", "runtime", "session", 0, due));
        Assert.Equal("only copy", File.ReadAllText(draft));
    }

    [Fact]
    public void MissingPlacementUsesDefaultsAndInterruptedWriteRefuses()
    {
        Directory.CreateDirectory(_home.Paths.Data);
        Assert.Null(NodeStorageRoots.ReadPlacement(_home.Paths.Data));
        Assert.Contains(NodeStorageRoots.Read(_home.Paths.Data), item =>
            item.Kind == NodeStorageRootKind.WorkspaceRecovery
            && item.Path == Path.Combine(_home.Paths.Data, "workspace-recovery"));
        var file = Path.Combine(_home.Paths.Data, NodeStorageRoots.StateFileName);
        File.WriteAllText(file + ".interrupted.tmp", "{");
        Assert.Throws<InvalidDataException>(() => NodeStorageRoots.Read(_home.Paths.Data));
        File.WriteAllText(file, """{"version":1,"generation":0}""");
        Assert.Throws<InvalidDataException>(() => NodeStorageRoots.Read(_home.Paths.Data));
    }

    [Fact]
    public void RecoveryPublishesTheOnlyWholePlacementAndKeepsItsRootsProtected()
    {
        var anchor = _home.Paths.Data;
        var data = Path.Combine(_home.Root, "external-data");
        Directory.CreateDirectory(anchor);
        Directory.CreateDirectory(data);
        var published = Path.Combine(anchor, NodeStorageRoots.StateFileName);
        var temp = published + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(new { version = 1, generation = 1, dataRoot = data }));
        Assert.Throws<InvalidDataException>(() => NodeStorageRoots.ReadPlacement(anchor));
        var other = published + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(other, """{"version":1,"generation":2}""");
        Assert.Throws<InvalidDataException>(() => NodeStorageRoots.RecoverPlacement(anchor, discardInvalid: true));
        Assert.True(File.Exists(temp));
        Assert.True(File.Exists(other));
        Assert.False(File.Exists(published));
        File.Delete(other);

        var recovered = NodeStorageRoots.RecoverPlacement(anchor);

        Assert.Equal(data, recovered?.DataRoot);
        Assert.Equal(recovered, NodeStorageRoots.ReadPlacement(anchor));
        Assert.False(File.Exists(temp));
        Assert.Contains(NodeStorageRoots.Read(anchor), root => root.Kind == NodeStorageRootKind.Data && root.Path == data);
    }

    [Fact]
    public void ExpiryRefusesMalformedPlacementAndRetainsTheAllocation()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var allocation = scratch.Prepare("node", "runtime", "session", 0);
        var file = Path.Combine(allocation, "still-needed");
        File.WriteAllText(file, "scratch bytes");
        using var writer = LeafNodeScratch.TrackProcessUse(allocation);
        Assert.NotNull(writer);
        var due = DateTimeOffset.UtcNow;
        Assert.True(scratch.RecordRetirement("node", "runtime", "session", 0, due));
        writer.Complete(confirmed: true);
        File.WriteAllText(Path.Combine(_home.Paths.Data, NodeStorageRoots.StateFileName), """{"version":1}""");

        Assert.False(scratch.TryExpire("node", "runtime", "session", 0, due));
        Assert.Equal("scratch bytes", File.ReadAllText(file));
    }

    [Fact]
    public void ReservationWaitsForAnotherOperationAndIsLocalToTheAnchor()
    {
        Directory.CreateDirectory(_home.Paths.Data);
        using (NodeStorageRoots.Reserve(_home.Paths.Data))
        {
            Assert.True(File.Exists(Path.Combine(_home.Paths.Data, NodeStorageRoots.ReservationFileName)));
            var refusal = Assert.Throws<IOException>(() => NodeStorageRoots.Reserve(_home.Paths.Data));
            Assert.Contains("Timed out waiting", refusal.Message);
        }
        using var released = NodeStorageRoots.Reserve(_home.Paths.Data);
    }

    [Fact]
    public void Expiry_requires_a_due_terminal_receipt_and_waits_for_the_local_writer()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var allocation = scratch.Prepare("node", "runtime", "session", 0);
        File.WriteAllText(Path.Combine(allocation, "scratch.txt"), "discard after expiry");
        var sibling = scratch.Prepare("node", "runtime", "sibling", 0);
        var newRoot = Path.Combine(_home.Root, "new-root");
        scratch.SetRoot(newRoot);
        var next = scratch.Prepare("node", "runtime", "session", 1);
        var due = DateTimeOffset.UtcNow;

        Assert.False(scratch.TryExpire("node", "runtime", "session", 0, due));
        using var writer = LeafNodeScratch.TrackProcessUse(allocation);
        Assert.NotNull(writer);
        Assert.True(scratch.RecordRetirement("node", "runtime", "session", 0, due));
        Assert.False(scratch.TryExpire("node", "runtime", "session", 0, due.AddSeconds(-1)));
        Assert.False(scratch.TryExpire("node", "runtime", "session", 0, due));
        Assert.True(File.Exists(Path.Combine(allocation, "scratch.txt")));
        writer.Complete(confirmed: true);

        var reopened = new LeafNodeScratch(_home.Paths.Data);
        Assert.True(reopened.TryExpire("node", "runtime", "session", 0, due));
        Assert.True(reopened.TryExpire("node", "runtime", "session", 0, due));
        Assert.False(Directory.Exists(allocation));
        Assert.True(Directory.Exists(sibling));
        Assert.True(Directory.Exists(next));
        Assert.Throws<IOException>(() => reopened.Prepare("node", "runtime", "session", 0));
        Assert.Throws<IOException>(() => reopened.ReadActive("node", "runtime", "session", 0));
    }

    [Fact]
    public void An_unconfirmed_writer_or_a_legacy_allocation_is_preserved()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var allocation = scratch.Prepare("node", "runtime", "session", 0);
        using (LeafNodeScratch.TrackProcessUse(allocation)) { } // Lost process-tree proof.
        var due = DateTimeOffset.UtcNow;
        Assert.True(scratch.RecordRetirement("node", "runtime", "session", 0, due));
        Assert.False(new LeafNodeScratch(_home.Paths.Data).TryExpire("node", "runtime", "session", 0, due));
        Assert.True(Directory.Exists(allocation));

        var legacy = scratch.Prepare("node", "runtime", "legacy", 0);
        using (var lease = LeafNodeScratch.OpenProcessLease(legacy))
        {
            Assert.NotNull(lease);
            File.Delete(lease.Name + ".tracked");
        }
        Assert.False(scratch.RecordRetirement("node", "runtime", "legacy", 0, due));
        Assert.False(scratch.TryExpire("node", "runtime", "legacy", 0, due));
        Assert.Equal(legacy, scratch.ReadActive("node", "runtime", "legacy", 0));
    }

    [Fact]
    public void A_replacement_folder_at_the_retired_path_is_never_erased()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var original = scratch.Prepare("node", "runtime", "session", 0);
        var due = DateTimeOffset.UtcNow;
        Assert.True(scratch.RecordRetirement("node", "runtime", "session", 0, due));
        var moved = original + "-original";
        MoveFolder(original, moved);
        Directory.CreateDirectory(original);
        var unrelated = Path.Combine(original, "unrelated.txt");
        File.WriteAllText(unrelated, "keep");

        Assert.False(scratch.TryExpire("node", "runtime", "session", 0, due));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.True(Directory.Exists(moved));
    }

    [Fact]
    public void A_link_inside_the_terminal_allocation_preserves_the_tree_and_target()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var allocation = scratch.Prepare("node", "runtime", "session", 0);
        var outside = Directory.CreateDirectory(Path.Combine(_home.Root, "outside")).FullName;
        var sentinel = Path.Combine(outside, "keep.txt");
        File.WriteAllText(sentinel, "keep");
        var link = Path.Combine(allocation, "linked");
        AssetStoreTests.LinkFolder(link, outside);
        try
        {
            var due = DateTimeOffset.UtcNow;
            Assert.True(scratch.RecordRetirement("node", "runtime", "session", 0, due));
            Assert.False(scratch.TryExpire("node", "runtime", "session", 0, due));
            Assert.True(Directory.Exists(allocation));
            Assert.Equal("keep", File.ReadAllText(sentinel));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Expiry_recovers_an_allocation_already_renamed_for_deletion()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var allocation = scratch.Prepare("node", "runtime", "session", 0);
        var due = DateTimeOffset.UtcNow;
        Assert.True(scratch.RecordRetirement("node", "runtime", "session", 0, due));

        var quarantine = Directory.CreateDirectory(Path.Combine(
            Path.GetDirectoryName(allocation)!, ".leaf-node-scratch-retired")).FullName;
        var retired = Path.Combine(quarantine, Path.GetFileName(allocation));
        MoveFolder(allocation, retired);
        File.WriteAllText(Path.Combine(retired, "scratch.txt"), "expired");

        Assert.True(new LeafNodeScratch(_home.Paths.Data).TryExpire("node", "runtime", "session", 0, due));
        Assert.False(Directory.Exists(retired));
        Assert.False(Directory.Exists(allocation));
    }

    /// <summary>
    /// The test's own rename of an allocation whose identity file was just written: the indexer or antivirus may hold that
    /// file for a moment, and Windows refuses to rename a folder while any file in it is open. Waited out as the product
    /// waits it out (TransientFileLocks, which this assembly sees twice, through Core and through NodeLink's linked copy).
    /// </summary>
    private static void MoveFolder(string source, string target)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                Directory.Move(source, target);
                return;
            }
            catch (Exception error) when (OperatingSystem.IsWindows() && DateTime.UtcNow < deadline
                                          && error is UnauthorizedAccessException
                                              or IOException { HResult: unchecked((int)0x80070005) or unchecked((int)0x80070020) })
            {
                Thread.Sleep(50);
            }
        }
    }

    public void Dispose() => _home.Dispose();
}
