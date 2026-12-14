using RedCompute.Core.Storage;
using RedCompute.Node.Assets;
using RedCompute.NodeLink;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedCompute.Node.Reports;

internal static class NodeStorageLocationReport
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static JsonNode ReadPage(NodePaths paths, NodePairing pairing, TimeProvider time, string? after, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return SerializePage(Observe(paths, pairing, time, deadline.Token), after);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LinkRpcException("storage_observation_timeout", "The storage observation took too long.");
        }
    }

    internal static JsonNode SerializePage(NodeStorageLocationsView report, string? after)
    {
        const int budget = 48 * 1024; // Leave room in the encrypted RPC frame for its envelope and cursor.
        var locations = new List<NodeStorageLocation>();
        var used = 0;
        string? next = null;
        foreach (var row in report.Locations.OrderBy(Key, StringComparer.Ordinal))
        {
            var key = Key(row);
            if (string.CompareOrdinal(key, after) <= 0) continue;
            var length = JsonSerializer.SerializeToUtf8Bytes(row, NodeStorageLocationsProtocol.Json).Length + 1;
            if (used + length > budget)
            {
                if (locations.Count == 0)
                    throw new LinkRpcException("storage_location_too_large", "A storage location exceeds the report frame budget.");
                next = Key(locations[^1]);
                break;
            }
            locations.Add(row);
            used += length;
        }
        return JsonSerializer.SerializeToNode(report with { Locations = locations, NextAfter = next },
            NodeStorageLocationsProtocol.Json)!;

        static string Key(NodeStorageLocation row) => (row.Kind == "scratch-allocation" ? "1/" : "0/") + row.LocationId;
    }

    internal static NodeStorageLocationsView Observe(NodePaths paths, NodePairing? pairing, TimeProvider time,
        CancellationToken ct = default)
    {
        var node = pairing?.NodeId ?? "local";
        var rows = new List<NodeStorageLocation>
        {
            new("data", "node-data", node, paths.Data, paths.StorageAnchor is null ? null : paths.Data,
                paths.StorageAnchor is null ? "default" : "configured"),
            new("compute", "compute-data", node, paths.Compute),
            new("logs", "logs", node, paths.Logs),
            new("spool", "spool", node, paths.Spool),
            new("audit", "audit", node, paths.Audit),
            new("programs", "programs", node, paths.Programs),
            new("asset-store", "asset-store", node, Path.Combine(paths.Data, NodePaths.AssetsFolderName)),
            new("scratch-receipts", "scratch-receipts", node, Path.Combine(paths.Data, "scratch-allocations")),
        };
        if (!OperatingSystem.IsWindows())
        {
            rows.Add(new("runtime-lock", "runtime-lock", node, paths.LockFile));
            rows.Add(new("runtime-socket", "runtime-socket", node, paths.ControlSocket,
                Availability: File.Exists(paths.ControlSocket) ? "present" : "missing", MeasurementState: "socket"));
        }
        if (paths.Bin is { } bin)
            rows.Add(new("program-shim", "program-shim", node, Path.Combine(bin, Install.NodeInstaller.ShimName)));
        if (paths.SystemdUnits is { } units)
            rows.Add(new("service-unit", "service-unit", node, Path.Combine(units, "leaf-node.service")));
        if (paths.StorageAnchor is { } anchor)
            rows.Add(new("anchor", "boot-anchor", node, anchor, RetainExactPath: true));
        if (!OperatingSystem.IsWindows())
            rows.Add(new("workspace-mount", "workspace-mount", node, null, Availability: "unsupported"));

        try
        {
            var placement = NodeStoragePlacement.Read(paths);
            foreach (var location in placement.Locations(paths))
            {
                var current = placement.CurrentWorkspaceLocationId is null || placement.CurrentWorkspaceLocationId == location.Id;
                var source = !current ? "retained" : placement.CurrentWorkspaceLocationId is not null ? "configured"
                    : paths.StorageAnchor is null ? "default" : "inherited";
                var purpose = current ? "effective" : "retained";
                var hasExplicitPath = source is "configured" or "retained";
                if (OperatingSystem.IsWindows())
                    rows.Add(new("workspace-mount/" + location.Id, "workspace-mount", node, location.MountRoot,
                        hasExplicitPath ? location.MountRoot : null, source, RetainExactPath: true) { Purpose = purpose });
                rows.Add(new("workspace-recovery/" + location.Id, "workspace-recovery", node, location.RecoveryRoot,
                    hasExplicitPath ? location.RecoveryRoot : null, source) { Purpose = purpose });
            }
        }
        catch (Exception error) when (ObservationError(error))
        {
            rows.Add(new("workspace-mount", "workspace-mount", node, null, Availability: "unknown"));
            rows.Add(new("workspace-recovery", "workspace-recovery", node, null, Availability: "unknown"));
        }

        if (pairing is not null)
        {
            var assets = new AssetStore(paths, time);
            try
            {
                if (SafePath(assets.StateFile(node)))
                {
                    var state = assets.Load(node);
                    if (state.AdoptedFiles is { } adopted)
                        rows.Add(new("adopted-assets", "adopted-assets", node, adopted, adopted, "adopted"));
                }
                else rows.Add(new("adopted-assets", "adopted-assets", node, null, Availability: "unknown"));
            }
            catch (Exception error) when (ObservationError(error))
            {
                rows.Add(new("adopted-assets", "adopted-assets", node, null, Availability: "unknown"));
            }
        }

        var scratch = new LeafNodeScratch(paths.Data, paths.Anchor);
        string? scratchRoot = null;
        try
        {
            if (!SafePath(Path.Combine(paths.Data, "scratch-location.json")))
                throw new IOException("The scratch settings path is redirected.");
            scratchRoot = scratch.Root;
            var configured = File.Exists(Path.Combine(paths.Data, "scratch-location.json"));
            rows.Add(new("scratch", "scratch", node, scratchRoot, configured ? scratchRoot : null,
                configured ? "configured" : "default"));
        }
        catch (Exception error) when (ObservationError(error))
        {
            rows.Add(new("scratch", "scratch", node, null, Availability: "unknown"));
        }

        var retainedScratch = new HashSet<string>(PathComparer);
        var defaultScratch = Path.Combine(paths.Data, "scratch");
        if (scratchRoot is not null && !PathComparer.Equals(defaultScratch, scratchRoot) && Directory.Exists(defaultScratch))
            retainedScratch.Add(defaultScratch);
        try
        {
            foreach (var allocation in scratch.ObserveAllocations())
            {
                ct.ThrowIfCancellationRequested();
                if (allocation.WriterState == "reclaimed") continue;
                var underCurrent = allocation.Directory is { } directory && scratchRoot is not null && IsBelow(scratchRoot, directory);
                if (!underCurrent && allocation.Directory is { } retained && Path.GetDirectoryName(retained) is { } root)
                    retainedScratch.Add(root);
                rows.Add(new("scratch/" + allocation.Id, "scratch-allocation", node, allocation.Directory,
                    Source: underCurrent ? "inherited" : "retained", WriterState: allocation.WriterState,
                    RetainExactPath: true));
            }
        }
        catch (Exception error) when (ObservationError(error))
        {
            rows.Add(new("scratch-allocation", "scratch-allocation", node, null, Availability: "unknown"));
        }

        foreach (var root in retainedScratch)
        {
            var normalized = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)))
                .ToLowerInvariant();
            rows.Add(new("scratch-root/" + id, "scratch-retained", node, root, Source: "retained", RetainExactPath: true));
        }

        var drives = DriveInfo.GetDrives();
        var systemDrive = OperatingSystem.IsWindows()
            ? Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) : null;
        var locations = new List<NodeStorageLocation>(rows.Count);
        var pathsInReport = new Dictionary<string, string>(PathComparer);
        foreach (var row in rows)
            if (row.EffectivePath is { } root)
                pathsInReport.TryAdd(root, row.LocationId);

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.EffectivePath is not { } path)
            {
                locations.Add(row);
                continue;
            }

            string? parentId = null;
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                if (pathsInReport.TryGetValue(parent, out parentId)) break;

            locations.Add(ObservePath(row with { ParentLocationId = parentId }, path, pathsInReport,
                drives, systemDrive, ct));
        }

        return new(pairing?.ServerInstallId, pairing?.NodeId, OperatingSystem.IsWindows() ? "windows" : "linux",
            time.GetUtcNow(), locations);
    }

    private static NodeStorageLocation ObservePath(NodeStorageLocation row, string path, IReadOnlyDictionary<string, string> measuredRoots,
        DriveInfo[] drives, string? systemDrive, CancellationToken ct)
    {
        var system = systemDrive is not null && !string.IsNullOrEmpty(systemDrive)
            && PathComparer.Equals(Path.GetPathRoot(path), systemDrive);
        try
        {
            if (!SafePath(path))
                return row with { Availability = "redirected", MeasurementState = "unknown", OnSystemDrive = system };
            var drive = drives.Where(d => PathComparer.Equals(d.RootDirectory.FullName, path) || IsBelow(d.RootDirectory.FullName, path))
                .MaxBy(d => d.RootDirectory.FullName.Length);
            var entry = EntryAttributes(path);
            var (bytes, measurement) = row.MeasurementState == "socket" ? (0L, "socket") : Size(path, entry, measuredRoots, row.Kind == "workspace-mount", drives, ct);
            row = row with { Availability = entry is null ? "missing" : "present", OnSystemDrive = system,
                SizeBytes = bytes, MeasurementState = measurement };
            if (drive?.IsReady == true)
                row = row with { VolumeRoot = drive.RootDirectory.FullName, Filesystem = drive.DriveFormat,
                    CapacityBytes = drive.TotalSize, AvailableBytes = drive.AvailableFreeSpace };
            return row;
        }
        catch (Exception error) when (ObservationError(error))
        {
            return row with { Availability = "unknown", MeasurementState = "unknown", OnSystemDrive = system };
        }
    }

    private static (long, string) Size(string path, FileAttributes? entry, IReadOnlyDictionary<string, string> measuredRoots, bool projection,
        DriveInfo[] drives, CancellationToken ct)
    {
        if (entry is null) return (0, "missing");
        if (projection)
        {
            // Mounted children expose controller content. Only local material in the namespace is measured.
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    return (0, "unknown");
            return (0, "projection");
        }
        if ((entry & FileAttributes.Directory) == 0) return (new FileInfo(path).Length, "measured");

        var otherMounts = drives.Select(drive => drive.RootDirectory.FullName)
            .Where(root => IsBelow(path, root)).ToHashSet(PathComparer);
        long bytes = 0;
        var remaining = 1_000_000;
        var partial = false;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var folder))
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(folder))
            {
                ct.ThrowIfCancellationRequested();
                if (--remaining == 0) return (bytes, "partial");
                if (measuredRoots.ContainsKey(item)) continue;
                var attributes = EntryAttributes(item);
                if (attributes is null || (attributes & FileAttributes.ReparsePoint) != 0 || otherMounts.Contains(item))
                {
                    partial = true;
                    continue;
                }
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(item);
                else bytes += new FileInfo(item).Length;
            }
        }
        return (bytes, partial ? "partial" : "measured");
    }

    private static bool SafePath(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if (EntryAttributes(current) is { } attributes && (attributes & FileAttributes.ReparsePoint) != 0)
                return false;
        return true;
    }

    private static FileAttributes? EntryAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static bool IsBelow(string parent, string child)
    {
        var prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        return child.Length > parent.Length && PathComparer.Equals(child[..Math.Min(prefix.Length, child.Length)], prefix);
    }

    private static bool ObservationError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException
            or InvalidDataException or NodeCommandException;
}