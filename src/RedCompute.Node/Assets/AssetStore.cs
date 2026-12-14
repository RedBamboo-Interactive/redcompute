using System.Collections.ObjectModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using RedCompute.Core.Storage;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

/// <summary>
/// One file this Leaf keeps here: the location generation it was written at, its size and SHA-256, and the block size
/// and block-list root it was written with (<see cref="RedCompute.NodeLink.Assets.AssetBlocks"/>). Since large media M1
/// the list itself is kept beside the file, in <c>blocks/&lt;id&gt;</c>; a file written before has none.
/// </summary>
public sealed record StoredAsset(long Generation, long Size, string Sha256, DateTimeOffset WrittenAt, long? BlockSize = null,
    string? BlockListRoot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PendingAdoptionAudit = false);

/// <summary>
/// <c>&lt;asset root&gt;/store.json</c> (version 2): the owner's machine-side permission for one pairing's Leaf to keep files
/// here, the quota it gave, and the manifest of what is stored. Only the owner's local CLI turns it on or off or changes
/// the quota; the agent records each write and delete the server made under a grant.
/// </summary>
public sealed record AssetStoreState
{
    public int Version { get; init; } = 2;
    public required string NodeId { get; init; }
    public bool Enabled { get; init; }
    public long QuotaBytes { get; init; }
    public DateTimeOffset? ChangedAt { get; init; }
    public string? AdoptedFiles { get; init; }
    public string? AdoptionManifestSha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AssetAdoptionAuditReceipt? AdoptionAudit { get; init; }
    // The storage location report reads the bounded metadata header before the per-file catalogue.
    [JsonPropertyOrder(1)]
    public IReadOnlyDictionary<string, StoredAsset> Assets { get; init; } = new Dictionary<string, StoredAsset>(StringComparer.Ordinal);

    [JsonIgnore]
    public long UsedBytes => Assets.Values.Sum(asset => asset.Size);
}

/// <summary>What a node reports of its store: the quota, the bytes and files kept, and the free space of the root's volume.</summary>
public sealed record AssetStoreFigures(long QuotaBytes, long UsedBytes, long FreeBytes, long TotalBytes, int Files);

/// <summary>
/// The node's store of one pairing's Leaf files (S8 product surface, replacing the R1 lab fixture). Each pairing has its
/// own private root, <c>&lt;data&gt;/assets/&lt;node id&gt;</c>: owner-only ACL on Windows (inheritance cut, only the current
/// user), 0700 on Linux, with the bytes under <c>files</c>, each file's block list under <c>blocks</c> (a sibling, never
/// inside <c>files</c>: <c>x.png.blocks</c> is a valid asset id) and the state in <c>store.json</c>. Reads and writes go through
/// <see cref="ConfinedFile"/> and <see cref="ConfinedFolder"/> (no link followed below the node's data folder). Every
/// read-modify-write of the state holds <c>store.lock</c> exclusively, so the owner's CLI and the agent never lose each
/// other's change. Turning the store off refuses every operation and deletes nothing.
/// </summary>
public sealed partial class AssetStore(NodePaths paths, TimeProvider? time = null)
{
    internal const int AdoptedStateVersion = 3;
    public const string StateFileName = "store.json";
    public const string LockFileName = "store.lock";
    public const string FilesFolderName = "files";
    public const string BlocksFolderName = "blocks";

    /// <summary>The share of the root volume's total size a write must leave free, whatever the quota (design B9: 2%).</summary>
    public const double VolumeFloor = 0.02;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _indexGate = new();
    private (ConfinedFile.WindowsFileRevision Revision, AssetStoreState State)? _adoptedIndex;

    public string Root(string nodeId) => paths.AssetRoot(CheckedNodeId(nodeId));
    public string FilesFolder(string nodeId) => Load(nodeId).AdoptedFiles ?? PrivateFilesFolder(nodeId);
    public string BlocksFolder(string nodeId) => Path.Combine(Root(nodeId), BlocksFolderName);
    public string StateFile(string nodeId) => Path.Combine(Root(nodeId), StateFileName);

