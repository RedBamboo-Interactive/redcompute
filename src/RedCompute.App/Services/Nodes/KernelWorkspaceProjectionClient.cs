using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using RedBamboo.AppHost.Auth;
using RedCompute.NodeLink.Workspaces;

namespace RedCompute.App.Services.Nodes;

/// <summary>Forwards bounded workspace reads from a paired peer to the authoritative kernel.</summary>
internal sealed class KernelWorkspaceProjectionClient(SessionInputQueueStore queue, HttpClient kernel) : IDisposable
{
    private const int MaximumProbeBytes = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static KernelWorkspaceProjectionClient? ForLoopback(string url, JwtService jwt, SessionInputQueueStore queue)
    {
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri) || !uri.IsLoopback
            || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return null;

        var badge = new BadgeBearerHandler(() => jwt.GenerateServiceAccessToken("redcompute", roles: ["service"]))
        {
            InnerHandler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false },
        };
        return new(queue, new HttpClient(badge) { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(8) });
    }

    internal async Task<WorkspaceProjectionReply> ProjectAsync(string authenticatedNodeId, WorkspaceProjectionRequest request,
        ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (!request.IsValid(authenticatedNodeId))
            return WorkspaceProjectionReply.Error(422, "workspace_request_invalid");
        if (request.Operation is WorkspaceProjectionOperation.Commit or WorkspaceProjectionOperation.Receipt || !bytes.IsEmpty)
            return WorkspaceProjectionReply.Error(403, "workspace_read_only");

        if (await queue.ReadRemoteWorkspaceBindingAsync(request.Binding, authenticatedNodeId, ct) is not { } binding)
            return WorkspaceProjectionReply.Error(403, "workspace_binding_refused");

        var scope = new
        {
            binding.Scope.NodeId,
            binding.Scope.RuntimeId,
            SessionId = binding.Scope.LogicalSessionId,
            binding.Scope.Generation,
            binding.Scope.OwnerId,
            binding.AgentId,
        };
        var probe = request.Operation == WorkspaceProjectionOperation.Probe;
        using var message = probe
            ? new HttpRequestMessage(HttpMethod.Post, "api/compute/workspaces/probe") { Content = JsonContent.Create(scope) }
            : new HttpRequestMessage(HttpMethod.Post, "api/compute/workspaces/read")
            {
                Content = JsonContent.Create(new
                {
                    Scope = scope,
                    request.WorkspaceId,
                    Operation = request.Operation.ToString().ToLowerInvariant(),
                    request.Path,
                    request.Offset,
                    request.Length,
                }),
            };

        try
        {
            using var response = await kernel.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                return code switch
                {
                    401 or 403 => WorkspaceProjectionReply.Error(403, "workspace_binding_refused"),
                    404 when !probe => WorkspaceProjectionReply.Error(404, "workspace_entry_unavailable"),
                    409 => WorkspaceProjectionReply.Error(409, "workspace_name_collision"),
                    413 => WorkspaceProjectionReply.Error(413, "workspace_response_too_large"),
                    422 => WorkspaceProjectionReply.Error(422, "workspace_request_invalid"),
                    _ => WorkspaceProjectionReply.Error(503, "workspace_unavailable"),
                };
            }

            var limit = probe ? MaximumProbeBytes
                : request.Operation == WorkspaceProjectionOperation.Read ? request.Length : WorkspaceProjectionProtocol.MaxBodyBytes;
            var body = await ReadBoundedAsync(response.Content, limit, ct);
            if (body is null) return WorkspaceProjectionReply.Error(502, "workspace_response_invalid");
            if (!probe) return new(new(200, WorkspaceId: request.WorkspaceId, Length: body.Length), body);

            var approved = JsonSerializer.Deserialize<ProbeReply>(body, Json);
            return approved is { WorkspaceId: var id } && id != Guid.Empty
                ? new(new(200, WorkspaceId: id), []) : WorkspaceProjectionReply.Error(502, "workspace_response_invalid");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return WorkspaceProjectionReply.Error(503, "workspace_unavailable");
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, int maximum, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maximum) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        var buffer = new byte[Math.Min(WorkspaceProjectionProtocol.ChunkBytes, maximum + 1)];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (bytes.Length + read > maximum) return null;
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }

    public void Dispose() => kernel.Dispose();

    private sealed record ProbeReply(Guid WorkspaceId);
}
