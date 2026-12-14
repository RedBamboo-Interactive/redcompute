using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;
using Fsp;
using Fsp.Interop;
using RedCompute.Node.Assets;
using RedCompute.NodeLink.Workspaces;
using VolumeFileInfo = Fsp.Interop.FileInfo;

namespace RedCompute.Node.Workspaces;

[SupportedOSPlatform("windows")]
internal sealed class WinFspWorkspaceMount(FileSystemHost host, Guid workspaceId, string path) : IWorkspaceMount
{
    private FileSystemHost? _host = host;
    public Guid WorkspaceId => workspaceId;
    public string Path => path;
    public bool IsMounted => Volatile.Read(ref _host) is not null;

    internal static IWorkspaceMount? Open(NodePaths paths, WorkspaceMountControlRequest control, Guid workspaceId,
        Func<WorkspaceProjectionRequest, CancellationToken, Task<WorkspaceProjectionReply>> request,
        WorkspaceCommitter? committer, Func<WorkspaceSaveFailure, CancellationToken, Task<bool>> publishFailure)
    {
        var parent = new DirectoryInfo(System.IO.Path.Combine(paths.Data, "workspace-mounts"));
        if (parent.LinkTarget is not null || parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The workspace mount root must be an ordinary directory.");
        var security = AssetStore.OwnerOnly();
        if (parent.Exists) parent.SetAccessControl(security);
        else parent.Create(security);

        var binding = control.Binding;
        var child = control.Verb == WorkspaceMountControl.PrepareChild;
        var name = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(binding))).ToLowerInvariant();
        var path = System.IO.Path.Combine(parent.FullName, name);
        var workingDirectory = child ? System.IO.Path.Combine(path, WorkspaceMountControl.WorkspaceDirectory) : path;
        if (control.CurrentPath is { } expected && !WorkspaceMountControl.PathsEqual(workingDirectory, expected)) return null;
        var target = new DirectoryInfo(path);
        if (target.Exists || target.LinkTarget is not null || File.Exists(path)) return null;

        // The on-disk ACL has the owner and primary group WinFsp needs in its descriptor.
        var descriptor = parent.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group);
        var fileSystem = new RemoteWorkspaceFileSystem(binding, workspaceId, request, descriptor.GetSecurityDescriptorBinaryForm(),
            committer, publishFailure, child);
        var host = new FileSystemHost(fileSystem);
        try
        {
            if (host.Preflight(path) >= 0 && host.Mount(path, null, false, 0) >= 0)
                return new WinFspWorkspaceMount(host, workspaceId, workingDirectory);
        }
        catch (Exception)
        {
            host.Dispose();
            throw;
        }
        host.Dispose();
        return null;
    }

    public ValueTask DisposeAsync()
    {
        var current = Interlocked.Exchange(ref _host, null);
        if (current is not null)
        {
            try { current.Unmount(); }
            finally { current.Dispose(); }
        }
        return ValueTask.CompletedTask;
    }
}

