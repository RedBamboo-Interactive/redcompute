namespace RedCompute.NodeLink;

/// <summary>Only a pinned asset-home NodeLink may negotiate this bounded, non-durable backup channel.</summary>
public static class AssetSnapshotLink
{
    public const string Feature = "asset.snapshot.v1";
    public const string Channel = "asset.snapshot";
    public const string SubProtocol = "leaf-asset-snapshot.v1";
    public const int MaxMessageBytes = 64 * 1024;
    public const byte Start = 1, Request = 2, RequestBody = 3, Reply = 4, ReplyBody = 5, Complete = 6;
}
