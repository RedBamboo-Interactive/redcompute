using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RedCompute.Core.Storage;
using RedCompute.Node.Assets;
using RedCompute.Node.Control;
using RedCompute.NodeLink.Workspaces;

namespace RedCompute.Node;

internal sealed record NodeWorkspaceLocation(string Id, string MountRoot, string RecoveryRoot);

internal sealed record NodeStoragePlacement([property: JsonRequired] int Version = 1,
    [property: JsonRequired] long Generation = 0, string? DataRoot = null,
    string? CurrentWorkspaceLocationId = null, IReadOnlyList<NodeWorkspaceLocation>? WorkspaceLocations = null)
{
    private const string SettingsName = NodeStorageRoots.StateFileName;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string SettingsPath(NodePaths paths) => Path.Combine(paths.Anchor, SettingsName);

    internal static NodeStoragePlacement Read(NodePaths paths)
    {
        var settings = SettingsPath(paths);
        try
        {
            _ = File.GetAttributes(settings);
            RefuseRedirected(settings);
            var bytes = TransientFileLocks.Retry(() => File.ReadAllBytes(settings), TransientFileLocks.SmallFile);
            var state = JsonSerializer.Deserialize<NodeStoragePlacement>(bytes, NodeStateStore.Json);
            if (state is not { Version: 1, Generation: >= 1 }
                || state.DataRoot is { } data && !string.Equals(data, Normalize(data), PathComparison))
                throw new InvalidDataException("The node storage settings are unsupported.");
            if (state.WorkspaceLocations is { } locations)
            {
                if (locations.Count == 0 || locations.Count > 64 || locations.Any(location => location is null
                    || !Guid.TryParseExact(location.Id, "N", out _)
                    || !string.Equals(location.MountRoot, Normalize(location.MountRoot), PathComparison)
                    || !string.Equals(location.RecoveryRoot, Normalize(location.RecoveryRoot), PathComparison))
                    || locations.Select(location => location.Id).Distinct(StringComparer.Ordinal).Count() != locations.Count
                    || locations.All(location => location.Id != state.CurrentWorkspaceLocationId))
                    throw new InvalidDataException("The workspace locations are invalid.");
                var pathsInUse = locations.SelectMany(location => new[] { location.MountRoot, location.RecoveryRoot }).ToArray();
                for (var i = 0; i < pathsInUse.Length; i++)
                    for (var j = 0; j < i; j++)
                        if (Overlaps(pathsInUse[i], pathsInUse[j]))
                            throw new InvalidDataException("The workspace locations overlap.");
            }
            else if (state.CurrentWorkspaceLocationId is not null)
                throw new InvalidDataException("The current workspace location is missing.");
            return state;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // A durable first write can leave only its temp file after a power loss. Refuse to select
            // the factory data root while the earlier selection is still recoverable.
            if (Directory.Exists(paths.Anchor) && Directory.EnumerateFiles(paths.Anchor, SettingsName + ".*.tmp").Any())
                throw new InvalidDataException("A previous node storage settings write needs recovery.");
            return new();
        }
    }

    internal NodePaths Resolve(NodePaths bootstrap)
    {
        if (DataRoot is not { } root) return bootstrap;
        if (!string.Equals(root, Normalize(root), PathComparison))
            throw new InvalidDataException("The node data location is invalid.");
        RefuseRedirected(root);
        if (!Directory.Exists(root))
            throw new IOException("The configured Leaf Node data folder is unavailable.");
        return bootstrap with
        {
            StorageAnchor = bootstrap.Anchor,
            Data = root,
            Compute = Path.Combine(root, "compute"),
            Logs = Path.Combine(root, "logs"),
            Spool = Path.Combine(root, "spool"),
            Audit = Path.Combine(root, "audit"),
        };
    }

    internal static NodePaths FirstInstall(NodePaths bootstrap, string? requested)
    {
        var target = Normalize(requested);
        RefuseRedirected(bootstrap.Anchor);
        if (!Directory.Exists(bootstrap.Anchor)) CreatePrivate(bootstrap.Anchor);
        using var reservation = NodeStorageRoots.Reserve(bootstrap.Anchor);
        var state = Read(bootstrap);
        if (state.DataRoot is { } placed && WorkspaceMountControl.PathsEqual(placed, target))
            return state.Resolve(bootstrap);
        if (state.Generation != 0 || HasWorkingData(bootstrap))
            throw new NodeCommandException("node_data_already_exists",
                "This node already has working data. --data-root is for a fresh installation.",
                NodeExitCodes.Refused);

        RejectOverlaps(target, bootstrap.OwnedFolders().Append(bootstrap.Runtime).Append(bootstrap.Anchor));
        CreatePrivateEmpty(target);
        var next = state with { DataRoot = target, Generation = 1 };
        next.Write(bootstrap);
        return next.Resolve(bootstrap);
    }

    internal IReadOnlyList<NodeWorkspaceLocation> Locations(NodePaths paths) => WorkspaceLocations ??
        [new("00000000000000000000000000000000", paths.WorkspaceMounts, paths.WorkspaceRecovery)];

    internal NodeWorkspaceLocation? SelectWorkspace(NodePaths paths, WorkspaceMountControlRequest request)
    {
        var locations = Locations(paths);
        if (request.CurrentPath is not { } expected)
            return CurrentWorkspaceLocationId is null ? locations[0]
                : locations.Single(location => location.Id == CurrentWorkspaceLocationId);
        return locations.SingleOrDefault(location =>
            WorkspaceMountControl.PathsEqual(WorkspacePath(location.MountRoot, request), expected));
    }

    internal static string MountPath(string mountRoot, WorkspaceMountBinding binding)
    {
        var name = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(binding))).ToLowerInvariant();
        return Path.Combine(mountRoot, name);
    }

    internal static string WorkspacePath(string mountRoot, WorkspaceMountControlRequest request)
    {
        var path = MountPath(mountRoot, request.Binding);
        return request.Verb == WorkspaceMountControl.PrepareChild
            ? Path.Combine(path, WorkspaceMountControl.WorkspaceDirectory) : path;
    }

    internal static NodeWorkspaceLocation SetWorkspace(NodePaths paths, string? mountRoot, string? recoveryRoot)
    {
        if (!OperatingSystem.IsWindows())
            throw new NodeCommandException("workspace_unsupported", "Paired workspace mounts are available on Windows.",
                NodeExitCodes.Refused);
        var mount = Normalize(mountRoot);
        var recovery = Normalize(recoveryRoot);
        using var reservation = NodeStorageRoots.Reserve(paths.Anchor);
        var state = Read(paths);
        var existing = state.Locations(paths);
        if (existing.FirstOrDefault(location => WorkspaceMountControl.PathsEqual(location.MountRoot, mount)
                && WorkspaceMountControl.PathsEqual(location.RecoveryRoot, recovery)) is { } same)
        {
            if (same.Id != state.CurrentWorkspaceLocationId && state.CurrentWorkspaceLocationId is not null)
                (state with { CurrentWorkspaceLocationId = same.Id, Generation = checked(state.Generation + 1) }).Write(paths);
            return same;
        }
        if (existing.Count >= 64)
            throw new NodeCommandException("workspace_locations_full", "All workspace location slots are in use.", NodeExitCodes.Refused);

        var scratch = new LeafNodeScratch(paths.Data, paths.Anchor);
        var protectedPaths = NodeStorageRoots.Read(paths.Anchor, paths.Data).Select(entry => entry.Path)
            .Concat(paths.OwnedFolders()).Append(scratch.Root).ToList();
        foreach (var allocation in scratch.ObserveAllocations())
        {
            if (allocation.Directory is not { } directory || allocation.IsTerminal is null)
                throw new IOException("A scratch allocation receipt could not be read.");
            if (allocation.WriterState != "reclaimed") protectedPaths.Add(Path.GetDirectoryName(directory)!);
        }
        RejectOverlaps(mount, protectedPaths.Append(recovery));
        RejectOverlaps(recovery, protectedPaths);
        CreatePrivateEmpty(mount);
        CreatePrivateEmpty(recovery);
        var selected = new NodeWorkspaceLocation(Guid.NewGuid().ToString("N"), mount, recovery);
        (state with
        {
            Generation = checked(state.Generation + 1),
            CurrentWorkspaceLocationId = selected.Id,
            WorkspaceLocations = [.. existing, selected],
        }).Write(paths);
        return selected;
    }

    internal static void RemoveAnchorPointer(NodePaths paths)
    {
        if (!Directory.Exists(paths.Anchor)) return;
        RefuseRedirected(SettingsPath(paths));
        File.Delete(SettingsPath(paths));
        DurableFile.SyncDirectory(paths.Anchor);
    }

    private void Write(NodePaths paths)
        => DurableFile.WriteAllText(SettingsPath(paths), JsonSerializer.Serialize(this, NodeStateStore.Json),
            UnixFileMode.UserRead | UnixFileMode.UserWrite);

    private static bool HasWorkingData(NodePaths paths)
    {
        foreach (var folder in new[] { paths.Data, paths.Logs, paths.Spool, paths.Audit, paths.Compute }.Distinct())
        {
            RefuseRedirected(folder);
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
                return true;
        }
        return false;
    }

    private static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.Any(char.IsControl)
            || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Choose an absolute folder on a local volume.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var drive = Path.GetPathRoot(full)!;
        if (full == drive || OperatingSystem.IsWindows() && (drive.Length != 3 || drive[1] != ':'))
            throw new ArgumentException("Choose a folder inside a local volume.");
        return full;
    }

    internal static void RefuseRedirected(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || new DriveInfo(root).DriveType != DriveType.Fixed)
                throw new IOException("A fixed local Windows volume is required.");
            var target = new StringBuilder(1024);
            if (QueryDosDevice(root[..2], target, target.Capacity) == 0
                || !target.ToString().StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                throw new IOException("A substituted or unrecognized Windows drive is not allowed.");
        }
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Node storage paths cannot traverse links or mount points.");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    private static void CreatePrivateEmpty(string path)
    {
        RefuseRedirected(path);
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            throw new IOException("The parent of the selected directory must already exist.");
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException("The selected node storage folder must be empty.");
        CreatePrivate(path);
        RefuseRedirected(path);
    }

    private static void CreatePrivate(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            var directory = new DirectoryInfo(folder);
            var security = AssetStore.OwnerOnly();
            if (directory.Exists) directory.SetAccessControl(security);
            else directory.Create(security);
            return;
        }
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(folder, ownerOnly);
        File.SetUnixFileMode(folder, ownerOnly);
    }

    private static void RejectOverlaps(string candidate, IEnumerable<string> protectedPaths)
    {
        if (protectedPaths.Any(path => NodeStorageRoots.Overlaps(candidate, path)))
            throw new IOException("The selected folder overlaps another Leaf Node location.");
    }

    private static bool Overlaps(string first, string second)
        => WorkspaceMountControl.PathsEqual(first, second) || DescendsFrom(first, second) || DescendsFrom(second, first);

    private static bool DescendsFrom(string child, string parent)
        => child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            PathComparison);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int maxChars);
}