using System.Text.Json;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node.Transfer;

/// <summary>The owner's local answer to "may a Leaf transfer use this machine": allowed or not, and since when.</summary>
public sealed record LeafTransferPermissionState(bool Allowed, DateTimeOffset? ChangedAt)
{
    public static readonly LeafTransferPermissionState Denied = new(false, null);
}

/// <summary>
/// <c>leaf-transfer.json</c> in the node's data folder (transfer ownership, slice 1a). Only the owner sets it, locally:
/// <c>leaf-node install --allow-leaf-transfer</c> turns it on, <c>--disallow-leaf-transfer</c> off, and an install with
/// neither keeps it (an upgrade never widens or narrows it). Nothing on the link can change it. A node lists
/// <c>leaf.transfer.v1</c> only while it reads allowed; a missing or unreadable file reads denied.
/// </summary>
public static class LeafTransferPermission
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static LeafTransferPermissionState Load(NodePaths paths)
    {
        try
        {
            if (!File.Exists(paths.TransferPermissionFile)) return LeafTransferPermissionState.Denied;
            return JsonSerializer.Deserialize<LeafTransferPermissionState>(File.ReadAllText(paths.TransferPermissionFile), Json)
                   ?? LeafTransferPermissionState.Denied;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return LeafTransferPermissionState.Denied;
        }
    }

    public static bool IsAllowed(NodePaths paths) => Load(paths).Allowed;

    /// <summary>Records the owner's answer atomically; returns whether it changed.</summary>
    public static bool Set(IExecutionHost host, NodePaths paths, bool allowed, DateTimeOffset now)
    {
        var current = Load(paths);
        if (current.Allowed == allowed && File.Exists(paths.TransferPermissionFile)) return false;
        host.Files.CreateDirectory(host.Path(paths.Data));
        host.Files.ReplaceAtomically(host.Path(paths.TransferPermissionFile),
            JsonSerializer.Serialize(new LeafTransferPermissionState(allowed, now), Json));
        return current.Allowed != allowed;
    }
}
