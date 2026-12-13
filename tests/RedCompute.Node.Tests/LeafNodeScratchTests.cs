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
        File.Delete(Assert.Single(Directory.GetFiles(leaseDirectory)));

        Assert.Equal(directory, scratch.Prepare("node", "runtime", "session", 0));
        Assert.Null(LeafNodeScratch.OpenProcessLease(directory));
        Assert.Empty(Directory.GetFiles(leaseDirectory));
    }

    public void Dispose() => _home.Dispose();
}
