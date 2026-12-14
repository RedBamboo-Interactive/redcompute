using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace RedCompute.Core.Storage;

/// <summary>Node-local scratch settings and allocation receipts shared by Leaf Node and its session runtime.</summary>
public sealed partial class LeafNodeScratch(string nodeData, string? storageAnchor = null)
{
    private const string SessionPrefix = "session-";
    private const string ProcessLeaseDirectory = ".leaf-node-scratch-leases";
    private const UnixFileMode OwnerDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string Anchor => storageAnchor ?? nodeData;
    private string Settings => Path.Combine(nodeData, "scratch-location.json");
    private string Receipts => Path.Combine(nodeData, "scratch-allocations");

    public string Root
    {
        get
        {
            string? selected;
            try { selected = JsonSerializer.Deserialize<string>(ReadText(Settings), Json); }
            catch (FileNotFoundException) { return Path.Combine(nodeData, "scratch"); }
            catch (DirectoryNotFoundException) { return Path.Combine(nodeData, "scratch"); }
            return ValidateRoot(selected);
        }
    }

    /// <summary>Persists the root for future allocations. Existing allocations keep their recorded root.</summary>
    public string SetRoot(string location)
    {
        var root = ValidateRoot(location);
        CreatePrivateDirectory(Anchor);
        using var reservation = NodeStorageRoots.Reserve(Anchor);
        EnsureScratchRoot(root);
        if (RecordedAllocations().Any(unit => NodeStorageRoots.Contains(unit, root)))
            throw new IOException("The new Scratch folder is inside an existing session allocation.");
        // Only create the selected subfolder on an available volume. Existing folder permissions are left alone.
        var parent = Path.GetDirectoryName(root)!;
        CheckDirectoryTree(parent);
        CreatePrivateDirectory(root);
        CheckDirectoryTree(root);
        CheckWritable(root);
        DurableFile.WriteAllText(Settings, JsonSerializer.Serialize(root, Json), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return root;
    }

    private void EnsureScratchRoot(string root)
    {
        foreach (var location in NodeStorageRoots.Read(Anchor, nodeData))
        {
            if (location.Kind is NodeStorageRootKind.Data or NodeStorageRootKind.Anchor
                && NodeStorageRoots.Contains(location.Path, root) && !NodeStorageRoots.Contains(root, location.Path))
                continue;
            if (NodeStorageRoots.Overlaps(root, location.Path))
                throw new IOException($"Scratch overlaps the protected {location.Kind} directory {location.Path}.");
        }
    }

    private IEnumerable<string> RecordedAllocations()
    {
        if (!Directory.Exists(Receipts)) yield break;
        foreach (var receipt in Directory.EnumerateFiles(Receipts, "*.json", SearchOption.TopDirectoryOnly))
            if (ReadAllocation(receipt) is { } directory) yield return directory;
    }

    /// <summary>Allocates one directory per signed session binding. The receipt precedes provider start and survives root changes.</summary>
    public string Prepare(string nodeId, string runtimeId, string logicalId, long generation)
    {
        var (key, receipt) = Location(nodeId, runtimeId, logicalId, generation);
        if (File.Exists(receipt))
        {
            using var existingLock = LockAllocation(receipt);
            if (ReadUsableAllocation(receipt) is { } existing) return existing;
        }

        // Take the location reservation before the allocation lock, matching expiry. An admitted
        // location remains protected until the new allocation receipt becomes visible.
        CreatePrivateDirectory(Anchor);
        using var reservation = NodeStorageRoots.Reserve(Anchor);
        Directory.CreateDirectory(Receipts);
        using var allocationLock = LockAllocation(receipt);
        if (ReadUsableAllocation(receipt) is { } admitted) return admitted;

        var root = ValidateRoot(Root);
        EnsureScratchRoot(root);
        CheckDirectoryTree(Path.GetDirectoryName(root)!);
        CreatePrivateDirectory(root);
        CheckDirectoryTree(root);
        var directory = Path.Combine(root, SessionPrefix + key);
        var fresh = !Directory.Exists(directory);
        CreatePrivateDirectory(directory);
        CheckAvailable(directory);
        var leases = Path.Combine(root, ProcessLeaseDirectory);
        CreatePrivateDirectory(leases);
        CheckDirectoryTree(leases);
        var leasePath = Path.Combine(leases, key);
        if (new FileInfo(leasePath).LinkTarget is not null)
            throw new IOException("The scratch process lease is a link.");
        using (File.Open(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite)) { }
        if (fresh)
        {
            var identity = Guid.NewGuid().ToString("N");
            DurableFile.WriteAllText(Path.Combine(directory, AllocationIdentityFile), identity,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
            DurableFile.WriteAllText(leasePath + ".tracked", identity, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        DurableFile.WriteAllText(receipt, JsonSerializer.Serialize(directory, Json), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return directory;
    }

    /// <summary>Checks the previously allocated directory before resuming a binding. Legacy bindings may have no receipt.</summary>
    public string? ReadActive(string nodeId, string runtimeId, string logicalId, long generation)
    {
        var (_, receipt) = Location(nodeId, runtimeId, logicalId, generation);
        return ReadUsableAllocation(receipt);
    }

    private static string? ReadUsableAllocation(string receipt)
    {
        ThrowIfRetired(receipt);
        var directory = ReadAllocation(receipt);
        if (directory is not null) CheckAvailable(directory);
        return directory;
    }

    /// <summary>Holds an opted-in node allocation while its provider process is using it.</summary>
    public static FileStream? OpenProcessLease(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            return null;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var name = Path.GetFileName(path);
        if (!name.StartsWith(SessionPrefix, StringComparison.Ordinal) || name.Length != SessionPrefix.Length + 64
            || name.AsSpan(SessionPrefix.Length).ContainsAnyExcept("0123456789abcdef"))
            return null;

        var lease = Path.Combine(Path.GetDirectoryName(path)!, ProcessLeaseDirectory, name[SessionPrefix.Length..]);
        try
        {
            return TransientFileLocks.Retry(
                () => File.Open(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite),
                TransientFileLocks.SmallFile);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private (string Key, string Receipt) Location(string nodeId, string runtimeId, string logicalId, long generation)
    {
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { nodeId, runtimeId, logicalId, generation }, Json))).ToLowerInvariant();
        return (key, Path.Combine(Receipts, key + ".json"));
    }

    private static string? ReadAllocation(string receipt)
    {
        string json;
        try { json = ReadText(receipt); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        var directory = ValidateRoot(JsonSerializer.Deserialize<string>(json, Json));
        if (Path.GetFileName(directory) != SessionPrefix + Path.GetFileNameWithoutExtension(receipt))
            throw new IOException("The scratch allocation receipt has an invalid directory.");
        return directory;
    }

    private static string ReadText(string path) =>
        TransientFileLocks.Retry(() => File.ReadAllText(path), TransientFileLocks.SmallFile);

    private static string ValidateRoot(string? location)
    {
        if (string.IsNullOrWhiteSpace(location) || location.Length > 1024 || location.Any(char.IsControl)
            || !Path.IsPathFullyQualified(location))
            throw new ArgumentException("Choose an absolute folder on a local volume.", nameof(location));

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        var volume = Path.GetPathRoot(full)!;
        if (full == volume || OperatingSystem.IsWindows() && (volume.Length != 3 || volume[1] != ':'))
            throw new ArgumentException("Choose a folder inside a local volume.", nameof(location));
        return full;
    }

    private static void CreatePrivateDirectory(string directory)
    {
        if (Directory.Exists(directory)) return;
        // Reject dangling links as well as existing directories whose path was redirected.
        if (new FileInfo(directory).LinkTarget is not null)
            throw new IOException("The scratch directory is a link.");
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new UnauthorizedAccessException("The node has no Windows user.");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(directory).Create(security);
            return;
        }

        Directory.CreateDirectory(directory, OwnerDirectory);
    }

    private static void CheckAvailable(string directory)
    {
        CheckDirectoryTree(directory);
        CheckWritable(directory);
    }

    private static void CheckDirectoryTree(string directory)
    {
        for (DirectoryInfo? current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The scratch location is unavailable or contains a link.");
        }
    }

    private static void CheckWritable(string directory)
    {
        var probe = Path.Combine(directory, ".leaf-scratch-" + Guid.NewGuid().ToString("N"));
        using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
            FileOptions.DeleteOnClose);
        stream.WriteByte(0);
    }
}
