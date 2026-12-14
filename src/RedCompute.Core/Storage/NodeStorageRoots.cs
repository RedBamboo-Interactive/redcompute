using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace RedCompute.Core.Storage;

public enum NodeStorageRootKind { Anchor, Data, AssetStore, AdoptedAssets, WorkspaceMount, WorkspaceRecovery, ScratchMetadata, Compute }

public sealed record NodeProtectedStorageRoot(NodeStorageRootKind Kind, string Path);
public sealed record NodeWorkspaceLocationRecord(string Id, string MountRoot, string RecoveryRoot);
public sealed record NodeStoragePlacementRecord(int Version, long Generation, string? DataRoot,
    string? CurrentWorkspaceLocationId, IReadOnlyList<NodeWorkspaceLocationRecord>? WorkspaceLocations);

/// <summary>Reads the worker's local destinations, including retained workspace locations and adopted asset custody.</summary>
public static class NodeStorageRoots
{
    public const string StateFileName = "node-storage.json";
    public const string ReservationFileName = ".leaf-node-storage.lock";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static NodeStoragePlacementRecord? ReadPlacement(string anchor)
    {
        anchor = FullPath(anchor);
        var placement = ReadPlacementFile(Path.Combine(anchor, StateFileName));
        if (placement is null && Directory.Exists(anchor) && PendingPlacementFiles(anchor).Any())
            throw new InvalidDataException("A previous node storage settings write needs recovery. Run leaf-node storage recover-placement.");
        return placement;
    }

