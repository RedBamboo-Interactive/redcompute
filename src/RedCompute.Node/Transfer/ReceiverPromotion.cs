using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedCompute.Node.Transfer;

/// <summary>Whether leaf-node may stop its receiver, and when not, why (logged, never sent).</summary>
public sealed record ReceiverStopVerdict(bool MayStop, string Reason);

/// <summary>
/// Decides, from the receiver's own state, whether it is still the fresh, unclaimed RedLeaf leaf-node installed or has
/// become (or is becoming) the Leaf's server. A receiver that accepted the source's writer grant, or is applying,
/// applied or quiet, or was claimed, is the new server and is never stopped. The evidence is read, never asked of the
/// source: the receiver's Leaf Move journal (<c>&lt;data root&gt;/.leaf-move/offsite-staging/restore.json</c>: RedLeaf's
/// <c>LeafMoveJournal</c> keeps it in an <c>OffsiteStaging</c> whose backups directory is <c>&lt;data root&gt;/.leaf-move</c>,
/// so its root is that folder's <c>offsite-staging</c>; a hand-back uses <c>.leaf-move-return</c> the same way) and its
/// setup status. It fails safe: anything unreadable, unknown or contradictory says
/// "do not stop".
/// </summary>
public static class ReceiverPromotion
{
    /// <summary>Journal states before the grant: staging, a verified copy waiting, or an attempt that ended.</summary>
    private static readonly string[] BeforeGrant = ["staging", "ready", "failed", "cancelled"];

    /// <summary>RedLeaf's setup states of a receiver nobody claimed (<c>ready</c> means claimed).</summary>
    private static readonly string[] Unclaimed = ["setup", "needs_admin"];

    /// <summary>RedLeaf's <c>LeafMoveJournal</c> folder of a restore (the backups directory of its staging).</summary>
    public const string MoveFolder = ".leaf-move";

    /// <summary>The folder of a hand-back (return) journal.</summary>
    public const string ReturnFolder = ".leaf-move-return";

    /// <summary>RedLeaf's <c>OffsiteStaging.FolderName</c>, under either journal folder.</summary>
    public const string StagingFolder = "offsite-staging";

    /// <summary>Where RedLeaf writes the restore journal of a receiver whose data root is <paramref name="dataRoot"/>.</summary>
    public static string JournalFile(string dataRoot) => Path.Combine(dataRoot, MoveFolder, StagingFolder, "restore.json");

    public static ReceiverStopVerdict Assess(ReceiverLayout layout, ReceiverProbe probe)
    {
        if (!probe.Answers) return new(false, "the receiver does not answer, so its state cannot be read");
        if (!probe.IsRedLeaf) return new(false, "what answers on the receiver's port is not a RedLeaf");
        if (probe.SetupState is not { } setup || !Unclaimed.Contains(setup, StringComparer.Ordinal))
            return new(false, $"the receiver's setup state is '{probe.SetupState ?? "unknown"}', not an unclaimed one");
        return FromFiles(layout);
    }

    /// <summary>
    /// Whether an installed receiver may be reused (installed over, or switched back on) for a new transfer, from its files
    /// alone: a stopped receiver answers nothing, so its setup state can't be asked. The same journal rules as a stop: a receiver
    /// that accepted a writer grant or was promoted is the Leaf's server (perhaps switched off by a rollback) and is never
    /// reused, and anything unreadable refuses too.
    /// </summary>
    public static ReceiverStopVerdict AssessReuse(ReceiverLayout layout) => FromFiles(layout);

    private static ReceiverStopVerdict FromFiles(ReceiverLayout layout)
    {
        try
        {
            var root = layout.DataRoot();
            if (Directory.Exists(Path.Combine(root, ReturnFolder)))
                return new(false, "the receiver has a return journal");
            var file = JournalFile(root);
            if (!File.Exists(file))
            {
                if (!Directory.Exists(Path.Combine(root, MoveFolder)))
                    return new(true, "no Leaf Move folder: a fresh unclaimed receiver");
                return HoldsOnlyTheTransferChannel(root)
                    ? new(true, "no restore journal, and the Leaf Move folder holds only the transfer channel (its repository and state): nothing was restored")
                    : new(false, "the receiver has a Leaf Move folder but no restore journal in it, so its state cannot be read");
            }
            var journal = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
            var state = Member(journal, "state")?.GetValue<string>();
            if (state is null || !BeforeGrant.Contains(state, StringComparer.Ordinal))
                return new(false, $"the receiver's restore journal is '{state ?? "unreadable"}'");
            var cutover = Member(journal, "cutover");
            if (cutover is not null and not JsonObject) return new(false, "the receiver's restore journal has an unreadable cutover");
            if (cutover is JsonObject cut)
            {
                if (Member(cut, "accepted") is not null && Member(cut, "accepted")!.GetValue<bool>())
                    return new(false, "the receiver accepted the source's writer grant");
                if (Member(cut, "acceptedGrant") is not null) return new(false, "the receiver holds an accepted writer grant");
            }
            return new(true, $"restore journal '{state}', no writer grant accepted");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
                                          or FormatException)
        {
            return new(false, "the receiver's restore journal could not be read");
        }
    }

    /// <summary>RedLeaf's <c>LeafMoveTransferChannel</c> folder under the staging root: <c>channel.json</c>, <c>channel.pk8</c>
    /// and <c>repository/</c>. The channel opens (with the source's stage) before any restore journal exists.</summary>
    public const string ChannelFolder = "transfer-channel";

    private static readonly string[] ChannelFiles = ["channel.json", "channel.pk8"];
    private const string ChannelRepository = "repository";

    /// <summary>True only when <c>.leaf-move</c> is exactly <c>offsite-staging/transfer-channel/{channel.json, channel.pk8,
    /// repository/}</c> (every part optional: an empty <c>.leaf-move</c> or an empty <c>offsite-staging</c>, what a reclaimed channel leaves, holds no state either): no incoming, ready or cluster parts, no link,
    /// nothing unrecognised. The repository's own content is the channel's and is not read.</summary>
    private static bool HoldsOnlyTheTransferChannel(string root)
    {
        var move = Path.Combine(root, MoveFolder);
        var staging = Path.Combine(move, StagingFolder);
        var channel = Path.Combine(staging, ChannelFolder);
        if (!OnlyDirectories(move, [StagingFolder])) return false;
        // An empty folder holds no state: a channel reclaimed after a failed seed leaves .leaf-move/offsite-staging empty.
        if (!Directory.Exists(staging)) return true;
        if (!OnlyDirectories(staging, [ChannelFolder])) return false;
        if (!Directory.Exists(channel)) return true;
        if (IsLink(channel)) return false;
        foreach (var entry in new DirectoryInfo(channel).EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            var ok = entry is DirectoryInfo
                ? string.Equals(entry.Name, ChannelRepository, StringComparison.Ordinal)
                : ChannelFiles.Contains(entry.Name, StringComparer.Ordinal);
            if (!ok) return false;
        }
        return true;
    }

    private static bool OnlyDirectories(string folder, string[] allowed)
    {
        if (!Directory.Exists(folder) || IsLink(folder)) return false;
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            if (entry is not DirectoryInfo || IsLink(entry.FullName) || !allowed.Contains(entry.Name, StringComparer.Ordinal))
                return false;
        return true;
    }

    private static bool IsLink(string path)
    {
        var info = new DirectoryInfo(path);
        return info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    private static JsonNode? Member(JsonObject? json, string name)
    {
        if (json is null) return null;
        foreach (var (key, value) in json)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }
}
