using RedCompute.App.Services.Nodes;
using RedCompute.App.Services.Placement;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class RemoteAgentWorkspacePreparerTests
{
    [Fact]
    public async Task Claude_requires_the_child_for_a_new_session_and_resume_uses_the_recorded_layout()
    {
        var agent = Guid.NewGuid();
        var scope = new SessionRuntimeScope("node", "sessions", "logical", 0, "owner", $"workspace:{agent:D}");
        var workspace = new WorkspacePlacement(agent);
        var mount = Path.GetFullPath("workspace-fixture-volume");
        var child = Path.Combine(mount, WorkspaceMountControl.WorkspaceDirectory);
        var path = mount;
        WorkspaceMountControlRequest? sent = null;
        var preparer = new RemoteAgentWorkspacePreparer((request, _) =>
        {
            sent = request;
            return Task.FromResult<WorkspaceMountControlReply?>(new(true, request.Binding, path));
        });

        Assert.Null(await preparer.PrepareAsync(scope, workspace, null, true, default));
        Assert.Equal(WorkspaceMountControl.PrepareChild, sent!.Verb);
        Assert.Null(sent.CurrentPath);

        path = child;
        Assert.Equal(child, await preparer.PrepareAsync(scope, workspace, null, true, default));
        Assert.Equal(child, await preparer.PrepareAsync(scope, workspace, child, false, default));
        Assert.Equal(child, sent!.CurrentPath);
        Assert.Equal(WorkspaceMountControl.PrepareChild, sent.Verb);

        path = Path.Combine(mount, "elsewhere", WorkspaceMountControl.WorkspaceDirectory);
        Assert.Null(await preparer.PrepareAsync(scope, workspace, child, false, default));

        path = mount;
        Assert.Equal(mount, await preparer.PrepareAsync(scope, workspace, mount, true, default));
        Assert.Equal(WorkspaceMountControl.Prepare, sent!.Verb);
        Assert.Equal(mount, sent.CurrentPath);
    }
}
