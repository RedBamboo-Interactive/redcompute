using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Transfer;

namespace RedCompute.Node.Transfer;

/// <summary>
/// The <c>transfer.http</c> forward's target: the receiver RedLeaf on loopback, and only two of its routes.
/// <list type="bullet">
/// <item><c>POST</c> <see cref="LeafTransferProtocol.RestorePath"/>, at most 1 MiB, whose JSON body's top-level
/// <c>operation</c> is <c>stage</c>, <c>status</c> or <c>cancel</c> (read from the bytes, which go on unchanged);</item>
/// <item><c>POST</c> <see cref="LeafTransferProtocol.WarmCataloguePath"/>, at most 512 MiB, streamed.</item>
/// </list>
/// No query string, no WebSocket, no other method. Of the server's headers only <c>content-type</c>, <c>accept</c> and the
/// setup-code header reach the receiver, so it sees a plain loopback request (RedLeaf's local setup trust: no
/// <c>Origin</c>, no <c>Sec-Fetch-Site</c>, no forwarding header); of its answer only <c>content-type</c>,
/// <c>cache-control</c> and <c>retry-after</c> come back. The exchange needs the owner's permission and a receiver this
/// node prepared, checked at OPEN. Bodies are never logged: one line per exchange (<see cref="LeafTransferRedaction.Describe"/>).
/// </summary>
internal sealed class ReceiverForwardTarget(TransferHost host, HttpMessageHandler? handler) : IForwardTarget
{
    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }, disposeHandler: handler is null)
    {
        Timeout = Timeout.InfiniteTimeSpan, // the forward's own bounds and the server's budget apply
    };

    public ForwardDecision Decide(ForwardOpen open)
    {
        if (open.Runtime != LeafTransferProtocol.ReceiverRuntime)
            return ForwardDecision.Refuse(ForwardErrorCodes.RuntimeUnknown, "A transfer forward reaches only the receiver RedLeaf.");
        if (!host.Allowed)
            return ForwardDecision.Refuse(LeafTransferErrors.NotAllowed, "This machine's owner has not allowed Leaf transfers here.");
        if (open.Mode != ForwardModes.Http || open.Method != "POST" || open.Query.Length != 0)
            return ForwardDecision.Refuse(ForwardErrorCodes.RouteNotAllowed, "A transfer forward is one POST without a query.");
        long cap;
        if (open.Path == LeafTransferProtocol.RestorePath) cap = LeafTransferProtocol.MaxRestoreBodyBytes;
        else if (open.Path == LeafTransferProtocol.WarmCataloguePath) cap = LeafTransferProtocol.MaxWarmCatalogueBytes;
        else return ForwardDecision.Refuse(ForwardErrorCodes.RouteNotAllowed, "Not a receiver route a transfer forwards.");
        if (!host.Supported || host.Layout?.Marker() is null)
            return ForwardDecision.Refuse(LeafTransferErrors.ReceiverNotPrepared, "No receiver RedLeaf was prepared on this node.");
        return ForwardDecision.Accept(cap);
    }

    public async Task<ForwardUpstreamResponse> ExchangeAsync(ForwardOpen open, ForwardDecision decision, Stream requestBody, CancellationToken ct)
    {
        var restore = open.Path == LeafTransferProtocol.RestorePath;
        string? operation = null;
        HttpContent content;
        long bytes;
        if (restore)
        {
            var buffer = new MemoryStream();
            await requestBody.CopyToAsync(buffer, ct);
            var body = buffer.ToArray();
            bytes = body.Length;
            operation = LeafTransferProtocol.RestoreOperation(body);
            if (!LeafTransferProtocol.IsForwardedRestoreOperation(operation))
            {
                host.Log.Info(LeafTransferRedaction.Describe(open.Path, null, bytes, null, LeafTransferErrors.OperationNotAllowed));
                throw new ForwardTargetException(LeafTransferErrors.OperationNotAllowed,
                    $"A transfer forwards only the restore operations {string.Join(", ", LeafTransferProtocol.RestoreOperations)}.");
            }
            content = new ByteArrayContent(body);
        }
        else
        {
            bytes = open.BodyBytes;
            content = new StreamContent(requestBody);
            if (open.BodyBytes >= 0) content.Headers.ContentLength = open.BodyBytes;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.ReceiverBase, open.Path)) { Content = content };
        foreach (var (name, value) in open.Headers)
        {
            var lower = name.ToLowerInvariant();
            if (!LeafTransferProtocol.ForwardedRequestHeaders.Contains(lower, StringComparer.Ordinal)) continue;
            if (lower == "content-type")
            {
                if (MediaTypeHeaderValue.TryParse(value, out var type)) content.Headers.ContentType = type;
            }
            else
            {
                request.Headers.TryAddWithoutValidation(lower, value);
            }
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            host.Log.Info(LeafTransferRedaction.Describe(open.Path, operation, bytes, null, LeafTransferErrors.ReceiverUnreachable));
            throw new ForwardTargetException(LeafTransferErrors.ReceiverUnreachable, "The receiver RedLeaf does not answer on loopback.");
        }
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            var lower = name.ToLowerInvariant();
            if (!LeafTransferProtocol.ForwardedResponseHeaders.Contains(lower, StringComparer.Ordinal)) continue;
            foreach (var value in values) headers.Add(new(lower, value));
        }
        host.Log.Info(LeafTransferRedaction.Describe(open.Path, operation, bytes, (int)response.StatusCode, "forwarded"));
        // A cancel the receiver accepted ends the transfer: once its answer is out, the receiver (never promoted: the
        // journal says so) is stopped. A refused cancel (409: past the grant) stops nothing.
        var cancelled = restore && operation == "cancel" && response.IsSuccessStatusCode;
        return new ForwardUpstreamResponse((int)response.StatusCode, headers, await response.Content.ReadAsStreamAsync(ct),
            new AfterResponse(response, cancelled ? () => host.ScheduleStop("transfer cancelled") : null));
    }

    public Task<WebSocket> ConnectAsync(ForwardOpen open, ForwardDecision decision, CancellationToken ct)
        => throw new ForwardTargetException(ForwardErrorCodes.RouteNotAllowed, "A transfer forward carries no WebSocket.");

    private sealed class AfterResponse(HttpResponseMessage response, Action? after) : IDisposable
    {
        public void Dispose()
        {
            response.Dispose();
            after?.Invoke();
        }
    }
}
