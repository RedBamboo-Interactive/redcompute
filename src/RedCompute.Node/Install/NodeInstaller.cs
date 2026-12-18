using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using RedCompute.PluginSdk.Hosting;
using RedCompute.Core.Storage;
using System.Text.Json;

namespace RedCompute.Node.Install;

/// <summary>
/// What install and uninstall change outside the program and data folders (design 2.3): autostart
/// (the HKCU Run value, or the systemd user unit), the "installed app" entry (the HKCU Uninstall key
/// on Windows), and linger on Linux. Tests replace it; the real ones touch only the current user.
/// </summary>
public interface INodeInstallPlatform
{
    /// <summary>Starts <paramref name="executable"/> <c>run</c> at every logon, and now.</summary>
    void EnableAutostart(string executable, bool keepRunningWhenLoggedOut);

    void DisableAutostart();

    void RegisterApp(string executable, string installLocation, string version);

    void UnregisterApp();

    /// <summary>What still exists of the above (empty after a clean uninstall).</summary>
    IReadOnlyList<string> Leftovers();
}

/// <summary>
/// <c>leaf-node install</c> and <c>uninstall</c> (design 2.3). Program files live side by side per
/// version with <c>current.json</c> (the last two versions are kept); Linux gets a stable shim on PATH.
/// Uninstall removes everything: autostart, the app entry, data, program files and the shim. (Unpairing
/// and deleting the key come first, in <see cref="NodeCommands"/>.)
/// </summary>
public sealed class NodeInstaller(NodePaths paths, IExecutionHost host, INodeInstallPlatform platform, NodeLog log)
{
    public const string CurrentFile = "current.json";
    public const string ShimName = "leaf-node";
    private const int VersionsKept = 2;

    public static string ExecutableName => OperatingSystem.IsWindows() ? "leaf-node.exe" : "leaf-node";

    /// <summary>
    /// Copies the running build into <c>Programs/&lt;version&gt;</c> (unless it already runs from there),
    /// points <c>current.json</c> at it, writes the Linux shim, registers autostart and the app.
    /// Returns the installed executable.
    /// </summary>
    public string Install(string sourceFolder, string version, bool keepRunningWhenLoggedOut)
    {
        var target = Path.Combine(paths.Programs, version);
        if (!SameFolder(sourceFolder, target))
        {
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            CopyFolder(sourceFolder, target);
            log.Info($"Installed {version} into {target}.");
        }
        var executable = Path.Combine(target, ExecutableName);
        if (!File.Exists(executable))
            throw new NodeCommandException("bad_install", $"{executable} is missing: the program folder is incomplete.");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(executable, File.GetUnixFileMode(executable) | UnixFileMode.UserExecute);

        host.Files.ReplaceAtomically(host.Path(Path.Combine(paths.Programs, CurrentFile)),
            new JsonObject { ["version"] = version, ["path"] = target }.ToJsonString());
        PruneVersions(version);
        foreach (var folder in new[] { paths.Data, paths.Logs, paths.Audit, paths.Spool, paths.Compute })
            Directory.CreateDirectory(folder);

        var launch = executable;
        if (paths.Bin is { } bin)
        {
            launch = WriteShim(bin);
            log.Info($"Linked {Path.Combine(bin, ShimName)}.");
        }
        platform.RegisterApp(executable, paths.Programs, version);
        platform.EnableAutostart(launch, keepRunningWhenLoggedOut);
        return executable;
    }

    /// <summary>Removes autostart, the app entry, the shim, data and program files; returns what is left (should be nothing).</summary>
    public UninstallResult Uninstall(string runningFolder)
    {
        using var reservation = ReserveUninstall();
        return UninstallReserved(runningFolder);
    }

