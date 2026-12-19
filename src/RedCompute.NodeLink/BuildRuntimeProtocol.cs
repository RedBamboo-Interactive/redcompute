using System.Text.RegularExpressions;

namespace RedCompute.NodeLink;

/// <summary>The operations of the <c>build.v1</c> node runtime (W21), each behind its own controller-signed grant.</summary>
public enum BuildRuntimeOperation
{
    /// <summary>Starts a named recipe at an expected recipe-repository commit; idempotent by request id.</summary>
    Start,

    /// <summary>State, step, exit code, <c>result.json</c> and the artefact list of one run.</summary>
    Inspect,

    /// <summary>Reads the run's durable event log from a cursor.</summary>
    ReadEvents,

    /// <summary>Tells the node the events through a sequence number were stored; the node may drop them.</summary>
    AcknowledgeEvents,

    /// <summary>Kills the run's whole process tree.</summary>
    Cancel,

    /// <summary>Streams one artefact the run produced.</summary>
    FetchArtifact,
}

/// <summary>
/// Names shared by the controller and Leaf Node for the <c>build.v1</c> runtime: a node's owner provisions a manifest of
/// named recipes (<c>node-recipes.v1</c>, <c>docs/node-recipes-v1.md</c>) and the server may only start one of them, at a
/// recipe commit already on <c>origin/main</c>, with typed parameters. The runtime lives inside Leaf Node (no loopback
/// service); its registration names a virtual port so the server's forward addresses it like any runtime.
/// </summary>
public static class BuildRuntimeProtocol
{
    public const string Kind = "build.v1";
    public const string ManifestSchema = "node-recipes.v1";
    public const string DefaultRuntimeId = "build";
    public const int DefaultVirtualPort = 18830;

    /// <summary>The largest command envelope (a grant with its payload) and the largest answer except an artefact.</summary>
    public const int MaxExchangeBodyBytes = 256 * 1024;

    public const int MaxEventBytesPerRead = 512 * 1024;
    public const int MaxEventTextBytes = 8 * 1024;
    public const int MaxResultBytes = 1024 * 1024;
    public const int MaxArtifacts = 256;
    public const long MaxArtifactBytes = 16L << 30;

    private static readonly IReadOnlyDictionary<BuildRuntimeOperation, string> CommandPaths =
        new Dictionary<BuildRuntimeOperation, string>
        {
            [BuildRuntimeOperation.Start] = "/build/v1/start",
            [BuildRuntimeOperation.Inspect] = "/build/v1/inspect",
            [BuildRuntimeOperation.ReadEvents] = "/build/v1/read-events",
            [BuildRuntimeOperation.AcknowledgeEvents] = "/build/v1/acknowledge-events",
            [BuildRuntimeOperation.Cancel] = "/build/v1/cancel",
            [BuildRuntimeOperation.FetchArtifact] = "/build/v1/fetch-artifact",
        };

    public static string PathFor(BuildRuntimeOperation operation) => CommandPaths[operation];

    public static BuildRuntimeOperation? OperationForPath(string path)
    {
        foreach (var (operation, commandPath) in CommandPaths)
            if (path == commandPath) return operation;
        return null;
    }

    private static readonly Regex RecipeName = new("^[a-z][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex RepoName = new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ArtifactNameGrammar = new("^[A-Za-z0-9][A-Za-z0-9._+-]{0,127}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool IsRecipeName(string? value) => value is not null && RecipeName.IsMatch(value);
    public static bool IsRepoName(string? value) => value is not null && RepoName.IsMatch(value);

    /// <summary>An artefact is a plain file name directly in the run's artefact folder: no separators, no leading dot.</summary>
    public static bool IsArtifactName(string? value) => value is not null && ArtifactNameGrammar.IsMatch(value) && !value.Contains("..", StringComparison.Ordinal);

    /// <summary>A lower-case 40-character commit SHA.</summary>
    public static bool IsCommitSha(string? value)
        => value is { Length: 40 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>A run id: 32 lower-case hex characters, minted by the node.</summary>
    public static bool IsRunId(string? value)
        => value is { Length: 32 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
