using System.Text.Json;
using RedCompute.Core.Storage;
using RedCompute.Node.Install;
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
    public void A_missing_placement_record_keeps_the_factory_roots()
    {
        var paths = _home.Paths;
        var placement = NodeStoragePlacement.Read(paths);

        Assert.Equal(0, placement.Generation);
        Assert.Null(placement.DataRoot);
        Assert.Equal(paths, placement.Resolve(paths));
        var location = Assert.Single(placement.Locations(paths));
        Assert.Equal(paths.WorkspaceMounts, location.MountRoot);
        Assert.Equal(paths.WorkspaceRecovery, location.RecoveryRoot);
        var protectedRoots = NodeStorageRoots.Read(paths.Anchor);
        Assert.Contains(new NodeProtectedStorageRoot(NodeStorageRootKind.WorkspaceMount, location.MountRoot), protectedRoots);
        Assert.Contains(new NodeProtectedStorageRoot(NodeStorageRootKind.WorkspaceRecovery, location.RecoveryRoot), protectedRoots);
        Assert.False(File.Exists(NodeStoragePlacement.SettingsPath(paths)));
    }

    [Fact]
    public void An_unreadable_placement_record_never_replaces_the_existing_state()
    {
        const string content = "{";
        var settings = PutPlacementFixture(content);
        var target = Sibling("new-data");

        Assert.ThrowsAny<JsonException>(() => NodeStoragePlacement.FirstInstall(_home.Paths, target));
        Assert.Equal(content, File.ReadAllText(settings));
        Assert.False(Directory.Exists(target));
    }

    [Theory]
    [InlineData("{\"version\":2,\"generation\":1}")]
    [InlineData("{\"generation\":1}")]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"version\":1,\"generation\":0}")]
    [InlineData("{\"version\":1,\"generation\":1,\"currentWorkspaceLocationId\":\"00000000000000000000000000000000\"}")]
    public void An_unsupported_placement_record_cannot_select_factory_storage(string content)
    {
        var settings = PutPlacementFixture(content);

        Assert.Throws<InvalidDataException>(() => NodeStoragePlacement.Read(_home.Paths));
        Assert.Equal(content, File.ReadAllText(settings));
    }

    [Fact]
    public void An_interrupted_first_write_refuses_factory_fallback()
    {
        var paths = _home.Paths;
        var settings = NodeStoragePlacement.SettingsPath(paths);
        Directory.CreateDirectory(paths.Anchor);
        var pending = $"{settings}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(pending, """{"version":1,"generation":1}""");

        Assert.Throws<InvalidDataException>(() => NodeStoragePlacement.Read(paths));
        Assert.True(File.Exists(pending));
        Assert.False(File.Exists(settings));
    }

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

        Assert.True(File.Exists(Path.Combine(bootstrap.Anchor, NodeStorageRoots.ReservationFileName)));
        var settings = Path.Combine(bootstrap.Anchor, "node-storage.json");
        using var record = JsonDocument.Parse(File.ReadAllText(settings));
        Assert.Equal(1, record.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(1, record.RootElement.GetProperty("generation").GetInt64());
        Assert.Equal(target, record.RootElement.GetProperty("dataRoot").GetString());
        Assert.False(record.RootElement.TryGetProperty("workspaceLocations", out _));
        Assert.False(record.RootElement.TryGetProperty("currentWorkspaceLocationId", out _));
        Assert.Contains(new NodeProtectedStorageRoot(NodeStorageRootKind.Data, target), NodeStorageRoots.Read(bootstrap.Anchor));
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
        var paths = NodeStoragePlacement.FirstInstall(_home.Paths, Sibling("workspace-node-data"));
        var agent = Guid.NewGuid();
        var scope = new SessionRuntimeScope("node", "sessions", "saved", 0, "owner", $"workspace:{agent:D}");
        var installation = Guid.NewGuid();
        var prepare = new WorkspaceMountControlRequest(WorkspaceMountControl.PrepareChild, new(scope, agent));
        var old = NodeStoragePlacement.Read(paths).SelectWorkspace(paths, prepare)!;
        var oldCwd = NodeStoragePlacement.WorkspacePath(old.MountRoot, prepare);
        var draft = new WorkspaceWriteDraft(Guid.NewGuid(),
            new(agent, Guid.NewGuid(), "saved", 0, "owner", "sessions"), "memory.md", 4, [1, 2, 3], Guid.NewGuid());
        new WorkspaceWriteRecoveryStore(old.RecoveryRoot, installation, "node").Stage(draft);

        var retained = NodeStoragePlacement.SetWorkspace(paths, Sibling("mounts"), Sibling("recovery"));
        var selected = NodeStoragePlacement.SetWorkspace(paths, Sibling("new-mounts"), Sibling("new-recovery"));
        var reopened = NodeStoragePlacement.Read(paths);
        var protectedRoots = NodeStorageRoots.Read(paths.Anchor);
        foreach (var location in new[] { old, retained, selected })
        {
            Assert.Contains(new NodeProtectedStorageRoot(NodeStorageRootKind.WorkspaceMount, location.MountRoot), protectedRoots);
            Assert.Contains(new NodeProtectedStorageRoot(NodeStorageRootKind.WorkspaceRecovery, location.RecoveryRoot), protectedRoots);
        }

        using var record = JsonDocument.Parse(File.ReadAllText(NodeStoragePlacement.SettingsPath(paths)));
        Assert.Equal(3, record.RootElement.GetProperty("generation").GetInt64());
        Assert.Equal(paths.Data, record.RootElement.GetProperty("dataRoot").GetString());
        Assert.Equal(selected.Id, record.RootElement.GetProperty("currentWorkspaceLocationId").GetString());
        var saved = record.RootElement.GetProperty("workspaceLocations").EnumerateArray().ToArray();
        Assert.Equal(new[] { old.Id, retained.Id, selected.Id }, saved.Select(row => row.GetProperty("id").GetString()));
        Assert.Equal(retained.MountRoot, saved[1].GetProperty("mountRoot").GetString());
        Assert.Equal(retained.RecoveryRoot, saved[1].GetProperty("recoveryRoot").GetString());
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
            // Keep the contender independent of the test runner's thread pool during the full suite.
            creation = Task.Factory.StartNew(() =>
            {
                attempted.SetResult();
                return scratch.Prepare("node", "runtime", "new", 0);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var pending = Task.Delay(TimeSpan.FromMilliseconds(100));
            Assert.Same(pending, await Task.WhenAny(creation, pending));
        }
        Assert.Equal(await creation.WaitAsync(TimeSpan.FromSeconds(3)), scratch.ReadActive("node", "runtime", "new", 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Uninstall_keeps_the_fixed_anchor_reserved_until_owned_data_is_removed(bool programsContainAnchor)
    {
        var paths = NodeStoragePlacement.FirstInstall(_home.Paths, Sibling("uninstall-data"));
        if (programsContainAnchor)
            paths = paths with { Programs = _home.Root, IsolatedHome = null };

        Directory.CreateDirectory(paths.Programs);
        var program = Path.Combine(paths.Programs, "program.fixture");
        File.WriteAllText(program, "program");
        var data = Path.Combine(paths.Data, "data.fixture");
        File.WriteAllText(data, "data");
        var settings = NodeStoragePlacement.SettingsPath(paths);
        var lockFile = Path.Combine(paths.Anchor, NodeStorageRoots.ReservationFileName);
        var platform = new InspectingInstallPlatform(() =>
        {
            Assert.Equal(OperatingSystem.IsLinux(), File.Exists(program));
            Assert.False(File.Exists(data));
            Assert.True(File.Exists(settings));
            Assert.True(File.Exists(lockFile));
            Assert.ThrowsAny<IOException>(() =>
            {
                using var unexpected = File.Open(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
        });

        var result = new NodeInstaller(paths, _home.Host, platform, NodeLog.None).Uninstall(AppContext.BaseDirectory);

        Assert.Empty(result.Leftovers);
        Assert.Empty(result.ScheduledAfterExit);
        Assert.Contains(OperatingSystem.IsLinux() ? _home.Root : paths.Anchor, result.Removed);
        Assert.False(Directory.Exists(paths.Data));
        Assert.False(Directory.Exists(_home.Root));
    }

    private sealed class InspectingInstallPlatform(Action verifyCleanup) : INodeInstallPlatform
    {
        public void EnableAutostart(string executable, bool keepRunningWhenLoggedOut) { }
        public void DisableAutostart() { }
        public void RegisterApp(string executable, string installLocation, string version) { }
        public void UnregisterApp() { }

        public IReadOnlyList<string> Leftovers()
        {
            verifyCleanup();
            return [];
        }
    }

    private string PutPlacementFixture(string content)
    {
        Directory.CreateDirectory(_home.Paths.Anchor);
        var settings = NodeStoragePlacement.SettingsPath(_home.Paths);
        File.WriteAllText(settings, content);
        return settings;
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