using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using RedCompute.NodeLink;

namespace RedCompute.App.Services.Nodes;

public sealed partial class NodeAssetStoreRoutes
{
    public const string SnapshotRoute = "/nodes/internal/asset-snapshot/{nodeId}";
    private readonly ConcurrentDictionary<string, Guid> _snapshotOperations = new(StringComparer.Ordinal);

    /// <summary>
    /// A direct kernel connection to one confirmed, pinned NodeLink session. Only framed backup messages pass through.
    /// The kernel still owns admission to the repository. The relay never receives object-store credentials.
    /// </summary>
    private async Task HandleAssetSnapshotAsync(HttpContext context, string nodeId)
    {
        if (await AdmitAsync(context) is null) return;
        var (refusal, session, _, _) = Eligible(context, nodeId);
        if (refusal is not null)
        {
            await RefuseAsync(context, refusal);
            return;
        }
        if (!session!.HasFeature(AssetSnapshotLink.Feature))
        {
            await RefuseAsync(context, new(409, "feature_not_negotiated", "The node does not offer delegated asset snapshots."));
            return;
        }

        var operation = context.Request.Query["operationId"];
        var expectedLink = context.Request.Query["linkSessionId"];
        if (operation.Count != 1 || expectedLink.Count != 1 || !Guid.TryParseExact(operation[0], "D", out var operationId)
            || operationId == Guid.Empty || expectedLink[0] != session.LinkSessionId
            || !context.WebSockets.IsWebSocketRequest
            || !context.WebSockets.WebSocketRequestedProtocols.Contains(AssetSnapshotLink.SubProtocol, StringComparer.Ordinal))
        {
            await RefuseAsync(context, new(400, "asset_snapshot_link_invalid", "A delegated snapshot needs its operation and current link."));
            return;
        }

        if (!_snapshotOperations.TryAdd(nodeId, operationId))
        {
            await RefuseAsync(context, new(409, "asset_snapshot_active", "This node already has an admitted asset snapshot."));
            return;
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync(AssetSnapshotLink.SubProtocol);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var relay = new SnapshotRelay(socket, lifetime);
            LinkChannelHandle? channel = null;
            try
            {
                channel = await session.OpenChannelAsync(new ChannelOpenRequest(AssetSnapshotLink.Channel,
                    Meta: new JsonObject { ["operationId"] = operationId.ToString("D"), ["linkSessionId"] = session.LinkSessionId }),
                    relay, lifetime.Token);
                await relay.CopyToNodeAsync(channel, lifetime.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or LinkChannelResetException)
            {
                channel?.Reset(LinkErrorCodes.Closed, "The delegated snapshot connection ended.");
            }
            finally
            {
                await lifetime.CancelAsync();
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    socket.Abort();
            }
        }
        finally { _snapshotOperations.TryRemove(nodeId, out _); }
    }

    private sealed class SnapshotRelay(WebSocket socket, CancellationTokenSource lifetime) : IChannelHandler
    {
        internal async Task CopyToNodeAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            var buffer = new byte[AssetSnapshotLink.MaxMessageBytes];
            while (true)
            {
                var used = 0;
                ValueWebSocketReceiveResult read;
                do
                {
                    read = await socket.ReceiveAsync(buffer.AsMemory(used), ct);
                    if (read.MessageType == WebSocketMessageType.Close)
                    {
                        channel.Close();
                        return;
                    }
                    used += read.Count;
                    if (read.MessageType != WebSocketMessageType.Binary || (used == buffer.Length && !read.EndOfMessage))
                    {
                        channel.Reset(LinkErrorCodes.Closed, "Invalid delegated snapshot frame.");
                        return;
                    }
                } while (!read.EndOfMessage);
                if (used == 0)
                {
                    channel.Reset(LinkErrorCodes.Closed, "Empty delegated snapshot frame.");
                    return;
                }
                await channel.SendAsync(buffer.AsMemory(0, used), ct);
            }
        }

        public async ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            if (data.Payload.IsEmpty || data.Payload.Length > AssetSnapshotLink.MaxMessageBytes)
            {
                channel.Reset(LinkErrorCodes.Closed, "Invalid delegated snapshot frame.");
                return;
            }
            using var active = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await socket.SendAsync(data.Payload, WebSocketMessageType.Binary, true, active.Token);
        }

        public async ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            // Let the pending receive finish the WebSocket close handshake without dropping queued data.
            lifetime.CancelAfter(WebSocketLinkTransport.CloseHandshake);
            using var closing = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token);
            channel.Close();
        }

        public void OnReset(LinkChannelHandle channel, string code, string message)
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }
}