    internal IDisposable ReserveUninstall()
    {
        try
        {
            if (!Directory.Exists(paths.Anchor)) Directory.CreateDirectory(paths.Anchor);
            return NodeStorageRoots.Reserve(paths.Anchor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new NodeCommandException("storage_location_busy", "Cannot reserve Node storage for uninstall. Retry after other storage activity finishes.",
                NodeExitCodes.Refused, ex);
        }
    }

    internal void CheckUninstall()
    {
        try
        {
            foreach (var folder in paths.OwnedFolders().Append(paths.Anchor))
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (full == Path.GetPathRoot(full) || new DirectoryInfo(full).LinkTarget is not null || NodeStorageRoots.HasNestedMount(full))
                    throw new IOException($"The uninstall directory {full} is a volume root, link or contains a nested mount.");
                if (!IsUnder(paths.Anchor, full) && NodeStorageRoots.Contains(full, paths.Anchor))
                    throw new IOException($"The uninstall directory {full} aliases an ancestor of the storage anchor.");
            }
            if (OperatingSystem.IsLinux())
            {
                var anchorTree = LinuxAnchorTree();
                var volume = DriveInfo.GetDrives().Where(drive => IsUnder(anchorTree, drive.RootDirectory.FullName))
                    .MaxBy(drive => drive.RootDirectory.FullName.Length);
                if (volume?.DriveFormat is "9p" or "v9fs" or "drvfs")
                    throw new IOException($"Linux cannot safely detach the Node storage anchor on {volume.DriveFormat}.");
                if (volume is not null && IsUnder(volume.RootDirectory.FullName, anchorTree))
                    throw new IOException($"The Node storage anchor tree {anchorTree} is a mount point.");
            }
            foreach (var root in NodeStorageRoots.Read(paths.Anchor, paths.Data))
            {
                if (root.Kind == NodeStorageRootKind.AssetStore && NodeStorageRoots.HasAssetCustody(root.Path))
                    throw new NodeCommandException("node_assets_in_custody",
                        "This Leaf Node still holds assets. Bring them home or recover them from Leaf before uninstalling.",
                        NodeExitCodes.Refused);
                if (root.Kind == NodeStorageRootKind.WorkspaceRecovery && NodeStorageRoots.HasWorkspaceDrafts(root.Path))
                    throw new NodeCommandException("node_workspace_recovery_pending",
                        "This Leaf Node holds unconfirmed workspace saves. Recover those drafts before uninstalling.",
                        NodeExitCodes.Refused);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or InvalidOperationException or ArgumentException or KeyNotFoundException or InvalidDataException)
        {
            throw new NodeCommandException("storage_roots_unavailable", $"Cannot verify which Node storage is safe to remove: {ex.Message}",
                NodeExitCodes.Refused, ex);
        }
    }

    internal UninstallResult UninstallReserved(string runningFolder)
    {
        CheckUninstall();
        var removed = new List<string>();
        var scheduled = new List<string>();
        platform.DisableAutostart();
        platform.UnregisterApp();
        if (paths.Bin is { } bin)
        {
            var shim = Path.Combine(bin, ShimName);
            if (File.Exists(shim) || IsLink(shim))
            {
                File.Delete(shim);
                removed.Add(shim);
            }
        }
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var deferredFolders = new HashSet<string>(pathComparer);
        var lockFile = Path.Combine(paths.Anchor, NodeStorageRoots.ReservationFileName);
        var settings = NodeStoragePlacement.SettingsPath(paths);
        var folders = paths.OwnedFolders();
        var linuxAnchorTree = OperatingSystem.IsLinux() ? LinuxAnchorTree() : null;

        foreach (var folder in folders)
            if (linuxAnchorTree is null || !IsUnder(folder, linuxAnchorTree))
                RemoveOwnedFolder(folder);

        var leftovers = platform.Leftovers();
        if (leftovers.Count == 0 && scheduled.Count == 0)
        {
            if (linuxAnchorTree is not null)
            {
                // Detach the path to the held lock only after the other owned roots are gone.
                var retired = linuxAnchorTree + ".uninstall-" + Guid.NewGuid().ToString("N");
                try
                {
                    Directory.Move(linuxAnchorTree, retired);
                    Directory.Delete(retired, recursive: true);
                    removed.Add(linuxAnchorTree);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    var left = Directory.Exists(retired) ? retired : linuxAnchorTree;
                    throw new NodeCommandException("uninstall_incomplete", $"Could not remove {left}: {error.Message}", inner: error);
                }
            }
            else
            {
                NodeStoragePlacement.RemoveAnchorPointer(paths);
                File.Delete(lockFile);
                deferredFolders.Add(paths.Anchor);
                foreach (var folder in deferredFolders.OrderByDescending(folder => folder.Length))
                {
                    if (!Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any()) continue;
                    Directory.Delete(folder);
                    removed.Add(folder);
                }
            }
        }
        return new UninstallResult(removed, scheduled, leftovers);

        void RemoveOwnedFolder(string folder)
        {
            if (!Directory.Exists(folder) || scheduled.Contains(folder, pathComparer)) return;
            var containsAnchor = IsUnder(paths.Anchor, folder);
            try
            {
                if (!containsAnchor)
                {
                    Directory.Delete(folder, recursive: true);
                    removed.Add(folder);
                    return;
                }

                // Preserve the anchor path and reservation while removing its siblings and data.
                if (!deferredFolders.Add(folder)) return;
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    if (pathComparer.Equals(entry, lockFile) || pathComparer.Equals(entry, settings)) continue;
                    if (Directory.Exists(entry)) RemoveOwnedFolder(entry);
                    else File.Delete(entry);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // An uninstaller running from its installed folder can defer only program files.
                if (!containsAnchor && OperatingSystem.IsWindows() && IsUnder(runningFolder, folder))
                {
                    ScheduleDelete(folder);
                    scheduled.Add(folder);
                }
                else
                {
                    throw new NodeCommandException("uninstall_incomplete", $"Could not delete {folder}: {error.Message}");
                }
            }
        }
    }

    private string LinuxAnchorTree()
        => paths.OwnedFolders().Where(folder => IsUnder(paths.Anchor, folder)).MinBy(folder => folder.Length)
            ?? paths.Anchor;

    private string WriteShim(string bin)
    {
        var script = Path.Combine(paths.Programs, ShimName);
        // The stable shim reads current.json, so an update only swaps that file.
        host.Files.ReplaceAtomically(host.Path(script), """
            #!/bin/sh
            here="$(dirname "$(readlink -f "$0")")"
            version="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$here/current.json")"
            exec "$here/$version/leaf-node" "$@"

            """.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                     | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        Directory.CreateDirectory(bin);
        var link = Path.Combine(bin, ShimName);
        if (File.Exists(link) || IsLink(link)) File.Delete(link);
        File.CreateSymbolicLink(link, script);
        return link;
    }

    private void PruneVersions(string current)
    {
        var versions = Directory.EnumerateDirectories(paths.Programs)
            .Select(Path.GetFileName)
            .Where(name => name is not null && RedCompute.NodeLink.AgentVersions.IsValid(name))
            .Select(name => name!)
            .OrderByDescending(name => name, Comparer<string>.Create(RedCompute.NodeLink.AgentVersions.Compare))
            .ToList();
        foreach (var old in versions.Where(v => v != current).Skip(VersionsKept - 1))
        {
            try
            {
                Directory.Delete(Path.Combine(paths.Programs, old), recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log.Warn($"Could not remove version {old}: {error.Message}");
            }
        }
    }

    private void ScheduleDelete(string folder)
    {
        host.Processes.Start(new HostSpawnSpec
        {
            FileName = "cmd.exe",
            RawArguments = $"/d /c \"ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{folder}\"\"",
            CreateNoWindow = true,
            Containment = ContainmentMode.None,
            OwnerLabel = "leaf-node-uninstall",
        })?.Dispose();
    }

    private static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static bool SameFolder(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsUnder(string path, string folder)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}

public sealed record UninstallResult(IReadOnlyList<string> Removed, IReadOnlyList<string> ScheduledAfterExit,
    IReadOnlyList<string> Leftovers);

/// <summary>Windows: the HKCU Run value <c>LeafNode</c> and the HKCU Uninstall key <c>LeafNode</c>; no admin rights.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsInstallPlatform(IExecutionHost host) : INodeInstallPlatform
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LeafNode";
    private const string ValueName = "LeafNode";

    public void EnableAutostart(string executable, bool keepRunningWhenLoggedOut)
    {
        using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
            run.SetValue(ValueName, $"\"{executable}\" run");
        IsolatedInstallPlatform.StartDetached(host, executable);
    }

    public void DisableAutostart()
    {
        using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        run?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    public void RegisterApp(string executable, string installLocation, string version)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "Leaf Node");
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "RedBamboo");
        key.SetValue("InstallLocation", installLocation);
        key.SetValue("DisplayIcon", executable);
        key.SetValue("UninstallString", $"\"{executable}\" uninstall");
        key.SetValue("NoModify", 1);
        key.SetValue("NoRepair", 1);
    }

    public void UnregisterApp() => Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);

