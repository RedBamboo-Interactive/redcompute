using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using RedBamboo.AppHost.Auth;
using RedCompute.NodeLink.Workspaces;

namespace RedCompute.App.Services.Nodes;

/// <summary>Forwards scoped workspace operations from a paired peer to the authoritative kernel.</summary>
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
        var save = WorkspaceProjectionProtocol.IsSave(request.Operation);
        var mutation = save || request.Operation == WorkspaceProjectionOperation.Receipt;
        if (bytes.Length != (save ? request.Length : 0))
            return WorkspaceProjectionReply.Error(422, "workspace_request_invalid");

        // Generation zero can prepare its mount before start. Save authority begins with the active binding.
        if (await queue.ReadRemoteWorkspaceBindingAsync(request.Binding, authenticatedNodeId, ct,
                allowPendingStart: !mutation) is not { } binding)
            return WorkspaceProjectionReply.Error(403, "workspace_binding_refused");

        var scope = new KernelScope(binding.Scope.NodeId, binding.Scope.RuntimeId, binding.Scope.LogicalSessionId,
            binding.Scope.Generation, binding.Scope.OwnerId, binding.AgentId);
        var probe = request.Operation == WorkspaceProjectionOperation.Probe;
        using var message = request.Operation switch
        {
            WorkspaceProjectionOperation.Probe => Post("probe", scope),
            WorkspaceProjectionOperation.Commit or WorkspaceProjectionOperation.Create => Post("commit", new
            {
                Scope = scope,
                request.WorkspaceId,
                request.OperationId,
                request.PageId,
                request.BaseRevision,
                request.ParentId,
                request.Path,
                Content = bytes.ToArray(),
            }),
            WorkspaceProjectionOperation.Receipt => Post("receipt", new { Scope = scope, request.WorkspaceId, request.OperationId }),
            _ => Post("read", new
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
            if (mutation)
                return await ReadMutationReplyAsync(response, request.WorkspaceId!.Value, ct);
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

    private static HttpRequestMessage Post<T>(string operation, T body)
        => new(HttpMethod.Post, "api/compute/workspaces/" + operation) { Content = JsonContent.Create(body) };

    private static async Task<WorkspaceProjectionReply> ReadMutationReplyAsync(HttpResponseMessage response,
        Guid workspaceId, CancellationToken ct)
    {
        var body = await ReadBoundedAsync(response.Content, MaximumProbeBytes, ct);
        if (response.IsSuccessStatusCode)
        {
            var receipt = body is null ? null : JsonSerializer.Deserialize<ReceiptReply>(body, Json);
            return (int)response.StatusCode == 200 && receipt is { Revision: > 0 }
                ? new(new(200, Revision: receipt.Revision, WorkspaceId: workspaceId), [])
                : WorkspaceProjectionReply.Error(502, "workspace_response_invalid");
        }

        var failure = body is null || body.Length == 0 ? null : JsonSerializer.Deserialize<MutationError>(body, Json);
        var code = (int)response.StatusCode;
        var failureCode = failure?.Error ?? "";
        return (code, failureCode) switch
        {
            (403, "workspace_read_only") => WorkspaceProjectionReply.Error(403, "workspace_read_only"),
            (401 or 403, _) => WorkspaceProjectionReply.Error(403, "workspace_binding_refused"),
            (404, "workspace_entry_unavailable" or "workspace_receipt_unavailable") =>
                WorkspaceProjectionReply.Error(404, failureCode),
            (409, "workspace_revision_conflict" or "workspace_operation_conflict") =>
                WorkspaceProjectionReply.Error(409, failureCode),
            (413, _) => WorkspaceProjectionReply.Error(413, "workspace_response_too_large"),
            (422, _) => WorkspaceProjectionReply.Error(422, "workspace_request_invalid"),
            _ => WorkspaceProjectionReply.Error(503, "workspace_unavailable"),
        };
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

    private sealed record KernelScope(string NodeId, string RuntimeId, string SessionId, long Generation, string OwnerId,
        Guid AgentId);
    private sealed record ProbeReply(Guid WorkspaceId);
    private sealed record ReceiptReply(uint Revision);
    private sealed record MutationError(string Error);
}
