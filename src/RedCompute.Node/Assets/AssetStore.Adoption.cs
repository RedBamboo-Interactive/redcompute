using System.Collections.Concurrent;
using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

internal sealed record AssetAdoptionMember(string AssetId, long Generation, long Size, string Sha256, string? BlockListRoot = null);
internal sealed record FencedAssetAdoptionInventory(int Version, List<AssetAdoptionMember> Assets);
internal sealed record AssetAdoptionManifest(int Version, string NodeId, string LeafInstallId, List<AssetAdoptionMember> Assets);

public sealed partial class AssetStore
{
    private string PrivateFilesFolder(string nodeId) => Path.Combine(Root(nodeId), FilesFolderName);

    private (string Base, string[] Below) FilesLocation(string nodeId, AssetStoreState state)
    {
        if (state.NodeId != nodeId) throw new InvalidDataException("The enrolled asset store belongs to another pairing.");
        if (state.AdoptedFiles is not { } adopted) return (paths.Data, Below(nodeId));
        return AdoptedLocation(adopted);
    }

    private static (string Base, string[] Below) AdoptedLocation(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetDirectoryName(path) is not { Length: > 0 } parent
            || !ConfinedFile.IsPlainName(Path.GetFileName(path)) || Path.GetFullPath(path) != path)
            throw new AssetRefusedException(AssetErrors.UnsafePath, "The adopted asset folder must be a named absolute directory.");
        return (parent, [Path.GetFileName(path)]);
    }

    /// <summary>
    /// Forgets a prepared adoption that never paired (a transfer aborted before its grant): the reserved node id's private
    /// root goes (its manifest and block lists, which name the original folder), and only when it is exactly such a store:
    /// never enabled, adopting a folder outside the root, nothing in its own <c>files</c>. The original folder is never
    /// touched. True when something was removed.
    /// </summary>
    internal bool DiscardPreparedAdoption(string nodeId)
    {
        var root = Root(nodeId);
        if (!Directory.Exists(root)) return false;
        var state = Load(nodeId);
        var files = PrivateFilesFolder(nodeId);
        if (state is not { Enabled: false, AdoptedFiles: { } adopted } || IsWithin(adopted, root)
            || Directory.Exists(files) && Directory.EnumerateFileSystemEntries(files).Any())
            throw new InvalidDataException("This asset store is not an unpaired prepared adoption; nothing was removed.");
        var entry = new DirectoryInfo(root);
        if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The prepared adoption's root is a link; nothing was removed.");
        lock (_indexGate) _adoptedIndex = null;
        Directory.Delete(root, recursive: true);
        return true;
    }

    private static bool IsWithin(string path, string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return full.Equals(root, comparison) || full.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>
    /// Locally authorized enrollment of existing bytes. The asset payload stays at its original path. Only metadata and block hashes
    /// are written into the pairing's private store. A failed scan does not expose the folder through the pairing.
    /// </summary>
    internal Task<AssetStoreState> AdoptAsync(string nodeId, string installId, string folder, string manifestFile,
        string manifestSha256, long? quota, CancellationToken ct)
        => AdoptAsync(nodeId, folder, manifestFile, manifestSha256, quota, enable: true, async (input, token) =>
        {
            var manifest = await JsonSerializer.DeserializeAsync<AssetAdoptionManifest>(input, Json, token);
            if (manifest is not { Version: 1, Assets.Count: > 0 } || manifest.NodeId != nodeId || manifest.LeafInstallId != installId)
                throw new InvalidDataException("The adoption inventory names a different pairing or protocol version.");
            return manifest.Assets;
        }, ct);

    internal Task<AssetStoreState> PrepareAdoptionAsync(string nodeId, string folder, string manifestFile,
        MoveAdoptionCatalogue catalogue, long? quota, CancellationToken ct, string? warmCatalogueSha256 = null)
        => AdoptAsync(nodeId, folder, manifestFile, catalogue.Sha256, quota, enable: false, async (input, token) =>
        {
            if (input.Length != catalogue.CatalogueBytes)
                throw new InvalidDataException("The adoption catalogue has a different byte length.");
            var inventory = await JsonSerializer.DeserializeAsync<FencedAssetAdoptionInventory>(input, Json, token);
            if (inventory is not { Version: 1, Assets.Count: > 0 } || inventory.Assets.Count != catalogue.AssetCount
                || inventory.Assets.Any(member => member is null || member.Size is < 0 or > (4L << 30))
                || inventory.Assets.Sum(member => member.Size) != catalogue.AssetBytes)
                throw new InvalidDataException("The adoption catalogue has different file or byte totals.");
            return inventory.Assets;
        }, ct, warmCatalogueSha256);

    private async Task<AssetStoreState> AdoptAsync(string nodeId, string folder, string manifestFile,
        string manifestSha256, long? quota, bool enable, Func<FileStream, CancellationToken, Task<List<AssetAdoptionMember>>> read,
        CancellationToken ct, string? warmCatalogueSha256 = null)
    {
        if (!AssetIds.IsSha256(manifestSha256) || quota is <= 0)
            throw new InvalidDataException("Adoption needs the signed inventory SHA-256 and a positive quota.");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var (trustedBase, below) = AdoptedLocation(path);
        var privateRoot = Path.GetFullPath(Root(nodeId));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (privateRoot.Equals(path, comparison) || privateRoot.StartsWith(path + Path.DirectorySeparatorChar, comparison)
            || path.StartsWith(privateRoot + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("Adoption needs the original asset folder outside the node's private store.");

        await using var input = new FileStream(manifestFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 512L * 1024 * 1024)
            throw new InvalidDataException("The adoption inventory is larger than supported.");
        var actual = await SHA256.HashDataAsync(input, ct);
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(manifestSha256)))
            throw new InvalidDataException("The adoption inventory SHA-256 does not match the move manifest.");
        input.Position = 0;
        var members = await read(input, ct);
        var enrolled = new Dictionary<string, AssetAdoptionMember>(members.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
            if (member is null || !AssetIds.IsAssetId(member.AssetId) || !AssetIds.IsSha256(member.Sha256)
                || member.Generation <= 0 || member.Size < 0 || !enrolled.TryAdd(member.AssetId, member))
                throw new InvalidDataException("The adoption inventory includes a malformed, duplicate or case-colliding asset.");

        if (!Directory.Exists(paths.Anchor)) CreatePrivateFolder(paths.Anchor);
        using var reservation = RedCompute.Core.Storage.NodeStorageRoots.Reserve(paths.Anchor);
        EnsurePrivateRoot(nodeId);
        using var held = Lock(Path.Combine(privateRoot, LockFileName));
        var current = Load(nodeId);
        var matches = current.AdoptedFiles == path && current.AdoptionManifestSha256 == manifestSha256;
        if (matches && enable) return current;
        var reuseWarm = warmCatalogueSha256 is not null && current.AdoptedFiles == path
            && (matches || current.AdoptionManifestSha256 == warmCatalogueSha256);
        if (current.Enabled || !matches && !reuseWarm && (current.Assets.Count != 0 || current.AdoptedFiles is not null))
            throw new InvalidDataException("Adoption requires an unused, disabled store for this pairing.");
        if (warmCatalogueSha256 is not null && !reuseWarm)
            throw new InvalidDataException("The source PC has no matching verified warm store.");
        if (reuseWarm)
        {
            var pendingFiles = 0;
            var pendingBytes = 0L;
            foreach (var member in members.Where(member => Existing(member) is null))
            {
                if (++pendingFiles > 64 || member.Size > (128L << 20) - pendingBytes)
                    throw new InvalidDataException("The source PC needs a refreshed warm store for this asset delta.");
                pendingBytes += member.Size;
            }
        }

        using var original = ConfinedFolder.Open(trustedBase, below);
        using var blocks = OpenBlocksFolder(nodeId);
        var entries = new ConcurrentDictionary<string, StoredAsset>(StringComparer.Ordinal);
        var workers = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8),
        };
        await Parallel.ForEachAsync(Directory.EnumerateFileSystemEntries(path), workers, (file, token) =>
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (!enrolled.TryGetValue(name, out var member) || member.AssetId != name)
                throw new InvalidDataException("The existing asset folder does not match the enrolled inventory exactly.");
            if (reuseWarm && Existing(member) is { } verified)
            {
                if (!entries.TryAdd(name, verified with { Generation = member.Generation, PendingAdoptionAudit = true }))
                    throw new InvalidDataException("The original asset folder contains a duplicate enrolled file.");
                return ValueTask.CompletedTask;
            }
            using var opened = ConfinedFile.Open(trustedBase, below, name);
            if (opened.Length != member.Size)
                throw new InvalidDataException($"The size of asset {name} differs from its signed inventory.");

            // Small assets need only one short block buffer. Each worker owns its read buffer
            // and its file's sidecar. The store is still disabled until they all finish.
            var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(member.Size, 1, AssetBlocks.BlockSize));
            try
            {
                var hashes = VerifyAdoptedFile(opened, member, buffer, token);
                var root = AssetBlocks.Root(AssetBlocks.BlockSize, member.Size, hashes);
                KeepBlockList(blocks, name, member.Generation, hashes);
                if (!entries.TryAdd(name, new StoredAsset(member.Generation, member.Size, member.Sha256,
                        _time.GetUtcNow(), AssetBlocks.BlockSize, root, PendingAdoptionAudit: reuseWarm)))
                    throw new InvalidDataException("The original asset folder contains a duplicate enrolled file.");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
            return ValueTask.CompletedTask;
        });
        if (entries.Count != enrolled.Count)
            throw new InvalidDataException("The existing asset folder is missing enrolled files.");

        var used = entries.Values.Sum(asset => asset.Size);
        var allowed = quota ?? checked(used + VolumeAt(path).Free / 4);
        if (allowed < used)
            throw new InvalidDataException("The quota is smaller than the existing enrolled asset set.");
        var adopted = current with
        {
            Version = AdoptedStateVersion, Enabled = enable, QuotaBytes = allowed, ChangedAt = _time.GetUtcNow(), Assets = new Dictionary<string, StoredAsset>(entries, StringComparer.Ordinal),
            AdoptedFiles = path, AdoptionManifestSha256 = manifestSha256,
        };
        Save(adopted);
        return adopted;

        StoredAsset? Existing(AssetAdoptionMember member)
            => current.Assets.TryGetValue(member.AssetId, out var previous)
                && previous.Size == member.Size && previous.Sha256 == member.Sha256
                && previous.Generation <= member.Generation && previous.BlockSize == AssetBlocks.BlockSize
                && (member.BlockListRoot is null || member.BlockListRoot == previous.BlockListRoot)
                ? previous : null;
    }

    private static byte[] VerifyAdoptedFile(ConfinedFile opened, AssetAdoptionMember expected, byte[] buffer, CancellationToken ct)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var hashes = new byte[checked((int)AssetBlocks.ListBytes(expected.Size))];
        var offset = 0L;
        for (var index = 0; offset < expected.Size; index++)
        {
            ct.ThrowIfCancellationRequested();
            var size = (int)Math.Min(AssetBlocks.BlockSize, expected.Size - offset);
            var block = buffer.AsSpan(0, size);
            for (var read = 0; read < size;)
            {
                var next = opened.ReadAt(block[read..], offset + read);
                if (next <= 0) throw new EndOfStreamException("An enrolled asset changed during adoption.");
                read += next;
            }
            digest.AppendData(block);
            SHA256.HashData(block, hashes.AsSpan(index * AssetBlocks.HashBytes, AssetBlocks.HashBytes));
            offset += size;
        }
        if (!CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(), Convert.FromHexString(expected.Sha256)))
            throw new InvalidDataException($"The SHA-256 of asset {expected.AssetId} differs from its signed inventory.");
        return hashes;
    }
}
