using System.Security.Cryptography;
using System.Text.Json;
using RedCompute.Core.Storage;
using RedCompute.Node.Assets;
using RedCompute.NodeLink.Workspaces;

namespace RedCompute.Node.Workspaces;

internal sealed record WorkspaceRecoveryScope(Guid AgentId, Guid WorkspaceId, string SessionId, long Generation, string OwnerId, string RuntimeId);

internal sealed record WorkspaceWriteDraft(Guid OperationId, WorkspaceRecoveryScope Scope, string RelativePath,
    uint BaseRevision, byte[] Content, Guid PageId, Guid? ParentId = null);

/// <summary>Owner-private candidate bytes for one pairing, independent of both scratch and session retention.</summary>
internal sealed class WorkspaceWriteRecoveryStore
{
    internal const int MaxContentBytes = WorkspaceProjectionProtocol.MaxBodyBytes;
    private const int MaxEnvelopeBytes = 12 * 1024 * 1024;
    private const int MaxEntries = 128;
    private const long MaxStoredBytes = 64L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly string _root;

    internal WorkspaceWriteRecoveryStore(NodePaths paths, Guid installationId, string nodeId)
        : this(paths.WorkspaceRecovery, installationId, nodeId) { }

    internal WorkspaceWriteRecoveryStore(string recoveryRoot, Guid installationId, string nodeId)
    {
        if (installationId == Guid.Empty || nodeId is not { Length: > 0 and <= 128 }
            || nodeId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
            throw new ArgumentException("Workspace recovery requires a valid installation and pairing identity.");

        _root = Path.Combine(recoveryRoot, installationId.ToString("N"), nodeId);
    }

    /// <summary>Persists the exact attempt before it is sent. A changed attempt must use a new operation ID.</summary>
    internal void Stage(WorkspaceWriteDraft draft, bool replaceUnsent = false)
    {
        if (!IsValid(draft))
            throw new ArgumentException("Invalid workspace recovery candidate.", nameof(draft));

        draft = draft with { Content = (byte[])draft.Content.Clone() };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(draft);
        if (bytes.Length > MaxEnvelopeBytes)
            throw new IOException("A workspace recovery candidate exceeds the size limit.");

        lock (_gate)
        {
            EnsurePrivateRoot();
            var path = PathFor(draft.OperationId);
            RecoverUnpublishedFile(path, draft.OperationId);
            if (ReadFile(path, draft.OperationId) is { } existing)
            {
                var sameTarget = existing.Scope == draft.Scope && existing.RelativePath == draft.RelativePath
                    && existing.BaseRevision == draft.BaseRevision && existing.PageId == draft.PageId
                    && existing.ParentId == draft.ParentId;
                if (sameTarget && existing.Content.AsSpan().SequenceEqual(draft.Content))
                    return;
                if (!replaceUnsent || !sameTarget)
                    throw new InvalidOperationException("This workspace operation already has a different candidate.");
            }

            long used = 0;
            int entries = 0;
            foreach (var file in new DirectoryInfo(_root).EnumerateFiles())
            {
                RefuseLink(file);
                if (file.FullName.Equals(path, StringComparison.Ordinal)) continue;
                used += file.Length;
                entries++;
            }

            if (entries >= MaxEntries || used > MaxStoredBytes - bytes.Length)
                throw new IOException("The workspace recovery area is full. Resolve an existing save before writing again.");

            DurableFile.WriteAllBytes(path, bytes, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    internal WorkspaceWriteDraft? Read(WorkspaceRecoveryScope scope, Guid operationId)
    {
        lock (_gate)
        {
            if (!Directory.Exists(_root)) return null;
            EnsurePrivateRoot();
            var path = PathFor(operationId);
            RecoverUnpublishedFile(path, operationId);
            var draft = ReadFile(path, operationId);
            return draft?.Scope == scope ? draft : null;
        }
    }

    /// <summary>Call only after verifying the server's durable receipt for the same binding and content.</summary>
    internal bool ConfirmCommitted(WorkspaceRecoveryScope scope, Guid operationId, string contentSha256)
    {
        lock (_gate)
        {
            if (Read(scope, operationId) is not { } draft
                || !string.Equals(Convert.ToHexString(SHA256.HashData(draft.Content)), contentSha256,
                    StringComparison.OrdinalIgnoreCase))
                return false;

            File.Delete(PathFor(operationId));
            DurableFile.SyncDirectory(_root);
            return true;
        }
    }

    /// <summary>Removes a local temporary file only on an explicit delete before it was sent.</summary>
    internal void DiscardUnsent(WorkspaceWriteDraft draft)
    {
        lock (_gate)
        {
            if (Read(draft.Scope, draft.OperationId) is not { } candidate
                || candidate.RelativePath != draft.RelativePath || candidate.PageId != draft.PageId
                || candidate.BaseRevision != draft.BaseRevision || candidate.ParentId != draft.ParentId
                || !candidate.Content.AsSpan().SequenceEqual(draft.Content))
                return;

            File.Delete(PathFor(draft.OperationId));
            DurableFile.SyncDirectory(_root);
        }
    }

    private string PathFor(Guid operationId)
        => Path.Combine(_root, operationId.ToString("N") + ".json");

    private void EnsurePrivateRoot()
    {
        // Provision each segment with owner-only permissions before saving a candidate.
        var parents = Directory.GetParent(_root)!;
        CreatePrivate(parents.Parent!);
        CreatePrivate(parents);
        CreatePrivate(new DirectoryInfo(_root));
    }

    private static void CreatePrivate(DirectoryInfo folder)
    {
        RefuseLink(folder);
        if (OperatingSystem.IsWindows())
        {
            var security = AssetStore.OwnerOnly();
            if (folder.Exists) folder.SetAccessControl(security);
            else folder.Create(security);
            return;
        }

        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(folder.FullName, mode);
        File.SetUnixFileMode(folder.FullName, mode);
    }

    private static void RecoverUnpublishedFile(string path, Guid operationId)
    {
        var file = new FileInfo(path);
        RefuseLink(file);
        if (file.Exists) return;

        foreach (var temp in file.Directory!.EnumerateFiles(file.Name + ".*.tmp"))
        {
            RefuseLink(temp);
            if (temp.Length > MaxEnvelopeBytes)
                throw new InvalidDataException("An interrupted workspace recovery candidate is too large.");
        }

        DurableFile.TryRecover(path, bytes => bytes.Length <= MaxEnvelopeBytes && Parse(bytes, operationId) is not null);
    }

    private static WorkspaceWriteDraft? ReadFile(string path, Guid operationId)
    {
        var file = new FileInfo(path);
        RefuseLink(file);
        if (!file.Exists) return null;
        if (file.Length > MaxEnvelopeBytes)
            throw new InvalidDataException("The workspace recovery candidate is too large.");

        return Parse(File.ReadAllBytes(path), operationId)
            ?? throw new InvalidDataException("The workspace recovery candidate is malformed.");
    }

    private static WorkspaceWriteDraft? Parse(byte[] bytes, Guid operationId)
    {
        try
        {
            var draft = JsonSerializer.Deserialize<WorkspaceWriteDraft>(bytes);
            return draft?.OperationId == operationId && IsValid(draft) ? draft : null;
        }
        catch (JsonException) { return null; }
    }

    private static void RefuseLink(FileSystemInfo entry)
    {
        if (entry.LinkTarget is not null || entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Workspace recovery requires ordinary files and directories.");
    }

    private static bool IsValid(WorkspaceWriteDraft draft)
        => draft.OperationId != Guid.Empty && draft.Scope is { Generation: >= 0 } scope
            && scope.AgentId != Guid.Empty && scope.WorkspaceId != Guid.Empty
            && !string.IsNullOrWhiteSpace(scope.SessionId) && !string.IsNullOrWhiteSpace(scope.OwnerId)
            && !string.IsNullOrWhiteSpace(scope.RuntimeId) && draft.PageId != Guid.Empty
            && draft.Content is { Length: <= MaxContentBytes }
            && WorkspaceProjectionProtocol.ValidPath(draft.RelativePath, allowRoot: false);
}
