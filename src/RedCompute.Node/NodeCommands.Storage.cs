using System.Globalization;
using System.Text.Json.Nodes;
using RedCompute.Core.Storage;
using RedCompute.Node.Assets;
using RedCompute.Node.Control;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node;

public sealed partial class NodeCommands
{
    /// <summary>
    /// <c>leaf-node storage enable [--quota 50GB] | disable | status</c> (S8 product surface): the owner, on this machine,
    /// allows the paired Leaf to keep its files in this pairing's private store, up to a quota, or stops it. Nothing on the
    /// link can do any of this. Turning it off refuses every read, write and delete at once and deletes nothing. The
    /// running agent is told at once: operations in flight end, and its next hello lists <c>asset.store.v1</c> exactly
    /// while the store is on.
    /// </summary>
    private async Task<int> StorageAsync(string[] args, CancellationToken ct)
    {
        if (args.Length < 1) throw new NodeCommandException("usage", Usage, NodeExitCodes.Usage);
        var sub = args[0];
        var options = ParseOptions(args.Skip(1).ToArray());
        if (sub == "recover-placement")
        {
            if (options.Any(option => option.Key != "discard-invalid" || option.Value is not null))
                throw new NodeCommandException("usage", "Use leaf-node storage recover-placement [--discard-invalid].", NodeExitCodes.Usage);
            try
            {
                NodeStoragePlacement.RefuseRedirected(env.Paths.Anchor);
                var placement = NodeStorageRoots.RecoverPlacement(env.Paths.Anchor, options.ContainsKey("discard-invalid"));
                output.WriteLine(placement is null
                    ? "No published placement record. Leaf Node uses its default storage locations."
                    : $"Node storage placement is available at generation {placement.Generation}.");
                return NodeExitCodes.Ok;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Text.Json.JsonException or ArgumentException)
            {
                throw new NodeCommandException("node_placement_recovery_refused", error.Message, NodeExitCodes.Refused, error);
            }
        }
        if (sub == "locations")
        {
            var includeDetails = options.TryGetValue("details", out var value) && value is null;
            if (options.Count != (includeDetails ? 1 : 0))
                throw new NodeCommandException("usage", "Use leaf-node storage locations [--details].", NodeExitCodes.Usage);
            var report = Reports.NodeStorageLocationReport.Observe(env.Paths, env.StateStore.Load().Pairing,
                env.Time, includeDetails, ct);
            output.WriteLine(System.Text.Json.JsonSerializer.Serialize(report, NodeStateStore.Json));
            return NodeExitCodes.Ok;
        }
        if (sub == "workspace-location")
        {
            if (options.Count != 2) throw new NodeCommandException("usage",
                "Use leaf-node storage workspace-location --mount-root <folder> --recovery-root <folder>.", NodeExitCodes.Usage);
            try
            {
                var selected = NodeStoragePlacement.SetWorkspace(env.Paths, Require(options, "mount-root"),
                    Require(options, "recovery-root"));
                output.WriteLine(System.Text.Json.JsonSerializer.Serialize(selected, NodeStateStore.Json));
                return NodeExitCodes.Ok;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or System.Text.Json.JsonException or InvalidDataException)
            {
                throw new NodeCommandException("workspace_location_unavailable", error.Message, NodeExitCodes.Configuration, error);
            }
        }
        if (sub == "adoption-key") return PrepareAdoptionIdentity(options);
        if (sub == "prepare-adoption") return await PrepareAdoptionCustodyAsync(options, ct);
        if (sub == "discard-adoption")
        {
            output.WriteLine(DiscardAdoption(Require(options, "server"))
                ? "Forgot the prepared adoption: its key is deleted. The original folder is untouched."
                : "No adoption is prepared for that Leaf.");
            return NodeExitCodes.Ok;
        }

        var pairing = env.StateStore.Load().Pairing
                      ?? throw new NodeCommandException("not_paired", "This node is not paired: the store belongs to a pairing.", NodeExitCodes.Refused);
        var store = new AssetStore(env.Paths, env.Time);
        switch (sub)
        {
            case "enable":
            {
                var quota = options.TryGetValue("quota", out var text) ? ParseSize(text) : (long?)null;
                var state = store.Enable(pairing.NodeId, quota);
                env.Audit.Record("local", "asset-store-enable", "done", $"quota {state.QuotaBytes}");
                output.WriteLine($"This Leaf may keep its files here, up to {Size(state.QuotaBytes)} "
                    + $"({Size(state.UsedBytes)} in {state.Assets.Count} file(s) now). Turn it off with: leaf-node storage disable");
                if (pairing.ServerInstallId is not { Length: > 0 })
                    output.WriteLine("This pairing recorded no Leaf install id, so the node refuses every file operation "
                        + $"({AssetErrors.GrantMismatch}): unpair and pair again with a Leaf that sends it.");
                await NotifyAssetsAsync(ct);
                return NodeExitCodes.Ok;
            }
            case "adopt":
            {
                if (pairing.LinkPin is null || pairing.ServerInstallId is not { } installation)
                    throw new NodeCommandException("adoption_requires_pinned_pairing", "Adoption needs a pinned Leaf pairing.", NodeExitCodes.Refused);
                var quota = options.TryGetValue("quota", out var size) ? ParseSize(size) : (long?)null;
                AssetStoreState adopted;
                try
                {
                    adopted = await store.AdoptAsync(pairing.NodeId, installation, Require(options, "folder"),
                        Require(options, "inventory"), Require(options, "sha256"), quota, ct);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                              or System.Text.Json.JsonException or AssetRefusedException or ArgumentException)
                {
                    throw new NodeCommandException("asset_adoption_refused", error.Message, NodeExitCodes.Refused);
                }
                env.Audit.Record("local", "asset-store-adopt", "done", $"{adopted.Assets.Count} files enrolled");
                output.WriteLine($"Enrolled {adopted.Assets.Count} files ({Size(adopted.UsedBytes)}) at {adopted.AdoptedFiles}.");
                output.WriteLine($"Inventory SHA-256 {adopted.AdoptionManifestSha256}");
                await NotifyAssetsAsync(ct);
                return NodeExitCodes.Ok;
            }
            case "disable":
            {
                var state = store.Disable(pairing.NodeId);
                env.Audit.Record("local", "asset-store-disable", "done", $"{state.Assets.Count} file(s) kept");
                output.WriteLine($"Turned off: the Leaf can no longer read, write or delete files here. The {state.Assets.Count} "
                    + "file(s) it kept stay on this machine until you turn it on again and the Leaf brings them home.");
                await NotifyAssetsAsync(ct);
                return NodeExitCodes.Ok;
            }
            case "status":
            {
                var state = store.Load(pairing.NodeId);
                var figures = store.Figures(pairing.NodeId);
                output.WriteLine($"Leaf files for {pairing.NodeId}: {(state.Enabled ? "on" : "off")}, quota {Size(state.QuotaBytes)}, "
                    + $"{state.Assets.Count} file(s), {Size(state.UsedBytes)} used, {Size(figures.FreeBytes)} free on this disk.");
                if (pairing.ServerInstallId is not { Length: > 0 })
                    output.WriteLine($"This pairing recorded no Leaf install id, so every file operation is refused ({AssetErrors.GrantMismatch}).");
                return NodeExitCodes.Ok;
            }
            default:
                throw new NodeCommandException("usage", $"Unknown storage command '{sub}'.\n\n{Usage}", NodeExitCodes.Usage);
        }
    }

    /// <summary>A size: bytes, or a number with KB, MB, GB or TB (powers of 1024).</summary>
    internal static long ParseSize(string? text)
    {
        var value = (text ?? "").Trim().ToUpperInvariant();
        long unit = 1;
        foreach (var (suffix, factor) in new[] { ("TB", 1L << 40), ("GB", 1L << 30), ("MB", 1L << 20), ("KB", 1L << 10), ("B", 1L) })
        {
            if (!value.EndsWith(suffix, StringComparison.Ordinal)) continue;
            unit = factor;
            value = value[..^suffix.Length].Trim();
            break;
        }
        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) || number <= 0
            || number * unit > long.MaxValue)
            throw new NodeCommandException("usage", $"'{text}' is not a size: give bytes, or a number with KB, MB, GB or TB.", NodeExitCodes.Usage);
        return (long)(number * unit);
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " bytes",
    };

    private async Task NotifyAssetsAsync(CancellationToken ct)
    {
        if (await ControlClient.SendAsync(env.Paths, new JsonObject { ["verb"] = "assets" }, ct: ct) is null)
            output.WriteLine("Leaf Node is not running: it reads the change when it starts.");
    }
}
