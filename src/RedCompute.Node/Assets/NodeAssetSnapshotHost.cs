using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

internal sealed class NodeAssetSnapshotHost(string nodeId, NodeAssetSnapshotWorker worker, NodeLog log)
{
    private readonly string _nodeId = nodeId;
    private readonly NodeAssetSnapshotWorker _worker = worker;
    private readonly NodeLog _log = log;
    private int _active;

    internal ChannelAcceptance Accept(LinkSession session, ChannelOpenInfo open)
    {
        if (!session.HasFeature(AssetSnapshotLink.Feature) || session.PeerStaticKey is null || !_worker.Available
            || open.Meta is not { Count: 2 } meta || meta["linkSessionId"] is not JsonValue link
            || !link.TryGetValue<string>(out var linkId) || linkId != session.LinkSessionId
            || meta["operationId"] is not JsonValue id || !id.TryGetValue<string>(out var operationId)
            || !Guid.TryParseExact(operationId, "D", out var operation) || operation == Guid.Empty)
            throw new LinkChannelResetException(LinkErrorCodes.Closed, "No valid pinned delegated snapshot operation.");
        return new ChannelAcceptance(new Operation(this, session, operation));
    }

    private sealed class Operation(NodeAssetSnapshotHost host, LinkSession session, Guid operation)
        : IChannelHandler, IChannelOpenedHandler
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _request = new(1);
        private readonly Channel<byte[]> _incoming = Channel.CreateBounded<byte[]>(8);
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private sealed record Start(Guid OperationId, string InventorySha256, string Password, string InstallationId);
        private sealed record Reply(int Status, long Size, string ContentType, int Length, string? ContentRange);

