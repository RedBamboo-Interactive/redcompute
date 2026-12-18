using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedCompute.Node.Transfer;

/// <summary>Whether leaf-node may stop its receiver, and when not, why (logged, never sent).</summary>
public sealed record ReceiverStopVerdict(bool MayStop, string Reason);

/// <summary>
/// Decides, from the receiver's own state, whether it is still the fresh, unclaimed RedLeaf leaf-node installed or has
/// become (or is becoming) the Leaf's server. A receiver that accepted the source's writer grant, or is applying,
/// applied or quiet, or was claimed, is the new server and is never stopped. The evidence is read, never asked of the
/// source: the receiver's Leaf Move journal (<c>&lt;data root&gt;/.leaf-move/restore.json</c>, RedLeaf's
/// <c>LeafMoveJournal</c>) and its setup status. It fails safe: anything unreadable, unknown or contradictory says
/// "do not stop".
/// </summary>
public static class ReceiverPromotion
{
    /// <summary>Journal states before the grant: staging, a verified copy waiting, or an attempt that ended.</summary>
    private static readonly string[] BeforeGrant = ["staging", "ready", "failed", "cancelled"];

    /// <summary>RedLeaf's setup states of a receiver nobody claimed (<c>ready</c> means claimed).</summary>
    private static readonly string[] Unclaimed = ["setup", "needs_admin"];

    public static ReceiverStopVerdict Assess(ReceiverLayout layout, ReceiverProbe probe)
    {
        if (!probe.Answers) return new(false, "the receiver does not answer, so its state cannot be read");
        if (!probe.IsRedLeaf) return new(false, "what answers on the receiver's port is not a RedLeaf");
        if (probe.SetupState is not { } setup || !Unclaimed.Contains(setup, StringComparer.Ordinal))
            return new(false, $"the receiver's setup state is '{probe.SetupState ?? "unknown"}', not an unclaimed one");
        try
        {
            var root = layout.DataRoot();
            if (Directory.Exists(Path.Combine(root, ".leaf-move-return")))
                return new(false, "the receiver has a return journal");
            var file = Path.Combine(root, ".leaf-move", "restore.json");
            if (!File.Exists(file)) return new(true, "no restore journal: a fresh unclaimed receiver");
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

    private static JsonNode? Member(JsonObject? json, string name)
    {
        if (json is null) return null;
        foreach (var (key, value) in json)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }
}
