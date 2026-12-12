using System.Text.Json;

namespace RedCompute.NodeLink.Workspaces;

/// <summary>One bounded node-to-controller exchange. The workspace authority runs at the receiving end.</summary>
public static class WorkspaceProjectionLink
{
    private static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(8);

    public static async Task<WorkspaceProjectionReply> ExchangeAsync(LinkSession session,
        WorkspaceProjectionRequest request, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (session.Role != LinkRole.Node || !WorkspaceProjectionProtocol.Available(session))
            throw new LinkChannelResetException(LinkErrorCodes.ClassNotSupported, "Workspace projection requires an encrypted node link.");
        if (request.Binding?.Scope is not { } scope || !request.IsValid(scope.NodeId) || body.Length != request.RequestBytes)
            throw new ArgumentException("Invalid workspace request or body.", nameof(request));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ExchangeTimeout);
        var receiver = new ReceiveReply();
        var channel = await session.OpenChannelAsync(new ChannelOpenRequest(ChannelClasses.Blob.Name,
            Meta: WorkspaceProjectionProtocol.Metadata(request)), receiver, deadline.Token);
        try
        {
            await SendBodyAsync(channel, body, deadline.Token);
            channel.Close();
            return await receiver.Response.Task.WaitAsync(deadline.Token);
        }
        catch
        {
            channel.Reset(LinkErrorCodes.Closed, "Workspace request did not complete.");
            throw;
        }
    }

    public static ChannelAcceptance? Accept(LinkSession session, string nodeId, ChannelOpenInfo info,
        Func<WorkspaceProjectionRequest, ReadOnlyMemory<byte>, CancellationToken, Task<WorkspaceProjectionReply>> apply)
    {
        if (info.Class != ChannelClasses.Blob.Name || info.Meta?["protocol"] is not System.Text.Json.Nodes.JsonValue version
            || !version.TryGetValue<string>(out var protocol) || protocol != WorkspaceProjectionProtocol.Feature)
            return null;
        if (session.Role != LinkRole.Server || !WorkspaceProjectionProtocol.Available(session))
            throw new LinkChannelResetException(LinkErrorCodes.ClassNotSupported, "Workspace projection requires an encrypted node link.");

        WorkspaceProjectionRequest? request;
        try
        {
            request = info.Meta["request"]?.Deserialize<WorkspaceProjectionRequest>(LinkProtocol.Json);
        }
        catch (JsonException) { request = null; }
        if (request?.IsValid(nodeId) != true)
            throw new LinkChannelResetException(LinkErrorCodes.InvalidParams, "Invalid workspace request.");

        return new ChannelAcceptance(new ReceiveRequest(request, apply));
    }

    private static async Task SendBodyAsync(LinkChannelHandle channel, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        while (!body.IsEmpty)
        {
            var length = Math.Min(body.Length, WorkspaceProjectionProtocol.ChunkBytes);
            await channel.SendAsync(body[..length], ct);
            body = body[length..];
        }
    }

    private sealed class ReceiveReply : IChannelHandler
    {
        private readonly MemoryStream _body = new();
        internal TaskCompletionSource<WorkspaceProjectionReply> Response { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            if (_body.Length + data.Payload.Length > WorkspaceProjectionProtocol.MaxBodyBytes)
                channel.Reset(LinkErrorCodes.MessageTooLarge, "Workspace response exceeds the body limit.");
            else
                _body.Write(data.Payload.Span);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            WorkspaceProjectionStatus? status;
            try { status = JsonSerializer.Deserialize<WorkspaceProjectionStatus>(channel.RemoteClosePayload.Span, LinkProtocol.Json); }
            catch (JsonException) { status = null; }

            if (status is null || status.StatusCode is < 200 or > 599 || status.Length != _body.Length)
            {
                var error = new LinkChannelResetException(LinkErrorCodes.InvalidParams, "Invalid workspace response.");
                Response.TrySetException(error);
                channel.Reset(error.Code, error.Message);
            }
            else
                Response.TrySetResult(new(status, _body.ToArray()));
            return ValueTask.CompletedTask;
        }

        public void OnReset(LinkChannelHandle channel, string code, string message)
            => Response.TrySetException(new LinkChannelResetException(code, message));
    }

    private sealed class ReceiveRequest(WorkspaceProjectionRequest request,
        Func<WorkspaceProjectionRequest, ReadOnlyMemory<byte>, CancellationToken, Task<WorkspaceProjectionReply>> apply) : IChannelHandler
    {
        private readonly MemoryStream _body = new();

        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct)
        {
            if (_body.Length + data.Payload.Length > request.RequestBytes)
                channel.Reset(LinkErrorCodes.MessageTooLarge, "Workspace request exceeds its declared body.");
            else
                _body.Write(data.Payload.Span);
            return ValueTask.CompletedTask;
        }

        public async ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct)
        {
            if (_body.Length != request.RequestBytes)
            {
                channel.Reset(LinkErrorCodes.InvalidParams, "Incomplete workspace request.");
                return;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(ExchangeTimeout);
            try
            {
                var reply = await apply(request, _body.GetBuffer().AsMemory(0, (int)_body.Length), deadline.Token);
                if (reply.Body.Length > WorkspaceProjectionProtocol.MaxBodyBytes)
                {
                    channel.Reset(LinkErrorCodes.MessageTooLarge, "Workspace response exceeds the body limit.");
                    return;
                }
                await SendBodyAsync(channel, reply.Body, deadline.Token);
                channel.Close(JsonSerializer.SerializeToUtf8Bytes(reply.Status with { Length = reply.Body.Length }, LinkProtocol.Json));
            }
            catch (OperationCanceledException)
            {
                channel.Reset(LinkErrorCodes.Closed, "Workspace operation timed out or disconnected.");
            }
            catch (Exception)
            {
                channel.Reset(LinkErrorCodes.Internal, "Workspace operation failed.");
            }
        }

        public void OnReset(LinkChannelHandle channel, string code, string message) { }
    }
}