    /// <summary>Publishes an unambiguous interrupted write or archives invalid temps at the owner's request.</summary>
    public static NodeStoragePlacementRecord? RecoverPlacement(string anchor, bool discardInvalid = false)
    {
        anchor = FullPath(anchor);
        using var reservation = Reserve(anchor);
        var published = Path.Combine(anchor, StateFileName);
        if (ReadPlacementFile(published) is { } existing) return existing;

        var temporaries = PendingPlacementFiles(anchor).ToArray();
        if (temporaries.Length == 0) return null;
        var valid = new List<(string Path, NodeStoragePlacementRecord State)>();
        foreach (var path in temporaries)
        {
            try
            {
                if (ReadPlacementFile(path) is { } state) valid.Add((path, state));
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
            {
                // A partial record can be archived explicitly. Unreadable files still refuse recovery.
            }
        }
        if (valid.Count > 1)
            throw new InvalidDataException("Multiple complete Node storage settings are recoverable. Review the files before choosing a placement.");
        if (valid.Count == 1)
        {
            var candidate = valid[0];
            File.Move(candidate.Path, published, overwrite: false);
            DurableFile.SyncDirectory(anchor);
            return candidate.State;
        }
        if (!discardInvalid)
            throw new InvalidDataException("No complete placement record could be recovered. Use --discard-invalid to archive the incomplete records after checking their locations.");
        foreach (var path in temporaries)
            DurableFile.SetAside(path, DateTimeOffset.UtcNow);
        return null;
    }

    private static IEnumerable<string> PendingPlacementFiles(string anchor)
        => Directory.EnumerateFileSystemEntries(anchor, StateFileName + ".*.tmp");

    private static NodeStoragePlacementRecord? ReadPlacementFile(string path)
    {
        using var document = ReadOptional(path);
        if (document is null) return null;
        var state = document.RootElement.Deserialize<NodeStoragePlacementRecord>(Json);
        if (state is not { Version: 1, Generation: > 0 }
            || state.DataRoot is { } data && !IsNormalizedDestination(data))
            throw new InvalidDataException("The node storage settings are invalid.");
        if (state.WorkspaceLocations is { } locations)
        {
            if (locations.Count is < 1 or > 64 || locations.Any(location => location is null
                || !Guid.TryParseExact(location.Id, "N", out _)
                || !IsNormalizedDestination(location.MountRoot) || !IsNormalizedDestination(location.RecoveryRoot))
                || locations.Select(location => location.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != locations.Count
                || locations.All(location => location.Id != state.CurrentWorkspaceLocationId))
                throw new InvalidDataException("The workspace locations are invalid.");
        }
        else if (state.CurrentWorkspaceLocationId is not null)
            throw new InvalidDataException("The current workspace location is missing.");
        return state;
    }

    private static bool IsNormalizedDestination(string? path)
        => path is { Length: > 0 and <= 1024 } && !path.Any(char.IsControl)
            && (!OperatingSystem.IsWindows() || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':'
                && path[2] == Path.DirectorySeparatorChar)
            && Path.IsPathFullyQualified(path) && PathComparer.Equals(path, FullPath(path))
            && !PathComparer.Equals(path, Path.GetPathRoot(path));

    public static IReadOnlyList<NodeProtectedStorageRoot> Read(string anchor, string? effectiveData = null)
    {
        anchor = FullPath(anchor);
        var roots = new List<NodeProtectedStorageRoot> { new(NodeStorageRootKind.Anchor, anchor) };
        var placement = ReadPlacement(anchor);
        var configuredData = placement?.DataRoot;
        foreach (var location in placement?.WorkspaceLocations ?? [])
        {
            roots.Add(new(NodeStorageRootKind.WorkspaceMount, location.MountRoot));
            roots.Add(new(NodeStorageRootKind.WorkspaceRecovery, location.RecoveryRoot));
        }

        foreach (var data in new[] { anchor, effectiveData ?? configuredData ?? anchor, configuredData ?? anchor }.Distinct(PathComparer))
        {
            var full = FullPath(data);
            roots.Add(new(NodeStorageRootKind.Data, full));
            roots.Add(new(NodeStorageRootKind.WorkspaceMount, Path.Combine(full, "workspace-mounts")));
            roots.Add(new(NodeStorageRootKind.WorkspaceRecovery, Path.Combine(full, "workspace-recovery")));
            roots.Add(new(NodeStorageRootKind.ScratchMetadata, Path.Combine(full, "scratch-allocations")));
            roots.Add(new(NodeStorageRootKind.Compute, Path.Combine(full, "compute")));

            var assets = Path.Combine(full, "assets");
            roots.Add(new(NodeStorageRootKind.AssetStore, assets));
            foreach (var pairing in PlainChildFolders(assets))
            {
                using var store = ReadOptional(Path.Combine(pairing, "store.json"));
                if (store is not null && store.RootElement.TryGetProperty("adoptedFiles", out var adopted)
                    && adopted.ValueKind != JsonValueKind.Null)
                    roots.Add(new(NodeStorageRootKind.AdoptedAssets, FullPath(adopted.GetString())));
            }
        }
        return roots.Distinct().ToArray();
    }

    /// <summary>Serializes root assignment and destructive maintenance across the worker and the local CLI.</summary>
    public static IDisposable Reserve(string anchor)
    {
        var full = FullPath(anchor);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The Node storage anchor {full} is missing or unavailable.");
        var path = Path.Combine(full, ReservationFileName);
        var deadline = Environment.TickCount64 + (long)TransientFileLocks.SmallFile.TotalMilliseconds;
        while (true)
        {
            if (new FileInfo(path).LinkTarget is not null)
                throw new IOException("The storage reservation is a link.");
            try
            {
                // Windows keeps the reservation exclusive for reads and writes, while letting uninstall unlink
                // the lock as its final step. Unix can unlink a file while the exclusive lock is held.
                return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);
            }
            catch (IOException error) when (IsReservationContended(error))
            {
                if (Environment.TickCount64 >= deadline)
                    throw new IOException($"Timed out waiting for the Node storage reservation at {full}. Retry after the other operation finishes.", error);
                Thread.Sleep(25);
            }
        }
    }

    private static bool IsReservationContended(IOException error)
        => OperatingSystem.IsWindows() ? TransientFileLocks.IsHeld(error) : error.HResult == 11;

    public static bool Overlaps(string left, string right)
    {
        var a = FullPath(left);
        var b = FullPath(right);
        if (PathsOverlap(a, b)) return true;
        return PathsOverlap(PhysicalLocation(a), PhysicalLocation(b));
    }

    public static bool Contains(string parent, string child)
    {
        var a = FullPath(parent);
        var b = FullPath(child);
        if (Includes(a, b)) return true;
        return Includes(PhysicalLocation(a), PhysicalLocation(b));
    }

    public static bool HasNestedMount(string directory)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(directory)) return false;
        var path = LinuxRealPath(directory);
        return LinuxMounts().Any(row => row.Mount != path && Includes(path, row.Mount));
    }

    public static bool HasAssetCustody(string root)
    {
        foreach (var pairing in PlainChildFolders(root))
        {
            using var store = ReadOptional(Path.Combine(pairing, "store.json"));
            if (store is not null && store.RootElement.TryGetProperty("assets", out var assets) && assets.EnumerateObject().Any())
                return true;
            if (PlainDirectory(Path.Combine(pairing, "files"))
                && Directory.EnumerateFileSystemEntries(Path.Combine(pairing, "files")).Any())
                return true;
        }
        return false;
    }

    public static bool HasWorkspaceDrafts(string root)
    {
        if (!PlainDirectory(root)) return false;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Workspace recovery contains a link.");
            if ((attributes & FileAttributes.Directory) == 0 || HasWorkspaceDrafts(entry)) return true;
        }
        return false;
    }

    private static JsonDocument? ReadOptional(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A storage location record is a link.");
            using var stream = File.OpenRead(path);
            return JsonDocument.Parse(stream);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static IEnumerable<string> PlainChildFolders(string root)
    {
        if (!PlainDirectory(root)) yield break;
        foreach (var child in Directory.EnumerateDirectories(root))
            if (PlainDirectory(child)) yield return child;
    }

    private static bool PlainDirectory(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                throw new IOException($"Expected an ordinary storage directory at {directory}.");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string FullPath(string? path)
        => path is not null && Path.IsPathFullyQualified(path)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
            : throw new IOException("A protected storage location needs an absolute path.");

    private static bool PathsOverlap(string left, string right) => Includes(left, right) || Includes(right, left);

    private static bool Includes(string parent, string child)
        => PathComparer.Equals(parent, child) || child.StartsWith(
            Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string PhysicalLocation(string path)
    {
        var ancestor = path;
        while (!Directory.Exists(ancestor))
        {
            try { _ = File.GetAttributes(ancestor); throw new IOException($"Cannot verify the directory {ancestor}."); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            ancestor = Path.GetDirectoryName(ancestor) ?? throw new IOException($"Cannot verify the location {path}.");
        }
        var suffix = Path.GetRelativePath(ancestor, path);
        if (OperatingSystem.IsWindows())
        {
            using var folder = CreateFileW(ancestor.StartsWith(@"\\?\", StringComparison.Ordinal) ? ancestor
                : ancestor.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + ancestor[2..] : @"\\?\" + ancestor,
                0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (folder.IsInvalid) throw new IOException($"Cannot identify {ancestor}.");
            var final = new StringBuilder(512);
            var bytes = GetFinalPathNameByHandleW(folder, final, (uint)final.Capacity, 0);
            if (bytes >= final.Capacity)
            {
                final.EnsureCapacity(checked((int)bytes + 1));
                bytes = GetFinalPathNameByHandleW(folder, final, (uint)final.Capacity, 0);
            }
            if (bytes == 0 || bytes >= final.Capacity) throw new IOException($"Cannot identify {ancestor}.");
            return FullPath(Path.Combine(final.ToString(), suffix));
        }

        if (!OperatingSystem.IsLinux()) throw new IOException("This platform cannot verify storage directory identity.");
        var canonical = LinuxRealPath(ancestor);
        var mount = LinuxMounts().Where(row => Includes(row.Mount, canonical)).OrderBy(row => row.Mount.Length).LastOrDefault();
        if (mount.Mount is null) throw new IOException($"Cannot verify the mount for {ancestor}.");
        var relative = Path.GetRelativePath(mount.Mount, canonical);
        var onDevice = FullPath(Path.Combine(mount.Root, relative, suffix));
        return "/" + mount.Device + onDevice;
    }

    private static string LinuxRealPath(string path)
    {
        var pointer = RealPath(path, IntPtr.Zero);
        if (pointer == IntPtr.Zero) throw new IOException($"Cannot identify {path}.");
        try { return Marshal.PtrToStringUTF8(pointer) ?? throw new IOException($"Cannot identify {path}."); }
        finally { Free(pointer); }
    }

    private static IEnumerable<(string Device, string Root, string Mount)> LinuxMounts()
        => File.ReadLines("/proc/self/mountinfo").Select(line => line.Split(' '))
            .Where(fields => fields.Length > 6)
            .Select(fields => (fields[2], DecodeMount(fields[3]), DecodeMount(fields[4])));

    private static string DecodeMount(string path)
        => path.Replace(@"\040", " ").Replace(@"\011", "\t").Replace(@"\012", "\n").Replace(@"\134", "\\");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle folder, StringBuilder final, uint capacity, uint flags);

    [DllImport("libc", EntryPoint = "realpath")]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);
}
