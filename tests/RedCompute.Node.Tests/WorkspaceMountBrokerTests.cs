using RedCompute.Node.Workspaces;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;
using Xunit;

namespace RedCompute.Node.Tests;

public sealed class WorkspaceMountBrokerTests
{
    [Fact]
    public async Task Probe_is_read_only_and_only_the_authorized_binding_can_create_or_reuse_a_mount()
    {
        var agent = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var binding = new WorkspaceMountBinding(new SessionRuntimeScope("node", "runtime", "session", 0,
            "owner", $"workspace:{agent:D}"), agent);
        var volume = new TestVolume(workspace, Path.GetFullPath("fixture-mount"));
        var authorized = false;
        var mountAvailable = true;
        var mountCount = 0;
        var checks = 0;
        await using var broker = new WorkspaceMountBroker("node", () => mountAvailable, (_, _) =>
        {
            checks++;
            return Task.FromResult<Guid?>(authorized ? workspace : null);
        }, (_, _, _) =>
        {
            mountCount++;
            return Task.FromResult<IWorkspaceMount?>(volume);
        });

        Task<WorkspaceMountControlReply> Call(string verb, string? current = null)
            => broker.HandleAsync(new(verb, binding, current), CancellationToken.None);
        Assert.True((await Call(WorkspaceMountControl.Probe)).Ready);
        Assert.Equal(0, checks);
        Assert.False((await Call(WorkspaceMountControl.Prepare)).Ready);
        Assert.Equal(0, mountCount);

        authorized = true;
        Assert.Equal(volume.Path, (await Call(WorkspaceMountControl.Prepare)).Path);
        Assert.Equal(volume.Path, (await Call(WorkspaceMountControl.Prepare)).Path);
        Assert.Equal(1, mountCount);
        Assert.True((await Call(WorkspaceMountControl.Probe, volume.Path)).Ready);
        Assert.False((await Call(WorkspaceMountControl.Probe, Path.Combine(volume.Path, "child"))).Ready);

        mountAvailable = false;
        Assert.False((await Call(WorkspaceMountControl.Probe, volume.Path)).Ready);
        Assert.True(volume.IsMounted);
        Assert.True((await Call(WorkspaceMountControl.Release)).Ready);
        Assert.False(volume.IsMounted);
    }

    [Fact]
    public async Task Child_mount_requires_the_same_layout_and_exact_cwd_for_reuse()
    {
        var agent = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var binding = new WorkspaceMountBinding(new SessionRuntimeScope("node", "runtime", "session", 0,
            "owner", $"workspace:{agent:D}"), agent);
        var mount = Path.GetFullPath("fixture-mount");
        var child = Path.Combine(mount, WorkspaceMountControl.WorkspaceDirectory);
        var count = 0;
        await using var broker = new WorkspaceMountBroker("node", () => true, (_, _) => Task.FromResult<Guid?>(workspace),
            (request, id, _) =>
            {
                Assert.Equal(WorkspaceMountControl.PrepareChild, request.Verb);
                count++;
                return Task.FromResult<IWorkspaceMount?>(new TestVolume(id, child));
            });

        Task<WorkspaceMountControlReply> Call(string verb, string? path = null)
            => broker.HandleAsync(new(verb, binding, path), default);

        Assert.Equal(child, (await Call(WorkspaceMountControl.PrepareChild)).Path);
        Assert.Equal(child, (await Call(WorkspaceMountControl.PrepareChild, child)).Path);
        Assert.False((await Call(WorkspaceMountControl.PrepareChild, mount)).Ready);
        Assert.False((await Call(WorkspaceMountControl.Prepare, mount)).Ready);
        Assert.True((await Call(WorkspaceMountControl.Probe, child)).Ready);
        Assert.Equal(1, count);

        Assert.True((await Call(WorkspaceMountControl.Release)).Ready);
        Assert.Equal(child, (await Call(WorkspaceMountControl.PrepareChild, child)).Path);
        Assert.Equal(2, count);
    }

    private sealed class TestVolume(Guid workspaceId, string path) : IWorkspaceMount
    {
        public Guid WorkspaceId => workspaceId;
        public string Path => path;
        public bool IsMounted { get; private set; } = true;
        public ValueTask DisposeAsync()
        {
            IsMounted = false;
            return ValueTask.CompletedTask;
        }
    }
}
