using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.NodeLink;

namespace RedCompute.Node.Transfer;

/// <summary>What leaf-node records once it prepared a receiver: <c>leaf-node-receiver.json</c> at the receiver's data root.</summary>
public sealed record ReceiverMarker(string Version, string InstallerSha256, string Channel, DateTimeOffset PreparedAt);

/// <summary>
/// Where the official Linux installer puts a receiver RedLeaf when leaf-node runs it with <c>XDG_DATA_HOME</c> set to
/// <see cref="DataHome"/> and <c>HOME</c> to <see cref="UserHome"/> (RedLeaf's <c>scripts/releases/linux/install.sh</c>):
/// the release state under <c>RedLeaf</c>, the installed components under <c>RedLeaf-Suite</c>, and, fixed under the
/// user's home, the <c>redleaf.service</c> user unit and the <c>redleaf-server</c> entry, which embeds the data home it
/// was rendered for (<c>DATA_HOME = '…'</c>). That embedded line is how leaf-node tells its receiver from another
/// RedLeaf installed for the same user.
/// </summary>
public sealed record ReceiverLayout(string DataHome, string UserHome)
{
    public const string MarkerFileName = "leaf-node-receiver.json";
    public const string KernelComponentId = "redleaf";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string StateRoot => Path.Combine(DataHome, "RedLeaf");
    public string SuiteRoot => Path.Combine(DataHome, "RedLeaf-Suite");
    public string SelectionFile => Path.Combine(StateRoot, "update", "component-selection.json");
    public string MarkerFile => Path.Combine(DataHome, MarkerFileName);
    public string UnitFile => Path.Combine(UserHome, ".config", "systemd", "user", "redleaf.service");
    public string ServerEntry => Path.Combine(UserHome, ".local", "libexec", "redleaf-server");

    /// <summary>
    /// The user unit's drop-in that gives the receiver its public origin, at the same place and with the same content as
    /// RedLeaf's <c>provision-server.sh</c> (<c>write_public_origin</c>), so its <c>--repair-public-origin</c> keeps working.
    /// </summary>
    public string PublicOriginDropIn => Path.Combine(UserHome, ".config", "systemd", "user", "redleaf.service.d",
        "20-redleaf-public-origin.conf");

    /// <summary>Exactly what <c>provision-server.sh</c> writes for <paramref name="origin"/>.</summary>
    public static string PublicOriginDropInText(string origin) => $"[Service]\nEnvironment=REDLEAF_PUBLIC_ORIGIN={origin}\n";

    /// <summary>
    /// Writes <see cref="PublicOriginDropIn"/> for <paramref name="origin"/> unless it already says exactly that (owner-only
    /// temporary file, renamed over it). Only called for this node's own receiver (no foreign installation).
    /// </summary>
    public void WritePublicOrigin(string origin)
    {
        var text = PublicOriginDropInText(origin);
        var file = PublicOriginDropIn;
        if (File.Exists(file) && File.ReadAllText(file) == text) return;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Core.Storage.DurableFile.WriteAllText(file, text);
    }

    /// <summary>The line the installer renders into <see cref="ServerEntry"/> for this data home (Python's <c>repr</c> of a plain path).</summary>
    public string EmbeddedDataHomeLine => $"DATA_HOME = '{DataHome}'";

    /// <summary>
    /// A data home the installer's rendering keeps verbatim: absolute, no quote or line break, and on Linux no backslash
    /// (Python's <c>repr</c> would escape it, and <see cref="EmbeddedDataHomeLine"/> would no longer match).
    /// </summary>
    public bool HasPlainDataHome => Path.IsPathFullyQualified(DataHome)
        && !DataHome.Any(c => c is '\'' or '\n' or '\r' || (c == '\\' && Path.DirectorySeparatorChar == '/'));

    /// <summary>The kernel's data root: <see cref="StateRoot"/>, unless RedLeaf's <c>data-location.json</c> moved it.</summary>
    public string DataRoot()
    {
        try
        {
            var pointer = Path.Combine(StateRoot, "data-location.json");
            if (File.Exists(pointer) && JsonNode.Parse(File.ReadAllText(pointer))?["dataRoot"]?.GetValue<string>() is { Length: > 0 } moved
                && Path.IsPathFullyQualified(moved))
                return moved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }
        return StateRoot;
    }

    /// <summary>The receiver's one-time setup code file (RedLeaf's <c>ServerSetupCode</c>: owner-only, 24 hours).</summary>
    public string SetupCodeFile => Path.Combine(DataRoot(), "setup-code.txt");

    /// <summary>The installed kernel's version from the release selection (<c>components[redleaf].active.version</c>), or null.</summary>
    public string? InstalledVersion()
    {
        try
        {
            if (!File.Exists(SelectionFile)) return null;
            if (JsonNode.Parse(File.ReadAllText(SelectionFile))?["components"] is not JsonArray components) return null;
            foreach (var component in components)
                if (component?["componentId"]?.GetValue<string>() == KernelComponentId
                    && component["active"]?["version"]?.GetValue<string>() is { } version && LeafTransferVersions.IsValid(version))
                    return version;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }
        return null;
    }

    public ReceiverMarker? Marker()
    {
        try
        {
            return File.Exists(MarkerFile) ? JsonSerializer.Deserialize<ReceiverMarker>(File.ReadAllText(MarkerFile), Json) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void WriteMarker(ReceiverMarker marker)
    {
        Directory.CreateDirectory(DataHome);
        Core.Storage.DurableFile.WriteAllText(MarkerFile, JsonSerializer.Serialize(marker, Json));
    }

    /// <summary>
    /// Why another RedLeaf owns this user's server entry, or null: a <c>redleaf.service</c> user unit whose
    /// <c>redleaf-server</c> entry was rendered for another data home (or cannot be read). The installer would rewrite
    /// that unit for the receiver and take the other installation's service over, so leaf-node never runs it then.
    /// </summary>
    public string? ForeignInstallation()
    {
        if (!File.Exists(UnitFile) && !File.Exists(ServerEntry)) return null;
        try
        {
            if (File.Exists(ServerEntry) && File.ReadLines(ServerEntry).Take(4).Contains(EmbeddedDataHomeLine, StringComparer.Ordinal))
                return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return "Another RedLeaf is installed for this user (its redleaf.service and redleaf-server belong to another data folder).";
    }
}

/// <summary>Version order for receivers: <see cref="AgentVersions"/> (major.minor.patch, a pre-release sorts lower).</summary>
public static class LeafTransferVersions
{
    public static bool IsValid(string? version) => NodeLink.Transfer.LeafTransferProtocol.IsVersion(version);

    public static int Compare(string a, string b) => AgentVersions.Compare(a, b);
}
