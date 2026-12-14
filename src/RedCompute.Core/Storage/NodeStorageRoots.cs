using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace RedCompute.Core.Storage;

public enum NodeStorageRootKind { Anchor, Data, AssetStore, AdoptedAssets, WorkspaceMount, WorkspaceRecovery, ScratchMetadata, Compute }

public sealed record NodeProtectedStorageRoot(NodeStorageRootKind Kind, string Path);

/// <summary>Reads the worker's local destinations, including retained workspace locations and adopted asset custody.</summary>
public static class NodeStorageRoots
{
    public const string StateFileName = "node-storage.json";

    public static IReadOnlyList<NodeProtectedStorageRoot> Read(string anchor, string? effectiveData = null)
    {
        anchor = FullPath(anchor);
        var roots = new List<NodeProtectedStorageRoot> { new(NodeStorageRootKind.Anchor, anchor) };
        using var placement = ReadOptional(Path.Combine(anchor, StateFileName));
        string? configuredData = null;
        if (placement is not null)
        {
            var state = placement.RootElement;
            if (state.TryGetProperty("dataRoot", out var value) && value.ValueKind != JsonValueKind.Null)
                configuredData = FullPath(value.GetString());
            if (state.TryGetProperty("workspaceLocations", out var locations))
            {
                foreach (var location in locations.EnumerateArray())
                {
                    roots.Add(new(NodeStorageRootKind.WorkspaceMount, FullPath(location.GetProperty("mountRoot").GetString())));
                    roots.Add(new(NodeStorageRootKind.WorkspaceRecovery, FullPath(location.GetProperty("recoveryRoot").GetString())));
                }
            }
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
        var parent = Directory.GetParent(full)?.Parent?.FullName
            ?? throw new IOException("The storage anchor has no safe location for its reservation.");
        var normalized = OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        var slot = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        var path = Path.Combine(parent, ".leaf-node-storage-" + slot + ".lock");
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("The storage reservation is a link.");
        return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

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
