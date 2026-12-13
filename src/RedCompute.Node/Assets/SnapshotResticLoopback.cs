using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RedCompute.Node.Assets;

internal sealed record SnapshotRepositoryRequest(string Method, string Kind, string? Name, byte[] Body, long? RangeStart, long? RangeEnd);
internal sealed record SnapshotRepositoryResponse(int Status, long Size, string ContentType, byte[] Body, string? ContentRange);

/// <summary>A private HTTP/1.1 adapter for the pinned restic client. It accepts only the repository's typed object operations.</summary>
internal sealed class SnapshotResticLoopback
{
    internal const int MaxObjectBytes = 32 * 1024 * 1024;
    private const int MaxHeaderBytes = 8192;
    private const int MaxClients = 4;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[] _authorization;

    private readonly NodeLog _log;

    internal SnapshotResticLoopback(string password, NodeLog log)
    {
        _log = log;
        _authorization = Encoding.ASCII.GetBytes("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("worker:" + password)));
    }

    internal int Start()
    {
        _listener.Start(MaxClients);
        return ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    internal async Task ServeAsync(Func<SnapshotRepositoryRequest, CancellationToken, Task<SnapshotRepositoryResponse>> handle,
        CancellationToken ct)
    {
        var active = new HashSet<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (active.Count >= MaxClients)
                {
                    var finished = await Task.WhenAny(active);
                    active.Remove(finished);
                    await finished;
                }
                var client = await _listener.AcceptTcpClientAsync(ct);
                active.Add(HandleAsync(client, handle, ct));
                var completed = active.Where(task => task.IsCompletedSuccessfully).ToArray();
                foreach (var task in completed) active.Remove(task);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _listener.Stop();
            try { await Task.WhenAll(active); }
            finally { CryptographicOperations.ZeroMemory(_authorization); }
        }
    }

    private async Task HandleAsync(TcpClient client,
        Func<SnapshotRepositoryRequest, CancellationToken, Task<SnapshotRepositoryResponse>> handle, CancellationToken ct)
    {
        using (client)
        {
            var stream = client.GetStream();
            try
            {
                var (status, request) = await ReadAsync(stream, ct);
                var answer = request is null ? new SnapshotRepositoryResponse(status, 0, "application/octet-stream", [], null)
                    : await handle(request, ct);
                if (request is null || answer.Status >= 400) _log.Info($"Delegated restic adapter {request?.Method ?? "invalid"} {request?.Kind ?? "request"} returned {answer.Status}.");
                var header = new StringBuilder($"HTTP/1.1 {answer.Status} Response\r\nConnection: close\r\n")
                    .Append("Content-Length: ").Append(answer.Size.ToString(CultureInfo.InvariantCulture))
                    .Append("\r\nContent-Type: ").Append(answer.ContentType).Append("\r\n");
                if (answer.ContentRange is not null) header.Append("Content-Range: ").Append(answer.ContentRange).Append("\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header.Append("\r\n").ToString()), ct);
                if (request?.Method != "HEAD" && answer.Body.Length != 0) await stream.WriteAsync(answer.Body, ct);
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    private async Task<(int Status, SnapshotRepositoryRequest? Request)> ReadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        var used = 0;
        var end = -1;
        while (used < buffer.Length && end < 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(used), ct);
            if (read == 0) return (400, null);
            used += read;
            end = buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
        }
        if (end < 0) return (431, null);

        var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first is not [var method, var path, "HTTP/1.1"] || method is not ("GET" or "HEAD" or "POST" or "DELETE")
            || !path.StartsWith("/backup/", StringComparison.Ordinal))
            return (400, null);
        var parts = path["/backup/".Length..].Split('/');
        if (parts is not ["config"]
            && (parts is not [("data" or "index" or "keys" or "locks" or "snapshots"), var id]
                || id.Length != 0 && !RedCompute.NodeLink.Assets.AssetIds.IsSha256(id)))
            return (400, null);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0 || !headers.TryAdd(line[..separator], line[(separator + 1)..].Trim()))
                return (400, null);
        }
        if (!headers.TryGetValue("Authorization", out var auth)
            || !CryptographicOperations.FixedTimeEquals(_authorization, Encoding.ASCII.GetBytes(auth)))
            return (403, null);

        if (headers.ContainsKey("Transfer-Encoding")) return (400, null);
        var length = 0;
        if ((headers.TryGetValue("Content-Length", out var text)
            && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out length) || length > MaxObjectBytes))
            || (method == "POST" ? length == 0 : length != 0))
            return (413, null);
        long? rangeStart = null;
        long? rangeEnd = null;
        if (headers.TryGetValue("Range", out var range))
        {
            var bounds = range.StartsWith("bytes=", StringComparison.Ordinal) ? range[6..].Split('-') : [];
            if (method != "GET" || bounds is not [var start, var last]
                || !long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                return (416, null);
            rangeStart = offset;
            if (last.Length != 0)
            {
                if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var through) || through < offset)
                    return (416, null);
                rangeEnd = through;
            }
        }
        if (headers.TryGetValue("Expect", out var expectation))
        {
            if (method != "POST" || !expectation.Equals("100-continue", StringComparison.OrdinalIgnoreCase)) return (417, null);
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);
        }

        var body = new byte[length];
        var present = used - (end + 4);
        if (present > length) return (400, null);
        buffer.AsSpan(end + 4, present).CopyTo(body);
        await stream.ReadExactlyAsync(body.AsMemory(present), ct);
        var name = parts.Length == 2 && parts[1].Length != 0 ? parts[1] : null;
        return (200, new SnapshotRepositoryRequest(method, parts[0], name, body, rangeStart, rangeEnd));
    }
}