        public void OnOpened(LinkChannelHandle channel) => _ = Task.Run(() => RunAsync(channel));

        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            if (data.Payload.IsEmpty || data.Payload.Length > AssetSnapshotLink.MaxMessageBytes)
            {
                channel.Reset(LinkErrorCodes.Closed, "Invalid delegated snapshot message.");
                return ValueTask.CompletedTask;
            }
            return _incoming.Writer.WriteAsync(data.Payload.ToArray(), ct);
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            Stop();
            channel.Close();
            return ValueTask.CompletedTask;
        }

        public void OnReset(LinkChannelHandle channel, string code, string message) => Stop();

        private void Stop()
        {
            _incoming.Writer.TryComplete();
            try { _stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private async Task RunAsync(LinkChannelHandle channel)
        {
            if (Interlocked.Exchange(ref host._active, 1) != 0)
            {
                channel.Reset(LinkErrorCodes.Closed, "An asset snapshot is already active on this node.");
                return;
            }
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                host._log.Info("Delegated asset snapshot received on the pinned node link.");
                var start = await ReadControlAsync<Start>(AssetSnapshotLink.Start, limit.Token);
                if (start.OperationId != operation || !AssetIds.IsSha256(start.Password) || !AssetIds.IsSha256(start.InventorySha256))
                    throw new InvalidDataException("Invalid delegated snapshot start.");
                var localPassword = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                var loopback = new SnapshotResticLoopback(localPassword, host._log);
                var port = loopback.Start();
                var listen = loopback.ServeAsync((request, token) => ExchangeAsync(channel, request, token), _stop.Token);
                try
                {
                    var backup = host._worker.BackupAsync(host._nodeId, start.InstallationId, start.InventorySha256, port, start.Password, localPassword, _stop.Token);
                    if (await Task.WhenAny(backup, listen) == listen)
                    {
                        await _stop.CancelAsync();
                        try { await backup; }
                        catch (OperationCanceledException) { }
                        await listen;
                        throw new IOException("The worker repository adapter stopped.");
                    }
                    var snapshot = await backup;
                    await SendControlAsync(channel, AssetSnapshotLink.Complete, new { snapshotId = snapshot }, _stop.Token);
                    channel.Close();
                }
                finally
                {
                    await _stop.CancelAsync();
                    await listen;
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException or
                                          ChannelClosedException or JsonException or InvalidDataException or LinkChannelResetException or AssetRefusedException
                                          or System.ComponentModel.Win32Exception)
            {
                host._log.Warn($"Delegated asset snapshot failed ({error.GetType().Name}).");
                channel.Reset(LinkErrorCodes.Closed, "The delegated snapshot worker did not complete.");
            }
            finally
            {
                Stop();
                _request.Dispose();
                _stop.Dispose();
                Interlocked.Exchange(ref host._active, 0);
            }
        }

        private async Task<SnapshotRepositoryResponse> ExchangeAsync(LinkChannelHandle channel,
            SnapshotRepositoryRequest request, CancellationToken ct)
        {
            await _request.WaitAsync(ct);
            try
            {
                if (!session.IsAttached) throw new IOException("The delegated node link disconnected.");
                await SendControlAsync(channel, AssetSnapshotLink.Request, new
                {
                    request.Method, request.Kind, request.Name, length = request.Body.Length, request.RangeStart, request.RangeEnd
                }, ct);
                for (var offset = 0; offset < request.Body.Length;)
                {
                    var count = Math.Min(AssetSnapshotLink.MaxMessageBytes - 1, request.Body.Length - offset);
                    var frame = new byte[count + 1];
                    frame[0] = AssetSnapshotLink.RequestBody;
                    request.Body.AsSpan(offset, count).CopyTo(frame.AsSpan(1));
                    await channel.SendAsync(frame, ct);
                    offset += count;
                }
                var reply = await ReadControlAsync<Reply>(AssetSnapshotLink.Reply, ct);
                if (reply.Status is < 200 or > 599 || reply.Size < 0 || reply.Length is < 0 or > SnapshotResticLoopback.MaxObjectBytes
                    || (request.Method == "HEAD" ? reply.Length != 0 : reply.Length != reply.Size)
                    || reply.ContentType is not ("application/octet-stream" or "application/vnd.x.restic.rest.v2")
                    || reply.ContentRange is { } range && range.Any(c => !char.IsAsciiDigit(c) && !"bytes -/".Contains(c)))
                    throw new InvalidDataException("Invalid delegated repository response.");

                var body = new byte[reply.Length];
                for (var offset = 0; offset < body.Length;)
                {
                    var frame = await _incoming.Reader.ReadAsync(ct);
                    if (frame.Length < 2 || frame[0] != AssetSnapshotLink.ReplyBody || frame.Length - 1 > body.Length - offset)
                        throw new InvalidDataException("Invalid delegated repository response body.");
                    frame.AsSpan(1).CopyTo(body.AsSpan(offset));
                    offset += frame.Length - 1;
                }
                return new SnapshotRepositoryResponse(reply.Status, reply.Size, reply.ContentType, body, reply.ContentRange);
            }
            finally { _request.Release(); }
        }

        private async Task<T> ReadControlAsync<T>(byte kind, CancellationToken ct) where T : class
        {
            var frame = await _incoming.Reader.ReadAsync(ct);
            if (frame.Length <= 1 || frame.Length > AssetSnapshotLink.MaxMessageBytes || frame[0] != kind)
                throw new InvalidDataException("Unexpected delegated snapshot message.");
            return JsonSerializer.Deserialize<T>(frame.AsSpan(1), Json) ?? throw new InvalidDataException("Missing snapshot message.");
        }

        private static ValueTask SendControlAsync<T>(LinkChannelHandle channel, byte kind, T value, CancellationToken ct)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(value, Json);
            if (json.Length >= AssetSnapshotLink.MaxMessageBytes)
                throw new InvalidDataException("The delegated snapshot message is too large.");
            var frame = new byte[json.Length + 1];
            frame[0] = kind;
            json.CopyTo(frame.AsSpan(1));
            return channel.SendAsync(frame, ct);
        }
    }
}
