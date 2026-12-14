using System.Runtime.InteropServices;
using System.Text.Json;
using RedCompute.Node.Workspaces;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;
using Xunit;

namespace RedCompute.Node.Tests;

public sealed class RemoteWorkspaceFileSystemTests
{
    [Theory]
    [InlineData(false, 24)]
    [InlineData(true, 0)]
    public void Workspace_anchor_stat_and_open_have_a_bounded_remote_request_count(bool child, int expectedRequests)
    {
        if (!OperatingSystem.IsWindows()) return;

        var agent = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var binding = new WorkspaceMountBinding(new SessionRuntimeScope("node", "sessions", "anchor", 0, "owner",
            $"workspace:{agent:D}"), agent);
        var entry = new WorkspaceProjectionEntry("", true, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            workspace, FileId: 59);
        var reply = new WorkspaceProjectionReply(new(200),
            JsonSerializer.SerializeToUtf8Bytes(entry, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var calls = 0;
        var filesystem = new RemoteWorkspaceFileSystem(binding, workspace, (request, _) =>
        {
            Assert.Equal(WorkspaceProjectionOperation.Stat, request.Operation);
            Assert.Equal("", request.Path);
            calls++;
            return Task.FromResult(reply);
        }, [], null, (_, _) => Task.FromResult(false), child: child);

        var native = child ? @"\workspace" : @"\";
        for (var i = 0; i < 12; i++)
        {
            byte[] descriptor = null!;
            Assert.Equal(0, filesystem.GetSecurityByName(native, out var attributes, ref descriptor));
            Assert.Equal(0x10u, attributes);
            Assert.Equal(0, filesystem.Open(native, 0, 0, out _, out _, out var info, out _));
            Assert.NotEqual(0UL, info.IndexNumber);
        }
        Assert.Equal(expectedRequests, calls);
    }

    [Fact]
    public void Child_volume_paths_use_the_original_workspace_namespace_and_distinct_directory_id()
    {
        if (!OperatingSystem.IsWindows()) return;

        var agent = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var binding = new WorkspaceMountBinding(new SessionRuntimeScope("node", "sessions", "logical", 0, "owner",
            $"workspace:{agent:D}"), agent);
        var requests = new List<(WorkspaceProjectionOperation Operation, string Path)>();
        var now = DateTimeOffset.UtcNow;
        var bytes = "synthetic instructions"u8.ToArray();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var fileSystem = new RemoteWorkspaceFileSystem(binding, workspace, (request, _) =>
        {
            requests.Add((request.Operation, request.Path));
            Assert.Equal(workspace, request.WorkspaceId);
            Assert.Equal(binding, request.Binding);
            if (request.Operation == WorkspaceProjectionOperation.Read)
                return Task.FromResult(new WorkspaceProjectionReply(new(200), bytes));

            Assert.Equal(WorkspaceProjectionOperation.Stat, request.Operation);
            WorkspaceProjectionEntry entry = request.Path switch
            {
                "CLAUDE.md" => new("CLAUDE.md", false, bytes.Length, now, now, FileId: 60),
                "workspace/note.md" => new("note.md", false, bytes.Length, now, now, FileId: 61),
                _ => throw new InvalidOperationException($"Unexpected kernel path {request.Path}."),
            };
            return Task.FromResult(new WorkspaceProjectionReply(new(200), JsonSerializer.SerializeToUtf8Bytes(entry, json)));
        }, [], null, (_, _) => Task.FromResult(false), child: true);

        Assert.Equal(0, fileSystem.Open(@"\", 0, 0, out _, out _, out var root, out _));
        Assert.Empty(requests);
        Assert.Equal(0, fileSystem.Open(@"\WoRkSpAcE", 0, 0, out var directory, out var directoryHandle, out var child, out _));
        Assert.NotEqual(root.IndexNumber, child.IndexNumber);
        Assert.NotEqual(0UL, child.IndexNumber);
        Assert.Equal(0, fileSystem.GetFileInfo(directory, directoryHandle, out var again));
        Assert.Equal(child.IndexNumber, again.IndexNumber);

        Assert.Equal(0, fileSystem.Open(@"\workspace\CLAUDE.md", 0, 1, out var file, out var handle, out var info, out _));
        Assert.Equal(1u, info.FileAttributes);
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Assert.Equal(0, fileSystem.Read(file, handle, buffer, 0, (uint)bytes.Length, out var length));
            Assert.Equal((uint)bytes.Length, length);
            var read = new byte[bytes.Length];
            Marshal.Copy(buffer, read, 0, read.Length);
            Assert.Equal(bytes, read);
        }
        finally { Marshal.FreeHGlobal(buffer); }

        Assert.Equal(0, fileSystem.Open(@"\workspace\workspace\note.md", 0, 1, out _, out _, out _, out _));
        Assert.NotEqual(0, fileSystem.Open(@"\CLAUDE.md", 0, 1, out _, out _, out _, out _));
        Assert.NotEqual(0, fileSystem.Open(@"\workspace-other\CLAUDE.md", 0, 1, out _, out _, out _, out _));
        Assert.NotEqual(0, fileSystem.Open(@"\workspace\..\CLAUDE.md", 0, 1, out _, out _, out _, out _));

        Assert.Equal(new[]
        {
            (WorkspaceProjectionOperation.Stat, "CLAUDE.md"),
            (WorkspaceProjectionOperation.Read, "CLAUDE.md"),
            (WorkspaceProjectionOperation.Stat, "workspace/note.md"),
        }, requests);
    }
}