[SupportedOSPlatform("windows")]
internal sealed partial class RemoteWorkspaceFileSystem(
    WorkspaceMountBinding binding,
    Guid workspaceId,
    Func<WorkspaceProjectionRequest, CancellationToken, Task<WorkspaceProjectionReply>> request,
    byte[] security,
    WorkspaceCommitter? committer,
    Func<WorkspaceSaveFailure, CancellationToken, Task<bool>> publishFailure,
    bool child = false,
    Func<int>? operationProcessId = null) : FileSystemBase
{
    private const uint DirectoryAttribute = 0x10;
    private const uint ReadOnlyAttribute = 0x01;
    private const uint ArchiveAttribute = 0x20;
    private const uint NormalAttribute = 0x80;
    private const uint DeleteAccess = 0x10000;
    private const uint ReadDataAccess = 0x01;
    private const uint WriteDataAccess = 0x04 | 0x02;
    private const uint WritableAccess = DeleteAccess | 0x100 | 0x10 | WriteDataAccess;
    private const int AllocationUnit = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly WorkspaceProjectionEntry VolumeRoot = new("", true, 0,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, 0, false, 1);

    // The child is part of the mount layout. Its identity comes from the authorized workspace probe.
    // Its contents and all mutation checks still use fresh requests to the controller.
    private readonly WorkspaceProjectionEntry _workspaceDirectory = new(WorkspaceMountControl.WorkspaceDirectory, true, 0,
        VolumeRoot.Created, VolumeRoot.Updated, workspaceId, FileId: PageFileId(workspaceId, directory: true));

    public override int Init(object hostObject)
    {
        var host = (FileSystemHost)hostObject;
        host.SectorSize = AllocationUnit;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 0;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PassQueryDirectoryPattern = true;
        host.FileSystemName = "LeafWorkspace";
        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        var (status, entry) = StatNativePath(fileName);
        fileAttributes = entry is null ? 0 : Info(entry).FileAttributes;
        if (entry is { Writable: true, Revision: 0 } && WorkspacePath(fileName) is { } path
            && _temporaryFiles.TryGetValue(path, out var transient))
        {
            lock (transient)
                if (transient.Temporary)
                    fileAttributes = OpenInfo(transient).FileAttributes;
        }
        if (status == STATUS_SUCCESS && securityDescriptor is not null) securityDescriptor = security;
        return status;
    }

    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
    {
        securityDescriptor = security;
        return STATUS_SUCCESS;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess, out object fileNode,
        out object fileDesc, out VolumeFileInfo fileInfo, out string normalizedName)
    {
        fileNode = null!;
        fileDesc = null!;
        fileInfo = default;
        normalizedName = fileName;
        var volumeRoot = IsVolumeRoot(fileName);
        var path = WorkspacePath(fileName);
        if (path is null && !volumeRoot) return STATUS_OBJECT_NAME_NOT_FOUND;
        if (path is not null && _temporaryFiles.TryGetValue(path, out var transient))
        {
            lock (transient)
            {
                if (!transient.Temporary) return STATUS_OBJECT_NAME_NOT_FOUND;
                fileNode = transient;
                fileInfo = OpenInfo(transient);
                return STATUS_SUCCESS;
            }
        }

        var (status, entry) = volumeRoot ? (STATUS_SUCCESS, VolumeRoot) : StatVisiblePath(path!);
        if (entry is null) return status;
        var open = new OpenFile(path ?? "", entry) { IsVolumeRoot = volumeRoot };
        if (entry.Directory)
        {
            // Win32 opens the destination's parent with FILE_ADD_FILE before a rename.
            // Create and Rename authoritatively validate that the destination can be changed.
            const uint addFile = 0x02;
            var writeAccess = grantedAccess & WritableAccess;
            if ((createOptions & FILE_DELETE_ON_CLOSE) != 0 || writeAccess != 0
                && (writeAccess != addFile || committer is null || entry.PageId is null))
                return STATUS_ACCESS_DENIED;
            fileNode = open;
            fileInfo = OpenInfo(open);
            return STATUS_SUCCESS;
        }

        var writable = CanWrite(entry);
        var writer = writable && (grantedAccess & (ReadDataAccess | WriteDataAccess)) != 0
            ? CaptureWriter() : null;
        // Windows may open the writable destination with DELETE access while preparing a rename.
        // CanDelete and Rename decide what can actually change the workspace namespace.
        if ((createOptions & FILE_DELETE_ON_CLOSE) != 0
            || (grantedAccess & WritableAccess) != 0 && !writable
            || (grantedAccess & (WritableAccess & ~DeleteAccess)) != 0 && (grantedAccess & WriteDataAccess) == 0)
            return STATUS_ACCESS_DENIED;
        if ((grantedAccess & WriteDataAccess) != 0)
        {
            byte[] initial = [];
            if (entry.Size > 0)
            {
                (status, initial) = Exchange(new(binding, WorkspaceProjectionOperation.Read, open.Path, Length: (int)entry.Size));
                if (status != STATUS_SUCCESS) return status;
                if (initial.LongLength != entry.Size) return STATUS_UNEXPECTED_IO_ERROR;
            }
            open.Write = new WorkspaceBufferedWrite(committer!, new(binding, WorkspaceProjectionOperation.Commit, open.Path,
                OperationId: Guid.NewGuid(), PageId: entry.PageId, BaseRevision: entry.Revision, WorkspaceId: workspaceId), initial);
            open.Writer = writer;
        }
        if (writer is not null)
            RememberOpen(writer.Value, open.Path, entry);
        fileNode = open;
        fileInfo = OpenInfo(open);
        return STATUS_SUCCESS;
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out VolumeFileInfo fileInfo)
    {
        var open = (OpenFile)fileNode;
        lock (open) fileInfo = OpenInfo(open);
        return STATUS_SUCCESS;
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime,
        ulong lastAccessTime, ulong lastWriteTime, ulong changeTime, out VolumeFileInfo fileInfo)
    {
        var open = (OpenFile)fileNode;
        lock (open)
        {
            fileInfo = OpenInfo(open);
            // Claude preserves the writable target's mode on its staged file before renaming it.
            // The staging file owns these attributes and times until it is replaced by the Page.
            if (!open.Temporary || (fileAttributes != uint.MaxValue
                    && (fileAttributes & ~(ArchiveAttribute | NormalAttribute)) != 0))
                return STATUS_ACCESS_DENIED;

            if (fileAttributes != uint.MaxValue)
                fileInfo.FileAttributes = (fileAttributes & ArchiveAttribute) != 0 ? ArchiveAttribute : NormalAttribute;
            if (creationTime != 0) fileInfo.CreationTime = creationTime;
            if (lastAccessTime != 0) fileInfo.LastAccessTime = lastAccessTime;
            if (lastWriteTime != 0) fileInfo.LastWriteTime = lastWriteTime;
            if (changeTime != 0) fileInfo.ChangeTime = changeTime;
            open.TemporaryInfo = fileInfo;
            return STATUS_SUCCESS;
        }
    }

    public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length,
        out uint bytesTransferred)
    {
        bytesTransferred = 0;
        var open = (OpenFile)fileNode;
        if (open.Entry.Directory) return STATUS_FILE_IS_A_DIRECTORY;
        if (length == 0) return STATUS_SUCCESS;
        if (open.Write is { } write)
        {
            lock (open)
            {
                if (offset >= (ulong)write.Content.Length) return STATUS_END_OF_FILE;
                var available = (int)Math.Min(length, (ulong)write.Content.Length - offset);
                Marshal.Copy(write.Content, (int)offset, buffer, available);
                bytesTransferred = (uint)available;
                return STATUS_SUCCESS;
            }
        }
        if (offset >= (ulong)open.Entry.Size) return STATUS_END_OF_FILE;
        var count = (int)Math.Min(length, (uint)WorkspaceProjectionProtocol.MaxBodyBytes);
        var (status, body) = Exchange(new(binding, WorkspaceProjectionOperation.Read, open.Path, (long)offset, count));
        if (status != STATUS_SUCCESS) return status;
        if (body.Length > count) return STATUS_UNEXPECTED_IO_ERROR;
        if (body.Length == 0) return STATUS_END_OF_FILE;
        Marshal.Copy(body, 0, buffer, body.Length);
        bytesTransferred = (uint)body.Length;
        return STATUS_SUCCESS;
    }

    public override int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length,
        bool writeToEndOfFile, bool constrainedIo, out uint bytesTransferred, out VolumeFileInfo fileInfo)
    {
        var open = (OpenFile)fileNode;
        lock (open)
        {
            bytesTransferred = 0;
            fileInfo = OpenInfo(open);
            if (open.Write is not { } write) return STATUS_ACCESS_DENIED;
            if (writeToEndOfFile) offset = (ulong)write.Content.Length;
            if (constrainedIo)
            {
                if (offset >= (ulong)write.Content.Length) return STATUS_SUCCESS;
                length = (uint)Math.Min(length, (ulong)write.Content.Length - offset);
            }
            if (length == 0) return STATUS_SUCCESS;
            if (offset > WorkspaceProjectionProtocol.MaxBodyBytes
                || length > WorkspaceProjectionProtocol.MaxBodyBytes - offset) return STATUS_DISK_FULL;

            var content = new byte[Math.Max(write.Content.Length, (int)(offset + length))];
            write.Content.CopyTo(content, 0);
            Marshal.Copy(buffer, content, (int)offset, (int)length);
            if (!write.Replace(content)) return STATUS_UNEXPECTED_IO_ERROR;
            bytesTransferred = length;
            fileInfo = OpenInfo(open);
            return STATUS_SUCCESS;
        }
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes, bool replaceFileAttributes,
        ulong allocationSize, out VolumeFileInfo fileInfo)
        => SetFileSize(fileNode, fileDesc, 0, false, out fileInfo);

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize,
        out VolumeFileInfo fileInfo)
    {
        var open = (OpenFile)fileNode;
        lock (open)
        {
            fileInfo = OpenInfo(open);
            if (open.Write is not { } write) return STATUS_ACCESS_DENIED;
            if (newSize > WorkspaceProjectionProtocol.MaxBodyBytes) return STATUS_DISK_FULL;
            if (newSize == (ulong)write.Content.Length || setAllocationSize && newSize >= (ulong)write.Content.Length)
                return STATUS_SUCCESS;

            var content = new byte[(int)newSize];
            write.Content.AsSpan(0, Math.Min(write.Content.Length, content.Length)).CopyTo(content);
            if (!write.Replace(content)) return STATUS_UNEXPECTED_IO_ERROR;
            fileInfo = OpenInfo(open);
            return STATUS_SUCCESS;
        }
    }

    public override int Flush(object fileNode, object fileDesc, out VolumeFileInfo fileInfo)
    {
        fileInfo = default;
        if (fileNode is not OpenFile open) return STATUS_SUCCESS;
        lock (open)
        {
            // A named temp remains local even when the editor flushes before replacing the destination.
            var status = open.Temporary ? STATUS_SUCCESS : Commit(open);
            fileInfo = OpenInfo(open);
            return status;
        }
    }

    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        var open = (OpenFile)fileNode;
        lock (open)
        {
            if (!open.Temporary)
                _ = Commit(open);
            else if ((flags & CleanupDelete) != 0)
            {
                _temporaryFiles.TryRemove(open.Path, out _);
                open.Write?.DiscardUnsent();
            }
        }
    }

    private int Commit(OpenFile open)
    {
        if (open.Write is not { } write) return STATUS_SUCCESS;
        var result = write.FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (result.Committed) return STATUS_SUCCESS;
        ReportSaveFailure(open, result);
        return STATUS_UNEXPECTED_IO_ERROR;
    }

    private void ReportSaveFailure(OpenFile open, WorkspaceCommitOutcome result)
    {
        if (open.Writer is { } writer && !open.Reported && result.StatusCode != 507)
        {
            var reason = result.Error switch
            {
                "workspace_revision_conflict" => "workspace_revision_conflict",
                "workspace_unavailable" or "workspace_save_unconfirmed" => "workspace_save_unconfirmed",
                _ => "workspace_save_failed",
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                open.Reported = publishFailure(new(binding, workspaceId, open.Write!.OperationId, open.Write.TargetPath,
                    writer.OpenedAt, reason, writer.Pid, writer.CreatedUtcTicks), deadline.Token)
                    .WaitAsync(deadline.Token).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException) { }
        }
    }

    private (int Pid, long CreatedUtcTicks, DateTimeOffset OpenedAt)? CaptureWriter()
    {
        var pid = operationProcessId?.Invoke() ?? GetOperationProcessId();
        if (pid <= 0) return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            return (pid, process.StartTime.ToUniversalTime().Ticks, DateTimeOffset.UtcNow);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException) { return null; }
    }

    public override int ReadDirectory(object fileNode, object fileDesc, string pattern, string marker,
        IntPtr buffer, uint length, out uint bytesTransferred)
    {
        bytesTransferred = 0;
        var open = (OpenFile)fileNode;
        if (!open.Entry.Directory) return STATUS_NOT_A_DIRECTORY;
        if (open.IsVolumeRoot)
        {
            open.Listing ??= [_workspaceDirectory];
        }
        else if (open.Listing is null || marker is null)
        {
            var entries = new List<WorkspaceProjectionEntry>();
            long next = 0;
            while (true)
            {
                var (status, body) = Exchange(new(binding, WorkspaceProjectionOperation.List, open.Path, next,
                    WorkspaceProjectionProtocol.MaxListingEntries));
                if (status != STATUS_SUCCESS) return status;
                var page = Parse<WorkspaceProjectionDirectory>(body);
                if (page?.Entries is null || page.Entries.Length > WorkspaceProjectionProtocol.MaxListingEntries
                    || page.Entries.Any(entry => entry is null || !ValidEntry(entry)
                        || !WorkspaceProjectionProtocol.ValidPath(entry.Name, false) || entry.Name.Contains('/')))
                    return STATUS_UNEXPECTED_IO_ERROR;
                entries.AddRange(page.Entries);
                if (page.NextOffset is not { } offset) break;
                if (page.Entries.Length == 0 || offset != next + page.Entries.Length) return STATUS_UNEXPECTED_IO_ERROR;
                next = offset;
            }
            open.Listing = entries;
        }
        open.Buffer ??= new DirectoryBuffer();
        return BufferedReadDirectory(open.Buffer, fileNode, fileDesc, pattern, marker, buffer, length, out bytesTransferred);
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker,
        ref object context, out string fileName, out VolumeFileInfo fileInfo)
    {
        var open = (OpenFile)fileNode;
        if (context is not IEnumerator<WorkspaceProjectionEntry> entries)
            context = entries = open.Listing!.GetEnumerator();
        if (entries.MoveNext())
        {
            fileName = entries.Current.Name;
            fileInfo = Info(entries.Current);
            return true;
        }
        fileName = null!;
        fileInfo = default;
        return false;
    }

    public override void Close(object fileNode, object fileDesc)
        => ((OpenFile)fileNode).Buffer?.Dispose();

    private (int Status, WorkspaceProjectionEntry? Entry) StatNativePath(string fileName)
        => IsVolumeRoot(fileName) ? (STATUS_SUCCESS, VolumeRoot)
            : WorkspacePath(fileName) is { } path ? StatVisiblePath(path) : (STATUS_OBJECT_NAME_NOT_FOUND, null);

    private (int Status, WorkspaceProjectionEntry? Entry) StatVisiblePath(string path)
        => child && path.Length == 0 ? (STATUS_SUCCESS, _workspaceDirectory) : StatWorkspacePath(path);

    private (int Status, WorkspaceProjectionEntry? Entry) StatWorkspacePath(string path)
    {
        if (_temporaryFiles.TryGetValue(path, out var transient))
        {
            lock (transient)
                if (transient.Temporary)
                    return (STATUS_SUCCESS, transient.Entry with { Size = transient.Write!.Content.LongLength });
        }

        var (status, body) = Exchange(new(binding, WorkspaceProjectionOperation.Stat, path));
        if (status != STATUS_SUCCESS) return (status, null);
        var entry = Parse<WorkspaceProjectionEntry>(body);
        return entry is not null && ValidEntry(entry) ? (STATUS_SUCCESS, entry) : (STATUS_UNEXPECTED_IO_ERROR, null);
    }

    private (int Status, byte[] Body) Exchange(WorkspaceProjectionRequest operation)
    {
        operation = operation with { WorkspaceId = workspaceId };
        if (!operation.IsValid(binding.Scope.NodeId)) return (STATUS_OBJECT_NAME_INVALID, []);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var reply = request(operation, deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult();
            var status = reply.Status.StatusCode switch
            {
                200 => STATUS_SUCCESS,
                403 => STATUS_ACCESS_DENIED,
                404 => STATUS_OBJECT_NAME_NOT_FOUND,
                _ => STATUS_UNEXPECTED_IO_ERROR,
            };
            return (status, reply.Body);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException
            or RedCompute.NodeLink.LinkChannelResetException or InvalidOperationException)
        {
            return (STATUS_UNEXPECTED_IO_ERROR, []);
        }
    }

    private static T? Parse<T>(byte[] bytes) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(bytes, Json); }
        catch (JsonException) { return null; }
    }

    private static bool ValidEntry(WorkspaceProjectionEntry entry)
        => entry.FileId > 0 && entry.Size >= 0 && entry.Created.Year >= 1601 && entry.Updated.Year >= 1601;

    private bool IsVolumeRoot(string nativePath) => child && nativePath.Trim('\\').Length == 0;

    private string? WorkspacePath(string nativePath)
    {
        var relative = nativePath.Trim('\\').Replace('\\', '/');
        if (!child) return relative;
        const string directory = WorkspaceMountControl.WorkspaceDirectory;
        if (string.Equals(relative, directory, StringComparison.OrdinalIgnoreCase)) return "";
        return relative.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase)
            ? relative[(directory.Length + 1)..] : null;
    }

    private bool CanWrite(WorkspaceProjectionEntry entry) => committer is not null && entry is
        { Directory: false, Writable: true, PageId: { } id, Revision: > 0, Size: <= WorkspaceProjectionProtocol.MaxBodyBytes }
        && id != Guid.Empty;

    private VolumeFileInfo OpenInfo(OpenFile open)
    {
        var info = Info(open.Entry, open.Write?.Content.LongLength);
        if (open.Temporary && open.TemporaryInfo is { } metadata)
        {
            info.FileAttributes = metadata.FileAttributes;
            info.CreationTime = metadata.CreationTime;
            info.LastAccessTime = metadata.LastAccessTime;
            info.LastWriteTime = metadata.LastWriteTime;
            info.ChangeTime = metadata.ChangeTime;
        }
        return info;
    }

    private VolumeFileInfo Info(WorkspaceProjectionEntry entry, long? writtenSize = null)
    {
        var updated = (ulong)entry.Updated.ToFileTime();
        var size = (ulong)(writtenSize ?? entry.Size);
        return new VolumeFileInfo
        {
            FileAttributes = entry.Directory ? DirectoryAttribute
                : CanWrite(entry) || committer is not null && entry is { Writable: true, Revision: 0 } ? NormalAttribute : ReadOnlyAttribute,
            FileSize = entry.Directory ? 0 : size,
            AllocationSize = entry.Directory ? 0 : (size + AllocationUnit - 1) / AllocationUnit * AllocationUnit,
            CreationTime = (ulong)entry.Created.ToFileTime(),
            LastWriteTime = updated,
            LastAccessTime = updated,
            ChangeTime = updated,
            IndexNumber = entry.FileId,
        };
    }

    private sealed class OpenFile(string path, WorkspaceProjectionEntry entry)
    {
        internal string Path = path;
        internal WorkspaceProjectionEntry Entry = entry;
        internal WorkspaceBufferedWrite? Write;
        internal bool Temporary;
        internal VolumeFileInfo? TemporaryInfo;
        internal bool IsVolumeRoot;
        internal WorkspaceProjectionEntry? ObservedTarget;
        internal (int Pid, long CreatedUtcTicks, DateTimeOffset OpenedAt)? Writer;
        internal bool Reported;
        internal IReadOnlyList<WorkspaceProjectionEntry>? Listing;
        internal DirectoryBuffer? Buffer;
    }
}