    public IReadOnlyList<string> Leftovers()
    {
        var left = new List<string>();
        using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
            if (run?.GetValue(ValueName) is not null) left.Add(@"HKCU\" + RunKey + @"\" + ValueName);
        using (var app = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(UninstallKey))
            if (app is not null) left.Add(@"HKCU\" + UninstallKey);
        return left;
    }
}

/// <summary>
/// An agent that <c>LEAF_NODE_HOME</c> isolates (tests, a second agent for development, an installer
/// dry run). The Run value, the Uninstall key and the systemd user unit name the user's one real
/// agent, so this one never writes them: it records the same facts as files in its own home
/// (<c>registrations/</c>, removed with it) and starts the agent directly.
/// </summary>
public sealed class IsolatedInstallPlatform(NodePaths paths, IExecutionHost host, Action<string>? start = null)
    : INodeInstallPlatform
{
    private string Folder => Path.Combine(paths.IsolatedHome!, "registrations");
    private string AutostartFile => Path.Combine(Folder, "autostart.json");
    private string AppFile => Path.Combine(Folder, "app.json");

    public void EnableAutostart(string executable, bool keepRunningWhenLoggedOut)
    {
        Write(AutostartFile, new JsonObject
        {
            ["command"] = new JsonArray(executable, "run"),
            ["keepRunningWhenLoggedOut"] = keepRunningWhenLoggedOut,
        });
        (start ?? (path => StartDetached(host, path)))(executable);
    }

    public void DisableAutostart() => Delete(AutostartFile);

    public void RegisterApp(string executable, string installLocation, string version) => Write(AppFile, new JsonObject
    {
        ["displayName"] = "Leaf Node",
        ["displayVersion"] = version,
        ["installLocation"] = installLocation,
        ["uninstallString"] = $"\"{executable}\" uninstall",
    });

    public void UnregisterApp() => Delete(AppFile);

    public IReadOnlyList<string> Leftovers() => new[] { AutostartFile, AppFile }.Where(file => host.Files.FileExists(host.Path(file))).ToArray();

    /// <summary>
    /// Starts <c>leaf-node run</c> in the background, holding none of this process's handles: the
    /// console or pipe an installer reads <c>install</c>'s output from closes when <c>install</c> exits.
    /// Windows starts it through the shell (no inherited handles); elsewhere its stdio are fresh pipes.
    /// </summary>
    internal static void StartDetached(IExecutionHost host, string executable)
    {
        var windows = OperatingSystem.IsWindows();
        host.Processes.Start(new HostSpawnSpec
        {
            FileName = executable,
            ArgumentList = ["run"],
            CreateNoWindow = !windows,
            UseShellExecute = windows,
            StandardInput = windows ? StdioMode.NotRedirected : StdioMode.Pipe,
            StandardOutput = windows ? StdioMode.NotRedirected : StdioMode.Pipe,
            StandardError = windows ? StdioMode.NotRedirected : StdioMode.Pipe,
            Containment = ContainmentMode.None,
            OwnerLabel = "leaf-node",
        })?.Dispose();
    }

    private void Write(string file, JsonObject value)
    {
        host.Files.CreateDirectory(host.Path(Folder));
        host.Files.ReplaceAtomically(host.Path(file), value.ToJsonString());
    }

    private void Delete(string file)
    {
        var path = host.Path(file);
        if (host.Files.FileExists(path)) host.Files.DeleteFile(path);
    }
}

/// <summary>
/// Linux: the user unit <c>~/.config/systemd/user/leaf-node.service</c>, enabled and started with
/// <c>systemctl --user</c>; linger only on request (a headless box, design 2.2, D2).
/// </summary>
public sealed class LinuxInstallPlatform(NodePaths paths, IExecutionHost host, NodeLog log) : INodeInstallPlatform
{
    public const string UnitName = "leaf-node.service";

    private string UnitFile => Path.Combine(paths.SystemdUnits!, UnitName);

    /// <summary>The template <c>Install/leaf-node.service</c> (embedded): its comment lines dropped, the shim in ExecStart.</summary>
    public static string Unit(string executable)
    {
        using var stream = typeof(LinuxInstallPlatform).Assembly.GetManifestResourceStream(UnitName)
                           ?? throw new InvalidOperationException($"The {UnitName} template is not embedded.");
        using var reader = new StreamReader(stream);
        var lines = reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n')
            .Where(line => !line.StartsWith('#'));
        return string.Join('\n', lines).Replace("@EXECUTABLE@", executable, StringComparison.Ordinal);
    }

    public void EnableAutostart(string executable, bool keepRunningWhenLoggedOut)
    {
        host.Files.CreateDirectory(host.Path(paths.SystemdUnits!));
        host.Files.ReplaceAtomically(host.Path(UnitFile), Unit(executable));
        Run("systemctl", "--user", "daemon-reload");
        Run("systemctl", "--user", "enable", "--now", UnitName);
        if (keepRunningWhenLoggedOut) EnableLinger();
    }

    /// <summary>
    /// <c>loginctl enable-linger</c>; a server whose polkit refuses it unprivileged ("Interactive authentication required")
    /// gets the same thing through <c>sudo</c> (prompting on the owner's terminal, as the installer's HTTPS step does). A
    /// failure never undoes the installation, but it is said plainly with the command to run, because without lingering
    /// the node stops at logout.
    /// </summary>
    private void EnableLinger()
    {
        var user = Environment.UserName;
        var plain = TryRun("loginctl", ["enable-linger"], interactive: false);
        if (plain is null) return;
        log.Info($"loginctl enable-linger was refused ({plain}); trying it through sudo.");
        var elevated = TryRun("sudo", ["loginctl", "enable-linger", user], interactive: true);
        if (elevated is null) return;
        var message = $"Could not keep Leaf Node running when you log out: systemd lingering is not enabled. Run `sudo loginctl enable-linger {user}` "
                      + $"and then `leaf-node install --keep-running-when-logged-out` again. ({elevated})";
        log.Warn(message);
        Console.Error.WriteLine(message);
    }

    public void DisableAutostart()
    {
        if (host.Files.FileExists(host.Path(UnitFile)))
        {
            Run("systemctl", "--user", "disable", "--now", UnitName);
            host.Files.DeleteFile(host.Path(UnitFile));
            Run("systemctl", "--user", "daemon-reload");
        }
    }

    public void RegisterApp(string executable, string installLocation, string version)
    {
        // No app registry to join: `leaf-node uninstall` is the way out (design 2.3).
    }

    public void UnregisterApp()
    {
    }

    public IReadOnlyList<string> Leftovers() => host.Files.FileExists(host.Path(UnitFile)) ? [UnitFile] : [];

    private void Run(string file, params string[] arguments)
    {
        if (TryRun(file, arguments, interactive: false) is { } failure) throw new NodeCommandException("install_failed", failure);
    }

    /// <summary>Runs a command; null when it succeeded, otherwise what went wrong. An interactive one keeps the terminal for a sudo prompt.</summary>
    private string? TryRun(string file, string[] arguments, bool interactive)
    {
        using var process = host.Processes.Start(new HostSpawnSpec
        {
            FileName = file,
            ArgumentList = arguments,
            StandardOutput = interactive ? StdioMode.NotRedirected : StdioMode.Pipe,
            StandardError = interactive ? StdioMode.NotRedirected : StdioMode.Pipe,
            Containment = ContainmentMode.None,
            OwnerLabel = "leaf-node-install",
        });
        if (process is null) return $"{file} did not start.";
        var stderr = interactive ? null : process.StandardError.ReadToEndAsync();
        if (!interactive) _ = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(interactive ? 180_000 : 60_000))
        {
            process.Kill(entireProcessTree: true);
            return $"{file} {string.Join(' ', arguments)} did not finish.";
        }
        return process.ExitCode == 0 ? null : $"{file} {string.Join(' ', arguments)} failed ({process.ExitCode}): {stderr?.Result.Trim()}".TrimEnd(' ', ':');
    }
}
