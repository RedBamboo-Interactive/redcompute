using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using RedCompute.NodeLink.Workspaces;
using VolumeFileInfo = Fsp.Interop.FileInfo;

namespace RedCompute.Node.Workspaces;

[SupportedOSPlatform("windows")]
internal sealed partial class RemoteWorkspaceFileSystem
{
    private const int MaxRememberedOpens = 512;
    private static readonly TimeSpan ObservationLifetime = TimeSpan.FromMinutes(10);
    private static readonly Regex TempSuffix = new(@"\.tmp\.[0-9]+\.[0-9a-f]+$", RegexOptions.IgnoreCase
        | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly ConcurrentDictionary<string, OpenFile> _temporaryFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int Pid, long Created, string Path), OpenObservation> _opens = new();
    private readonly object _openGate = new();

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes,
        byte[] securityDescriptor, ulong allocationSize, out object fileNode, out object fileDesc,
        out VolumeFileInfo fileInfo, out string normalizedName)
    {
        fileNode = null!;
        fileDesc = null!;
        fileInfo = default;
        normalizedName = fileName;
        var path = WorkspacePath(fileName);
        if (path is null || !WorkspaceProjectionProtocol.ValidPath(path, allowRoot: false))
            return STATUS_OBJECT_NAME_INVALID;

        var (status, _) = StatWorkspacePath(path);
        if (status == STATUS_SUCCESS) return STATUS_OBJECT_NAME_COLLISION;
        if (status != STATUS_OBJECT_NAME_NOT_FOUND) return status;
        if (committer is null || (createOptions & FILE_DIRECTORY_FILE) != 0)
            return STATUS_ACCESS_DENIED;

        var suffix = TempSuffix.Match(path);
        var targetPath = suffix.Success ? path[..suffix.Index] : path;
        if (!WorkspaceProjectionProtocol.ValidPath(targetPath, allowRoot: false))
            return STATUS_OBJECT_NAME_INVALID;
        if (!suffix.Success && (createOptions & FILE_DELETE_ON_CLOSE) != 0)
            return STATUS_ACCESS_DENIED;

        var writer = CaptureWriter();
        WorkspaceProjectionEntry? observed = null;
        if (suffix.Success)
        {
            // Stat can rule out a generated file. Only a prior open by the writer can authorize replacement.
            observed = ObservedTarget(writer, targetPath);
            var (targetStatus, target) = StatWorkspacePath(targetPath);
            if (targetStatus == STATUS_SUCCESS && (target is null || !CanWrite(target)))
                return STATUS_ACCESS_DENIED;
            if (targetStatus is not (STATUS_SUCCESS or STATUS_OBJECT_NAME_NOT_FOUND))
                return targetStatus;
        }

        var id = Guid.NewGuid();
        WorkspaceProjectionRequest operation;
        if (observed is not null)
        {
            operation = new(binding, WorkspaceProjectionOperation.Commit, targetPath,
                OperationId: Guid.NewGuid(), PageId: observed.PageId, BaseRevision: observed.Revision, WorkspaceId: workspaceId);
        }
        else
        {
            var separator = targetPath.LastIndexOf('/');
            var parentPath = separator < 0 ? "" : targetPath[..separator];
            var (parentStatus, parent) = StatWorkspacePath(parentPath);
            if (parentStatus != STATUS_SUCCESS) return parentStatus;
            if (parent is not { Directory: true, PageId: { } parentId } || parentId == Guid.Empty)
                return STATUS_ACCESS_DENIED;

            operation = new(binding, WorkspaceProjectionOperation.Create, targetPath,
                OperationId: Guid.NewGuid(), PageId: id, BaseRevision: 0, WorkspaceId: workspaceId, ParentId: parentId);
        }

        var now = DateTimeOffset.UtcNow;
        var name = path[(path.LastIndexOf('/') + 1)..];
        var open = new OpenFile(path, new(name, false, 0, now, now, id, 0, true, PageFileId(id)))
        {
            Write = new WorkspaceBufferedWrite(committer, operation, []),
            Writer = writer,
            Temporary = suffix.Success,
            ObservedTarget = observed,
        };
        lock (open)
        {
            if (open.Temporary && !_temporaryFiles.TryAdd(path, open))
                return STATUS_OBJECT_NAME_COLLISION;
            if (!open.Write.Replace([]))
            {
                if (open.Temporary) _temporaryFiles.TryRemove(path, out _);
                return STATUS_UNEXPECTED_IO_ERROR;
            }
        }
        fileNode = open;
        fileInfo = OpenInfo(open);
        return STATUS_SUCCESS;
    }

    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName,
        bool replaceIfExists)
    {
        var open = (OpenFile)fileNode;
        lock (open)
        {
            if (!open.Temporary || open.Write is not { } write
                || !string.Equals(open.Path, WorkspacePath(fileName), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(write.TargetPath, WorkspacePath(newFileName), StringComparison.OrdinalIgnoreCase))
                return STATUS_ACCESS_DENIED;

            if (!replaceIfExists && open.ObservedTarget is not null)
                return STATUS_OBJECT_NAME_COLLISION;

            var result = write.FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!result.Committed)
            {
                ReportSaveFailure(open, result);
                return result.StatusCode == 409 ? STATUS_OBJECT_NAME_COLLISION : STATUS_UNEXPECTED_IO_ERROR;
            }

            _temporaryFiles.TryRemove(open.Path, out _);
            open.Temporary = false;
            open.Path = write.TargetPath;
            var entry = open.ObservedTarget ?? open.Entry;
            open.Entry = entry with { Name = open.Path[(open.Path.LastIndexOf('/') + 1)..], Revision = write.Revision };
            return STATUS_SUCCESS;
        }
    }

    public override int CanDelete(object fileNode, object fileDesc, string fileName)
    {
        var open = (OpenFile)fileNode;
        lock (open) return open.Temporary ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
    }

    private void RememberOpen((int Pid, long CreatedUtcTicks, DateTimeOffset OpenedAt) writer,
        string path, WorkspaceProjectionEntry entry)
    {
        lock (_openGate)
        {
            var key = (writer.Pid, writer.CreatedUtcTicks, path.ToUpperInvariant());
            if (_opens.Count >= MaxRememberedOpens && !_opens.ContainsKey(key))
                _opens.Remove(_opens.MinBy(pair => pair.Value.At).Key);
            _opens[key] = new(entry, writer.OpenedAt);
        }
    }

    private WorkspaceProjectionEntry? ObservedTarget((int Pid, long CreatedUtcTicks, DateTimeOffset OpenedAt)? writer,
        string path)
    {
        if (writer is null) return null;
        lock (_openGate)
        {
            var key = (writer.Value.Pid, writer.Value.CreatedUtcTicks, path.ToUpperInvariant());
            return _opens.TryGetValue(key, out var open) && writer.Value.OpenedAt - open.At <= ObservationLifetime
                ? open.Entry : null;
        }
    }

    private static ulong PageFileId(Guid pageId, bool directory = false)
    {
        // Same stable file range and entity encoding as the authoritative kernel.
        Span<byte> identity = stackalloc byte[17];
        pageId.TryWriteBytes(identity[..16]);
        identity[16] = directory ? (byte)1 : (byte)0;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(identity, hash);
        return (BinaryPrimitives.ReadUInt64LittleEndian(hash) & ((1UL << 61) - 1)) | (1UL << 61);
    }

    private sealed record OpenObservation(WorkspaceProjectionEntry Entry, DateTimeOffset At);
}