    /// <summary>Tests only: the volume's free and total bytes (default: the volume that holds the root).</summary>
    internal Func<string, (long Free, long Total)>? VolumeOverride { get; init; }

    /// <summary>The folder names of a pairing's <c>files</c> folder below the node's data folder.</summary>
    private static string[] Below(string nodeId) => [NodePaths.AssetsFolderName, CheckedNodeId(nodeId), FilesFolderName];

    /// <summary>The folder names of a pairing's <c>blocks</c> folder below the node's data folder.</summary>
    private static string[] BlocksBelow(string nodeId) => [NodePaths.AssetsFolderName, CheckedNodeId(nodeId), BlocksFolderName];

    /// <summary>Opens a stored file by handle, confined below the node's data folder (<see cref="ConfinedFile"/>).</summary>
    public ConfinedFile OpenConfined(string nodeId, string assetId) => OpenConfined(nodeId, assetId, Load(nodeId));

    internal ConfinedFile OpenConfined(string nodeId, string assetId, AssetStoreState state)
    {
        var (trustedBase, below) = FilesLocation(nodeId, state);
        return ConfinedFile.Open(trustedBase, below, assetId);
    }

    /// <summary>A write's staged file (<see cref="AssetStoreHost.TemporaryName"/>), opened by handle with the files' confinement.</summary>
    public ConfinedFile OpenStaged(string nodeId, string assetId, long generation)
    {
        var (trustedBase, below) = FilesLocation(nodeId, Load(nodeId));
        return ConfinedFile.OpenStaged(trustedBase, below, assetId, generation);
    }

    /// <summary>The pairing's <c>files</c> folder, held for writes (<see cref="ConfinedFolder"/>).</summary>
    public ConfinedFolder OpenFolder(string nodeId)
    {
        var (trustedBase, below) = FilesLocation(nodeId, Load(nodeId));
        return ConfinedFolder.Open(trustedBase, below);
    }

    /// <summary>
    /// Opens the block list kept for <paramref name="assetId"/> by handle, with the confinement of the files
    /// (<see cref="ConfinedFile"/>): <see cref="AssetErrors.Missing"/> when there is none (or no <c>blocks</c> folder).
    /// </summary>
    public ConfinedFile OpenBlockList(string nodeId, string assetId) => ConfinedFile.Open(paths.Data, BlocksBelow(nodeId), assetId);

    /// <summary>
    /// The pairing's <c>blocks</c> folder, held for writes (<see cref="ConfinedFolder"/>). A store turned on before large
    /// media M1 has none yet: it is created owner-only (nothing is created where a name, a link included, already is).
    /// </summary>
    public ConfinedFolder OpenBlocksFolder(string nodeId)
    {
        var folder = BlocksFolder(nodeId);
        if (!Directory.Exists(folder) && !File.Exists(folder) && new FileInfo(folder).LinkTarget is null && Directory.Exists(Root(nodeId)))
            CreatePrivateFolder(folder);
        return ConfinedFolder.Open(paths.Data, BlocksBelow(nodeId));
    }

    /// <summary>
    /// Keeps <paramref name="hashList"/> as <paramref name="assetId"/>'s block list in the held <c>blocks</c> folder: a
    /// new temporary file (a name no asset id can have), written, flushed to the disk, renamed over the id (a newer
    /// generation replaces the older list). The temporary file is deleted on any failure.
    /// </summary>
    public static void KeepBlockList(ConfinedFolder blocks, string assetId, long generation, ReadOnlySpan<byte> hashList)
    {
        var temporary = BlockListTemporaryName(assetId, generation);
        blocks.Delete(temporary); // one an interrupted write left
        try
        {
            using (var stream = blocks.CreateNew(temporary))
            {
                stream.Write(hashList);
                stream.Flush(flushToDisk: true);
            }
            blocks.Replace(temporary, assetId);
        }
        catch
        {
            blocks.Delete(temporary);
            throw;
        }
    }

