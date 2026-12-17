using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node.Transfer;

/// <summary>The server domain the owner gave this machine: its public HTTPS origin and when it was recorded.</summary>
public sealed record NodePublicOriginState(string Domain, string Origin, DateTimeOffset RecordedAt);

/// <summary>
/// <c>public-origin.json</c> in the node's data folder (transfer ownership, slice 1b): the public HTTPS name the owner set
/// up for this machine with <c>leaf-node-install.sh --domain &lt;host&gt;</c> (which also configures Caddy in front of the
/// receiver's loopback port), recorded by <c>leaf-node install --domain &lt;host&gt;</c>. <c>--no-domain</c> forgets it; an
/// install with neither keeps it. <c>transfer.describe</c> reports it as <c>publicOrigin</c> so the source's orchestrator
/// can prefill the new server's address (it still proves the address before trusting it), and a receiver prepared here
/// gets it as <c>REDLEAF_PUBLIC_ORIGIN</c>. Only the owner sets it, locally; nothing on the link can change it. A missing
/// or unreadable file reads as none.
/// </summary>
public static partial class NodePublicOrigin
{
    public const string FileName = "public-origin.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string File(NodePaths paths) => Path.Combine(paths.Data, FileName);

    /// <summary>
    /// A DNS name as RedLeaf's server provisioning accepts it (<c>provision-server.sh</c>'s <c>valid_hostname</c>): at most
    /// 253 characters, two or more labels of letters, digits and inner hyphens, each at most 63. Lower-cased.
    /// </summary>
    public static string? NormalizeDomain(string? text)
    {
        var host = (text ?? "").Trim().ToLowerInvariant();
        return host.Length is > 0 and <= 253 && HostnamePattern().IsMatch(host) ? host : null;
    }

    public static NodePublicOriginState? Load(NodePaths paths)
    {
        try
        {
            var file = File(paths);
            if (!System.IO.File.Exists(file)) return null;
            var state = JsonSerializer.Deserialize<NodePublicOriginState>(System.IO.File.ReadAllText(file), Json);
            return state is not null && NormalizeDomain(state.Domain) is { } domain && domain == state.Domain
                   && state.Origin == "https://" + domain
                ? state
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Records <paramref name="domain"/> (already normalized) atomically; returns whether it changed.</summary>
    public static bool Set(IExecutionHost host, NodePaths paths, string domain, DateTimeOffset now)
    {
        if (NormalizeDomain(domain) != domain) throw new ArgumentException("Not a server domain.", nameof(domain));
        if (Load(paths)?.Domain == domain) return false;
        host.Files.CreateDirectory(host.Path(paths.Data));
        host.Files.ReplaceAtomically(host.Path(File(paths)),
            JsonSerializer.Serialize(new NodePublicOriginState(domain, "https://" + domain, now), Json));
        return true;
    }

    /// <summary>Forgets the domain; returns whether one was recorded.</summary>
    public static bool Clear(NodePaths paths)
    {
        var file = File(paths);
        if (!System.IO.File.Exists(file)) return false;
        System.IO.File.Delete(file);
        return true;
    }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$", RegexOptions.CultureInvariant)]
    private static partial Regex HostnamePattern();
}
