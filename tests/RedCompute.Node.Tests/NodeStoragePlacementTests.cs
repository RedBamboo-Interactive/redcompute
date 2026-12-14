using RedCompute.Core.Storage;
using RedCompute.Node.Reports;
using RedCompute.Node.Workspaces;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;
using Xunit;

namespace RedCompute.Node.Tests;

public sealed class NodeStoragePlacementTests : IDisposable
{
    private readonly NodeHome _home = new("node-storage-placement");

    [Fact]
    public void A_fresh_install_reopens_the_operational_root_without_changing_control_identity()
    {
        var bootstrap = _home.Paths;
        var target = Sibling("data with spaces");
        var installed = NodeStoragePlacement.FirstInstall(bootstrap, target);
        var reopened = NodeStoragePlacement.Read(bootstrap).Resolve(bootstrap);

        Assert.Equal(installed, reopened);
        Assert.Equal(bootstrap.Data, reopened.Anchor);
        Assert.Equal(bootstrap.LockFile, reopened.LockFile);
        Assert.Equal(Control.ControlChannel.PipeName(bootstrap), Control.ControlChannel.PipeName(reopened));
        Assert.Equal(Path.Combine(target, "node.json"), reopened.StateFile);
        Assert.Equal(Path.Combine(target, "compute"), reopened.Compute);
        Assert.Equal(Path.Combine(target, "scratch"), new LeafNodeScratch(reopened.Data).Root);
        Assert.Equal(Path.Combine(target, "workspace-recovery"), reopened.WorkspaceRecovery);
        Assert.Equal(target, Assert.Single(NodeStorageLocationReport.Observe(reopened, null, TimeProvider.System).Locations,
            row => row.Feature == "data").ConfiguredPath);
    }

    [Fact]
    public void First_install_does_not_rebind_existing_data_or_an_occupied_destination()
    {
        var target = Directory.CreateDirectory(Sibling("occupied")).FullName;
        File.WriteAllText(Path.Combine(target, "fixture"), "existing");
        Assert.Throws<IOException>(() => NodeStoragePlacement.FirstInstall(_home.Paths, target));
        Assert.False(File.Exists(NodeStoragePlacement.SettingsPath(_home.Paths)));

        _ = new LeafNodeScratch(_home.Paths.Data).Prepare("node", "runtime", "session", 0);
        Assert.Throws<NodeCommandException>(() => NodeStoragePlacement.FirstInstall(_home.Paths, Sibling("fresh")));
        Assert.False(Directory.Exists(Sibling("fresh")));
    }

    [Fact]
    public void Retained_workspace_layout_selects_its_own_draft_root_after_restart()
    {
        if (!OperatingSystem.IsWindows()) return;
        var paths = _home.Paths;
        var agent = Guid.NewGuid();
        var scope = new SessionRuntimeScope("node", "sessions", "saved", 0, "owner", $"workspace:{agent:D}");
        var installation = Guid.NewGuid();
        var prepare = new WorkspaceMountControlRequest(WorkspaceMountControl.PrepareChild, new(scope, agent));
        var old = NodeStoragePlacement.Read(paths).SelectWorkspace(paths, prepare)!;
        var oldCwd = NodeStoragePlacement.WorkspacePath(old.MountRoot, prepare);
        var draft = new WorkspaceWriteDraft(Guid.NewGuid(),
            new(agent, Guid.NewGuid(), "saved", 0, "owner", "sessions"), "memory.md", 4, [1, 2, 3], Guid.NewGuid());
        new WorkspaceWriteRecoveryStore(old.RecoveryRoot, installation, "node").Stage(draft);

        var selected = NodeStoragePlacement.SetWorkspace(paths, Sibling("mounts"), Sibling("recovery"));
        var reopened = NodeStoragePlacement.Read(paths);
        var remounted = reopened.SelectWorkspace(paths, prepare with { CurrentPath = oldCwd })!;
        Assert.Equal(old, remounted);
        Assert.Equal(oldCwd, NodeStoragePlacement.WorkspacePath(remounted.MountRoot, prepare));
        Assert.Equal(draft.Content, new WorkspaceWriteRecoveryStore(remounted.RecoveryRoot, installation, "node")
            .Read(draft.Scope, draft.OperationId)?.Content);
        Assert.Equal(selected, reopened.SelectWorkspace(paths, prepare));
        Assert.Null(reopened.SelectWorkspace(paths, prepare with { CurrentPath = Path.Combine(_home.Root, "foreign", "workspace") }));

        var root = prepare with { Verb = WorkspaceMountControl.Prepare };
        Assert.Equal(old, reopened.SelectWorkspace(paths,
            root with { CurrentPath = NodeStoragePlacement.WorkspacePath(old.MountRoot, root) }));
    }

    [Fact]
    public async Task Existing_receipts_remain_usable_during_location_reservation_and_new_allocations_wait()
    {
        var scratch = new LeafNodeScratch(_home.Paths.Data);
        var original = scratch.Prepare("node", "runtime", "original", 0);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> creation;
        using (NodeStorageRoots.Reserve(_home.Paths.Anchor))
        {
            Assert.Equal(original, scratch.Prepare("node", "runtime", "original", 0));
            creation = Task.Run(() =>
            {
                attempted.SetResult();
                return scratch.Prepare("node", "runtime", "new", 0);
            });
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(creation.IsCompleted);
        }
        Assert.Equal(await creation.WaitAsync(TimeSpan.FromSeconds(3)), scratch.ReadActive("node", "runtime", "new", 0));
    }

    private string Sibling(string name)
    {
        // NodeHome isolates the configured instance. Writable roots chosen for it sit next to that instance.
        return Path.Combine(_home.Root + "-placements", name);
    }

    public NodeStoragePlacementTests() => Directory.CreateDirectory(_home.Root + "-placements");

    public void Dispose()
    {
        _home.Dispose();
        Directory.Delete(_home.Root + "-placements", recursive: true);
    }
}