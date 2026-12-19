using System.Text.Json;

namespace RedCompute.Core.Storage;

public sealed partial class LeafNodeScratch
{
    private const string AllocationIdentityFile = ".leaf-node-scratch-allocation";

    private sealed record Retirement(string Directory, DateTimeOffset ExpiresAt, string Identity);

    private static FileStream LockAllocation(string receipt) => TransientFileLocks.Retry(
        () => File.Open(receipt + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
        TransientFileLocks.SmallFile);

    private static string ProcessLeasePath(string directory, string key)
        => Path.Combine(Path.GetDirectoryName(directory)!, ProcessLeaseDirectory, key);

    private static Retirement? ReadRetirement(string receipt)
    {
        string contents;
        try { contents = ReadText(receipt + ".terminal"); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        return JsonSerializer.Deserialize<Retirement>(contents, Json) ?? throw new IOException("Invalid scratch retirement.");
    }

    private static void ThrowIfRetired(string receipt)
    {
        if (ReadRetirement(receipt) is not null)
            throw new IOException("This node scratch allocation has retired.");
    }

    public bool IsRetired(string nodeId, string runtimeId, string logicalId, long generation)
        => ReadRetirement(Location(nodeId, runtimeId, logicalId, generation).Receipt) is not null;

    /// <summary>Checks that an explicit finalization can associate this process with a tracked allocation.</summary>
    public bool CanRecordRetirement(string nodeId, string runtimeId, string logicalId, long generation)
    {
        var (key, receipt) = Location(nodeId, runtimeId, logicalId, generation);
        if (!Directory.Exists(Receipts)) return false;
        using var allocationLock = LockAllocation(receipt);
        return ReadRetirement(receipt) is not null || ReadRetirementCandidate(receipt, key) is not null;
    }

    /// <summary>Records the exact allocation closed by an authenticated terminal binding decision.</summary>
    public bool RecordRetirement(string nodeId, string runtimeId, string logicalId, long generation, DateTimeOffset expiresAt)
    {
        var (key, receipt) = Location(nodeId, runtimeId, logicalId, generation);
        if (!Directory.Exists(Receipts)) return false;
        using var allocationLock = LockAllocation(receipt);
        if (ReadRetirement(receipt) is not null) return true;
        if (ReadRetirementCandidate(receipt, key) is not { } candidate) return false;

        DurableFile.WriteAllText(receipt + ".terminal", JsonSerializer.Serialize(new Retirement(candidate.Directory, expiresAt, candidate.Identity), Json),
            UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return true;
    }

    private static (string Directory, string Identity)? ReadRetirementCandidate(string receipt, string key)
    {
        if (ReadAllocation(receipt) is not { } directory) return null;
        CheckDirectoryTree(directory);
        var lease = ProcessLeasePath(directory, key);
        var leaseDirectory = Path.GetDirectoryName(lease)!;
        if (!Directory.Exists(leaseDirectory)) return null;
        CheckDirectoryTree(leaseDirectory);
        if (!RegularFile(lease) || !RegularFile(lease + ".tracked")) return null;
        var identity = ReadText(lease + ".tracked");
        return Guid.TryParseExact(identity, "N", out _) && MatchesIdentity(directory, identity) ? (directory, identity) : null;
    }

    /// <summary>Reclaims one due terminal allocation under its exclusive provider writer lease.</summary>
    public bool TryExpire(string nodeId, string runtimeId, string logicalId, long generation, DateTimeOffset now)
    {
        var (key, receipt) = Location(nodeId, runtimeId, logicalId, generation);
        if (!Directory.Exists(Receipts)) return false;
        try
        {
            using var reservation = NodeStorageRoots.Reserve(Anchor);
            using var allocationLock = LockAllocation(receipt);
            if (ReadRetirement(receipt) is not { } terminal || terminal.ExpiresAt > now
                || ReadAllocation(receipt) is not { } directory || terminal.Directory != directory)
                return false;
            var root = Path.GetDirectoryName(directory)!;
            CheckDirectoryTree(root);
            var lease = ProcessLeasePath(directory, key);
            var leases = Path.GetDirectoryName(lease)!;
            CheckDirectoryTree(leases);
            if (!RegularFile(lease) || !RegularFile(lease + ".tracked")
                || !Guid.TryParseExact(terminal.Identity, "N", out _) || ReadText(lease + ".tracked") != terminal.Identity)
                return false;
            using var writerFence = File.Open(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (Directory.EnumerateFileSystemEntries(leases, key + ".*.writer").Any()) return false;

            var quarantine = Path.Combine(root, ".leaf-node-scratch-retired");
            var retired = Path.Combine(quarantine, SessionPrefix + key);
            // Old releases could place another Scratch root inside a live allocation.
            if (NodeStorageRoots.Contains(directory, Root) || NodeStorageRoots.Contains(retired, Root))
                return false;
            foreach (var location in NodeStorageRoots.Read(Anchor, nodeData))
            {
                if (location.Kind is NodeStorageRootKind.Data or NodeStorageRootKind.Anchor
                    && NodeStorageRoots.Contains(location.Path, directory) && !NodeStorageRoots.Contains(directory, location.Path)
                    && NodeStorageRoots.Contains(location.Path, retired) && !NodeStorageRoots.Contains(retired, location.Path))
                    continue;
                if (NodeStorageRoots.Overlaps(directory, location.Path) || NodeStorageRoots.Overlaps(retired, location.Path))
                    return false;
            }
            var hasAllocation = DirectoryEntryExists(directory);
            var hasRetired = DirectoryEntryExists(retired);
            var reclaimed = receipt + ".reclaimed";
            if (RegularFile(reclaimed))
                return !hasAllocation && ReadText(reclaimed) == terminal.Identity
                    && FinishReclaim(retired, terminal.Identity);
            if (hasAllocation && hasRetired) return false;
            if (hasAllocation)
            {
                CheckDirectoryTree(directory);
                if (!MatchesIdentity(directory, terminal.Identity) || !ContainsOnlyRegularEntries(directory)) return false;
                CreatePrivateDirectory(quarantine);
                CheckDirectoryTree(quarantine);
                // A session's files were written just before: the indexer or antivirus may still have one open for a moment,
                // and Windows refuses to rename a folder while any file in it is open. Waited out for a bounded time.
                TransientFileLocks.Retry(() => Directory.Move(directory, retired), TransientFileLocks.Folder);
            }
            else if (!hasRetired)
            {
                return false;
            }

            CheckDirectoryTree(retired);
            if (!MatchesIdentity(retired, terminal.Identity) || !ContainsOnlyRegularEntries(retired)) return false;
            foreach (var entry in Directory.EnumerateFileSystemEntries(retired))
            {
                if (Path.GetFileName(entry).Equals(AllocationIdentityFile,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    continue;
                if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                    TransientFileLocks.Retry(() => Directory.Delete(entry, recursive: true), TransientFileLocks.Folder);
                else
                    TransientFileLocks.Retry(() => File.Delete(entry), TransientFileLocks.SmallFile);
            }
            DurableFile.WriteAllText(reclaimed, terminal.Identity, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return FinishReclaim(retired, terminal.Identity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException
                                      or InvalidOperationException or KeyNotFoundException or InvalidDataException)
        {
            return false; // An ambiguous path or writer retains the allocation.
        }
    }

    private static bool MatchesIdentity(string directory, string identity)
    {
        var path = Path.Combine(directory, AllocationIdentityFile);
        return RegularFile(path) && ReadText(path) == identity;
    }

    private static bool FinishReclaim(string directory, string identity)
    {
        if (!DirectoryEntryExists(directory)) return true;
        CheckDirectoryTree(directory);
        var entries = Directory.GetFileSystemEntries(directory);
        if (entries.Length != 0)
        {
            if (entries.Length != 1 || !MatchesIdentity(directory, identity)) return false;
            TransientFileLocks.Retry(() => File.Delete(Path.Combine(directory, AllocationIdentityFile)), TransientFileLocks.SmallFile);
        }
        TransientFileLocks.Retry(() => Directory.Delete(directory), TransientFileLocks.Folder);
        return true;
    }

    private static bool RegularFile(string path)
    {
        try { return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool DirectoryEntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool ContainsOnlyRegularEntries(string directory)
    {
        if (NodeStorageRoots.HasNestedMount(directory)) return false;
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var parent))
            foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                // A nested allocation has its own identity and writer fence.
                if (parent != directory && Path.GetFileName(entry) == AllocationIdentityFile) return false;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        return true;
    }

    /// <summary>Records a writer before launch. An unconfirmed exit leaves durable evidence.</summary>
    public static ScratchProcessUse? TrackProcessUse(string? directory)
    {
        var lease = OpenProcessLease(directory);
        if (lease is null) return null;
        try
        {
            if (!Directory.Exists(directory)) throw new IOException("The node scratch allocation is unavailable.");
            var evidence = RegularFile(lease.Name + ".tracked")
                ? $"{lease.Name}.{Guid.NewGuid():N}.writer"
                : null;
            if (evidence is not null)
                DurableFile.WriteAllText(evidence, "1", UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return new ScratchProcessUse(lease, evidence);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public sealed class ScratchProcessUse : IDisposable
    {
        private readonly FileStream _lease;
        private readonly string? _evidence;
        private int _released;

        internal ScratchProcessUse(FileStream lease, string? evidence) => (_lease, _evidence) = (lease, evidence);

        public void Complete(bool confirmed)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            try
            {
                if (confirmed && _evidence is not null) File.Delete(_evidence);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            finally { _lease.Dispose(); }
        }

        public void Dispose() => Complete(confirmed: false);
    }
}
