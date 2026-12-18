using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace RedCompute.Node.Transfer;

/// <summary>
/// One thing RedLeaf's official Linux installer (<c>scripts/releases/linux/install.sh</c>) needs and this machine lacks,
/// with the package that provides it per distro family. <c>transfer.describe</c> reports these as
/// <c>receiver.missingPackages</c>.
/// </summary>
public sealed record MissingPackage(string Library, string Apt, string Dnf, string Pacman)
{
    public JsonObject ToJson() => new() { ["library"] = Library, ["apt"] = Apt, ["dnf"] = Dnf, ["pacman"] = Pacman };
}

/// <summary>
/// The receiver's prerequisites, checked the way install.sh checks them and without privileges: <c>fusermount3</c> on the
/// PATH and <c>/dev/fuse</c> (FUSE 3), the tools <c>tar</c>, <c>sha256sum</c>, <c>python3</c> and <c>mktemp</c>, and
/// <c>libfontconfig.so.1</c> asked of the dynamic loader. <c>release/leaf-node/leaf-node-install.sh</c> installs the same
/// list with the same package names; <c>ReceiverPrerequisitesTests</c> keeps the two in step.
/// </summary>
public static class ReceiverPrerequisites
{
    public const string FontconfigLibrary = "libfontconfig.so.1";

    public static readonly IReadOnlyList<MissingPackage> All =
    [
        new("fusermount3", "fuse3", "fuse3", "fuse3"),
        new("tar", "tar", "tar", "tar"),
        new("sha256sum", "coreutils", "coreutils", "coreutils"),
        new("python3", "python3", "python3", "python"),
        new("mktemp", "coreutils", "coreutils", "coreutils"),
        new(FontconfigLibrary, "libfontconfig1", "fontconfig", "fontconfig"),
    ];

    /// <summary>What the machine lacks, in <see cref="All"/> order; empty when nothing is missing. Linux only.</summary>
    public static IReadOnlyList<MissingPackage> Missing() => Missing(OnPath, FuseDeviceExists, CanLoadLibrary);

    public static IReadOnlyList<MissingPackage> Missing(Func<string, bool> onPath, Func<bool> fuseDevice, Func<string, bool> canLoad)
    {
        var missing = new List<MissingPackage>();
        foreach (var item in All)
        {
            var present = item.Library switch
            {
                "fusermount3" => onPath("fusermount3") && fuseDevice(),
                FontconfigLibrary => canLoad(FontconfigLibrary),
                var tool => onPath(tool),
            };
            if (!present) missing.Add(item);
        }
        return missing;
    }

    public static JsonArray ToJson(IEnumerable<MissingPackage> missing) => new(missing.Select(item => (JsonNode?)item.ToJson()).ToArray());

    private static bool FuseDeviceExists() => File.Exists("/dev/fuse") || Directory.Exists("/dev/fuse");

    private static bool OnPath(string tool)
    {
        if (OperatingSystem.IsWindows()) return false; // a receiver installs on Linux only
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var file = Path.Combine(folder, tool);
                if (File.Exists(file) && (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
            }
        }
        return false;
    }

    private static bool CanLoadLibrary(string name)
    {
        try
        {
            if (!NativeLibrary.TryLoad(name, out var handle)) return false;
            NativeLibrary.Free(handle);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or DllNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }
}
