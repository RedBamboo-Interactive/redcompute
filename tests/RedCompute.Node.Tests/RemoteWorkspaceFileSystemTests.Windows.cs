using System.Runtime.InteropServices;
using System.Text.Json;
using RedCompute.Node.Workspaces;
using RedCompute.Node;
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
    public void Claude_atomic_replace_preserves_staging_mode_without_committing_until_rename()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = new ScratchDirectory();
        var agent = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var page = Guid.NewGuid();
        var binding = new WorkspaceMountBinding(new SessionRuntimeScope("node", "sessions", "atomic-write", 0, "owner",
            $"workspace:{agent:D}"), agent);
        const string target = @"\workspace\memory\marker.md";
        const string temporary = target + ".tmp.332.0123456789ab";
        var previous = "original"u8.ToArray();
        var replacement = "replacement"u8.ToArray();
        var original = new WorkspaceProjectionEntry("marker.md", false, previous.Length, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, page, 17, true, 200);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var recovery = new WorkspaceWriteRecoveryStore(NodePaths.Resolve(name =>
            name == NodePaths.HomeVariable ? fixture.Path : null, _ => fixture.Path, windows: true), Guid.NewGuid(), "node");
        var saves = 0;
        var committer = new WorkspaceCommitter(recovery, (operation, bytes, _) =>
        {
            Assert.Equal(WorkspaceProjectionOperation.Commit, operation.Operation);
            Assert.Equal("memory/marker.md", operation.Path);
            Assert.Equal(page, operation.PageId);
            Assert.Equal(17u, operation.BaseRevision);
            Assert.Equal(replacement, bytes.ToArray());
            saves++;
            return Task.FromResult(new WorkspaceProjectionReply(new(200, WorkspaceId: workspace, Revision: 18), []));
        });
        var filesystem = new RemoteWorkspaceFileSystem(binding, workspace, (operation, _) =>
        {
            Assert.Equal(WorkspaceProjectionOperation.Stat, operation.Operation);
            var entry = operation.Path switch
            {
                "memory/marker.md" => original,
                "CLAUDE.md" => original with { Name = "CLAUDE.md", Writable = false, PageId = null },
                _ => null,
            };
            return Task.FromResult(entry is null ? new WorkspaceProjectionReply(new(404), [])
                : new WorkspaceProjectionReply(new(200), JsonSerializer.SerializeToUtf8Bytes(entry, json)));
        }, [], committer, (_, _) => Task.FromResult(false), child: true, operationProcessId: () => Environment.ProcessId);

        Assert.Equal(0, filesystem.Open(target, 0, 0x01, out var targetNode, out var targetHandle, out _, out _));
        Assert.Equal(0, filesystem.Create(temporary, 0, 0x102, 0x80, [], 0,
            out var stage, out var stageHandle, out var originalInfo, out _));
        Assert.Equal(0x80u, originalInfo.FileAttributes);
        var buffer = Marshal.AllocHGlobal(replacement.Length);
        try
        {
            Marshal.Copy(replacement, 0, buffer, replacement.Length);
            Assert.Equal(0, filesystem.Write(stage, stageHandle, buffer, 0, (uint)replacement.Length, false, false,
                out var written, out _));
            Assert.Equal((uint)replacement.Length, written);
        }
        finally { Marshal.FreeHGlobal(buffer); }

        // On Windows fchmod reopens the staging file for attribute writes before the rename.
        Assert.Equal(0, filesystem.Open(temporary, 0, 0x100, out var reopened, out var reopenHandle, out _, out _));
        Assert.Same(stage, reopened);
        Assert.Equal(0, filesystem.SetBasicInfo(reopened, reopenHandle, 0x20, 0, 0, 0, 0, out var archived));
        Assert.Equal(0x20u, archived.FileAttributes);
        byte[] descriptor = null!;
        Assert.Equal(0, filesystem.GetSecurityByName(temporary, out var namedAttributes, ref descriptor));
        Assert.Equal(0x20u, namedAttributes);
        Assert.Equal(0, filesystem.SetBasicInfo(reopened, reopenHandle, 0x80, 0, 0, 0, 0, out var normal));
        Assert.Equal(0x80u, normal.FileAttributes);
        Assert.Equal((ulong)replacement.Length, normal.FileSize);
        Assert.NotEqual(0, filesystem.SetBasicInfo(reopened, reopenHandle, 0x10, 0, 0, 0, 0, out _));
        Assert.NotEqual(0, filesystem.SetBasicInfo(targetNode, targetHandle, 0x20, 0, 0, 0, 0, out _));
        Assert.Equal(0, filesystem.Open(@"\workspace\CLAUDE.md", 0, 0x01, out var generated, out var generatedHandle, out _, out _));
        Assert.NotEqual(0, filesystem.SetBasicInfo(generated, generatedHandle, 0x80, 0, 0, 0, 0, out _));
        Assert.Equal(0, filesystem.Flush(stage, stageHandle, out _));
        filesystem.Cleanup(stage, stageHandle, temporary, 0);
        Assert.Equal(0, saves);

        Assert.Equal(0, filesystem.Open(temporary, 0, 0x10000, out var rename, out var renameHandle, out _, out _));
        Assert.Equal(0, filesystem.Rename(rename, renameHandle, temporary, target, replaceIfExists: true));
        filesystem.Cleanup(rename, renameHandle, target, 0);
        Assert.Equal(1, saves);
    }

    private sealed class ScratchDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("workspace-fchmod-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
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