    /// <summary>
    /// The files' convention (<see cref="AssetStoreHost.TemporaryName"/>): a leading dot, never the kernel's asset-id
    /// grammar, so never another asset's list. One write per asset id runs at a time, so it is never another write's.
    /// </summary>
    internal static string BlockListTemporaryName(string assetId, long generation) => AssetStoreHost.TemporaryName(assetId, generation);

    /// <summary>
    /// The state of <paramref name="nodeId"/>'s root; off and empty when there is none. Throws when it is unreadable. The
    /// CLI and the agent both replace it (under <c>store.lock</c>) and read it (mostly without): a read that meets the
    /// other's replace in flight, or a scanner, is waited out (<see cref="TransientFileLocks"/>).
    /// </summary>
    public AssetStoreState Load(string nodeId)
    {
        var file = StateFile(nodeId);
        lock (_indexGate)
        {
            if (!File.Exists(file))
            {
                _adoptedIndex = null;
                return new AssetStoreState { NodeId = nodeId };
            }

            return TransientFileLocks.Retry(() =>
            {
                ConfinedFile.WindowsFileRevision? revision;
                byte[] bytes;
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    // The CLI and agent replace this file atomically. Check the exact opened NTFS object on each
                    // request, so a same-length replacement with an unchanged mtime cannot reuse stale permission.
                    revision = OperatingSystem.IsWindows() ? ConfinedFile.WindowsRevision(stream.SafeFileHandle) : null;
                    if (revision is { } current && _adoptedIndex is { } cached && cached.Revision == current && cached.State.NodeId == nodeId)
                        return cached.State;

                    bytes = new byte[checked((int)stream.Length)];
                    stream.ReadExactly(bytes);
                }

                _adoptedIndex = null;
                var state = JsonSerializer.Deserialize<AssetStoreState>(bytes, Json)
                    ?? throw new InvalidDataException($"{file} is empty.");
                ValidateStoreState(state, nodeId, file);

                var entries = state.Assets as Dictionary<string, StoredAsset>
                    ?? new Dictionary<string, StoredAsset>(state.Assets ?? new Dictionary<string, StoredAsset>(), StringComparer.Ordinal);
                state = state with { Assets = new ReadOnlyDictionary<string, StoredAsset>(entries) };
                if (state.Version == AdoptedStateVersion && revision is { } stamp) _adoptedIndex = (stamp, state);
                return state;
            }, TransientFileLocks.SmallFile);
        }
    }

    private static void ValidateStoreState(AssetStoreState state, string nodeId, string file)
    {
        if (state is not ({ Version: 2, AdoptedFiles: null, AdoptionManifestSha256: null }
                or { Version: AdoptedStateVersion, AdoptedFiles: not null, AdoptionManifestSha256: not null }))
            throw new InvalidDataException($"{file} has an unsupported asset store format.");
        if (state.NodeId != nodeId) throw new InvalidDataException($"{file} belongs to {state.NodeId}.");
    }

    /// <summary>True only while the owner allowed this Leaf's files here; any doubt (unreadable state) is false.</summary>
    public bool IsEnabled(string nodeId)
    {
        try
        {
            return Load(nodeId).Enabled;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                                          or NodeCommandException)
        {
            return false;
        }
    }

    /// <summary>
    /// The owner allows this Leaf's files here, up to <paramref name="quotaBytes"/> (default: a quarter of the root
    /// volume's free space, or the quota it had before). Creates the private root. Enabling again changes only the quota, when one
    /// is given.
    /// </summary>
    public AssetStoreState Enable(string nodeId, long? quotaBytes)
    {
        if (quotaBytes is <= 0) throw new NodeCommandException("usage", "The quota must be more than 0 bytes.", NodeExitCodes.Usage);
        EnsurePrivateRoot(nodeId);
        return Update(nodeId, state =>
        {
            var quota = quotaBytes ?? (state.QuotaBytes > 0 ? state.QuotaBytes : Volume(nodeId).Free / 4);
            return state with { Enabled = true, QuotaBytes = quota, ChangedAt = state.Enabled ? state.ChangedAt : _time.GetUtcNow() };
        });
    }

    /// <summary>The owner turns the store off: every operation is refused from now on; no file is deleted.</summary>
    public AssetStoreState Disable(string nodeId)
    {
        if (!File.Exists(StateFile(nodeId))) return new AssetStoreState { NodeId = nodeId };
        return Update(nodeId, state => state.Enabled ? state with { Enabled = false, ChangedAt = _time.GetUtcNow() } : state);
    }

    /// <summary>The figures the node reports; zeros (and the volume's space) when the store is off or unreadable.</summary>
    public AssetStoreFigures Figures(string nodeId)
    {
        var (free, total) = Volume(nodeId);
        try
        {
            var state = Load(nodeId);
            return new AssetStoreFigures(state.Enabled ? state.QuotaBytes : 0, state.UsedBytes, free, total, state.Assets.Count);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new AssetStoreFigures(0, 0, free, total, 0);
        }
    }

    /// <summary>
    /// Null when <paramref name="size"/> more bytes fit (replacing <paramref name="replacing"/> bytes and with
    /// <paramref name="pending"/> bytes of other writes in flight), else why not.
    /// </summary>
    public string? SpaceProblem(string nodeId, AssetStoreState state, long size, long replacing, long pending)
    {
        if (state.UsedBytes - replacing + pending + size > state.QuotaBytes)
            return $"The {size} bytes would cross this Leaf's quota of {state.QuotaBytes} bytes ({state.UsedBytes} used).";
        var (free, total) = Volume(nodeId);
        if (total > 0 && free - pending - size < (long)(total * VolumeFloor))
            return $"The {size} bytes would leave less than {VolumeFloor:P0} of the volume free.";
        return null;
    }

    /// <summary>
    /// Records a published write: the entry for <paramref name="assetId"/> becomes <paramref name="asset"/>. Refused
    /// (<see cref="AssetErrors.GenerationStale"/>) when a newer generation was recorded meanwhile.
    /// </summary>
    public void RecordWrite(string nodeId, string assetId, StoredAsset asset)
    {
        Update(nodeId, state =>
        {
            if (!state.Enabled) throw new AssetRefusedException(AssetErrors.Withdrawn, "The node's owner turned the store off during the write.");
            if (state.Assets.TryGetValue(assetId, out var stored) && stored.Generation > asset.Generation)
                throw new AssetRefusedException(AssetErrors.GenerationStale, $"Generation {stored.Generation} was stored meanwhile.");
            var assets = new Dictionary<string, StoredAsset>(state.Assets, StringComparer.Ordinal) { [assetId] = asset };
            return state with { Assets = assets };
        });
    }

    /// <summary>
    /// Publishes a write whose staged file <paramref name="temporary"/> (in the held <paramref name="files"/>) was verified,
    /// and records it, in one short step under <c>store.lock</c> (S8 large media M5), so a delete (<see cref="Delete"/>, the
    /// same lock) or the owner turning the store off is ordered entirely before or after it:
    /// <list type="number">
    /// <item>the store is still on (<see cref="AssetErrors.Withdrawn"/>) and holds no newer generation
    /// (<see cref="AssetErrors.GenerationStale"/>): nothing published, the caller deletes its temporary file;</item>
    /// <item>the rename over the id, the published file opened through the confinement at the expected length, the block
    /// list kept, the manifest entry saved;</item>
    /// <item>any failure after the rename withdraws this write's file and block list under the same lock (the manifest is
    /// not changed: an older generation's entry the rename replaced the bytes of then names a missing file, never other
    /// bytes), and is rethrown.</item>
    /// </list>
    /// The full hash ran on the staged file before this (<see cref="OpenStaged"/>), so the lock is never held for it.
    /// </summary>
    public void Publish(string nodeId, string assetId, StoredAsset asset, ConfinedFolder files, string temporary, ConfinedFolder blocks,
        byte[] hashList)
    {
        var root = Root(nodeId);
        if (!Directory.Exists(root)) throw new AssetRefusedException(AssetErrors.Disabled, "This Leaf's store was never turned on here.");
        using var held = Lock(Path.Combine(root, LockFileName));
        var state = Load(nodeId);
        if (!state.Enabled) throw new AssetRefusedException(AssetErrors.Withdrawn, "The node's owner turned the store off during the write.");
        if (state.Assets.TryGetValue(assetId, out var stored))
        {
            if (stored.PendingAdoptionAudit)
                throw new AssetRefusedException(AssetErrors.Busy, "This adopted asset is still being verified. Retry its replacement after the audit.");
            if (stored.Generation > asset.Generation)
                throw new AssetRefusedException(AssetErrors.GenerationStale, $"Generation {stored.Generation} was stored meanwhile.");
        }
        files.Replace(temporary, assetId);
        try
        {
            using (var published = OpenConfined(nodeId, assetId, state))
                if (published.Length != asset.Size)
                    throw new AssetRefusedException(AssetErrors.IntegrityMismatch, "The published file is not the bytes written.");
            KeepBlockList(blocks, assetId, asset.Generation, hashList);
            Save(state with { Assets = new Dictionary<string, StoredAsset>(state.Assets, StringComparer.Ordinal) { [assetId] = asset } });
        }
        catch
        {
            // Withdrawn under the lock: no delete or later write saw the unrecorded file. A file or list that does not go
            // stays named by no entry, as an interrupted write before M5 left one.
            blocks.Delete(assetId);
            files.Delete(assetId);
            throw;
        }
    }

    /// <summary>
    /// The stored id that equals <paramref name="assetId"/> ignoring case but is not it, or null. On a case-insensitive
    /// folder (Windows, a casefolded or mounted Linux volume) the two would be one file, so the manifest never takes a
    /// second one: a write of such an id is refused (<see cref="AssetErrors.IdConflict"/>).
    /// </summary>
    public static string? CaseAlias(AssetStoreState state, string assetId) =>
        state.Assets.Keys.FirstOrDefault(id => !string.Equals(id, assetId, StringComparison.Ordinal)
                                               && string.Equals(id, assetId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Deletes <paramref name="assetId"/> when the store holds exactly <paramref name="generation"/> of it: its block list
    /// (when one was kept), the file, then the entry. False when it holds another generation or none (nothing changes). A
    /// manifest from before <see cref="CaseAlias"/> was enforced may hold two ids that differ only in case: then only the
    /// entry goes, and the file and the list stay, since on a case-insensitive folder they may be the other entry's (that
    /// entry still counts them; its own delete removes them).
    /// </summary>
    public bool Delete(string nodeId, string assetId, long generation)
    {
        var deleted = false;
        Update(nodeId, state =>
        {
            if (!state.Assets.TryGetValue(assetId, out var stored) || stored.Generation != generation) return state;
            if (stored.PendingAdoptionAudit)
                throw new AssetRefusedException(AssetErrors.Busy, "This adopted asset is still being verified. Retry its removal after the audit.");
            if (CaseAlias(state, assetId) is null)
            {
                if (Directory.Exists(BlocksFolder(nodeId)) || new FileInfo(BlocksFolder(nodeId)).LinkTarget is not null)
                    using (var blocks = ConfinedFolder.Open(paths.Data, BlocksBelow(nodeId)))
                        if (!blocks.Delete(assetId))
                            throw new AssetRefusedException(AssetErrors.WriteFailed, "The block list could not be deleted.");
                using (var folder = OpenFolder(nodeId))
                    if (!folder.Delete(assetId))
                        throw new AssetRefusedException(AssetErrors.WriteFailed, "The file could not be deleted.");
            }
            deleted = true;
            var assets = new Dictionary<string, StoredAsset>(state.Assets, StringComparer.Ordinal);
            assets.Remove(assetId);
            return state with { Assets = assets };
        });
        return deleted;
    }

    /// <summary>One read-modify-write of the state under <c>store.lock</c> (exclusive across processes, waited for up to 10 s).</summary>
    public AssetStoreState Update(string nodeId, Func<AssetStoreState, AssetStoreState> change)
    {
        var root = Root(nodeId);
        if (!Directory.Exists(root)) throw new AssetRefusedException(AssetErrors.Disabled, "This Leaf's store was never turned on here.");
        using var held = Lock(Path.Combine(root, LockFileName));
        var state = Load(nodeId);
        var next = change(state);
        if (!ReferenceEquals(next, state)) Save(next);
        return next;
    }

    private static FileStream Lock(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(100);
            }
        }
    }

    private void Save(AssetStoreState state)
    {
        EnsurePrivateRoot(state.NodeId);
        var path = StateFile(state.NodeId);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temporary, options))
                JsonSerializer.Serialize(stream, state, Json);
            DurableFile.Commit(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>Free and total bytes of the volume that holds the pairing's root (the longest mount point containing it).</summary>
    public (long Free, long Total) Volume(string nodeId)
    {
        try { return VolumeAt(Load(nodeId).AdoptedFiles ?? Path.GetFullPath(Root(nodeId))); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return (0, 0);
        }
    }

    private (long Free, long Total) VolumeAt(string root)
    {
        if (VolumeOverride is { } fake) return fake(root);
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var drive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && root.StartsWith(d.RootDirectory.FullName, comparison))
                .OrderByDescending(d => d.RootDirectory.FullName.Length)
                .FirstOrDefault();
            return drive is null ? (0, 0) : (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// Creates the pairing's root and its <c>files</c> and <c>blocks</c> folders, owner-only: on Windows a protected DACL
    /// that grants only the current user (inherited by everything inside), on Linux mode 0700. A root that is a link is refused.
    /// </summary>
    private void EnsurePrivateRoot(string nodeId)
    {
        var root = Root(nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        foreach (var folder in new[] { root, PrivateFilesFolder(nodeId), BlocksFolder(nodeId) })
        {
            var existing = new DirectoryInfo(folder);
            if (existing.Exists && (existing.LinkTarget is not null || (existing.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new NodeCommandException("asset_root_link", $"{folder} is a link; the asset root must be a plain folder.", NodeExitCodes.Refused);
            if (OperatingSystem.IsWindows())
            {
                if (folder == root)
                {
                    var security = OwnerOnly();
                    if (existing.Exists)
                    {
                        // Reapplying an unchanged inheritable DACL walks all block sidecars.
                        var expected = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                        var actual = existing.GetAccessControl(AccessControlSections.Access)
                            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                        if (!string.Equals(actual, expected, StringComparison.Ordinal))
                            existing.SetAccessControl(security);
                    }
                    else existing.Create(security);
                }
                else
                {
                    Directory.CreateDirectory(folder); // inherits the root's owner-only DACL
                }
            }
            else
            {
                const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Directory.CreateDirectory(folder, Private);
                File.SetUnixFileMode(folder, Private);
            }
        }
    }

    /// <summary>A folder inside the private root: on Windows it inherits the root's owner-only DACL, on Linux 0700.</summary>
    private static void CreatePrivateFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
            return;
        }
        const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(folder, Private);
        File.SetUnixFileMode(folder, Private);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static DirectorySecurity OwnerOnly()
    {
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No current Windows user.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static string CheckedNodeId(string nodeId) =>
        nodeId is { Length: > 0 and <= 128 } && nodeId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? nodeId
            : throw new NodeCommandException("bad_state", "The pairing's node id cannot name an asset root.", NodeExitCodes.Configuration);
}
