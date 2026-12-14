using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using RedCompute.NodeLink.Workspaces;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services.Nodes;

/// <summary>A local-only hook capability scoped to a signed remote mount and its native runtime session.</summary>
internal sealed class RemoteClaudeWorkspaceSaveHook(SessionInputQueueService queue)
{
    internal const string Route = "/runtime/workspace/claude/save-outcome";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private Uri? _endpoint;

    internal IDisposable Attach(RemoteSessionLifecycleRuntime runtime, Uri address)
    {
        _endpoint = new Uri(address, Route);
        return ClaudeWorkspaceSaveHookScope.ResolveOnWorker(sessionId =>
            runtime.FindWorkspaceHookBinding(sessionId) is { } binding ? Issue(runtime, binding, sessionId) : null);
    }

    internal ClaudeWorkspaceSaveHook? Issue(RemoteSessionLifecycleRuntime runtime, WorkspaceMountBinding binding,
        string runtimeSessionId)
    {
        if (_endpoint is null || runtime.WorkspaceHookControllerKey(binding) is not { } controllerKey)
            return null;
        var data = JsonSerializer.SerializeToUtf8Bytes(new Authorization(binding, runtimeSessionId), Json);
        var signature = Sign(data, controllerKey);
        return new(_endpoint, WebEncoders.Base64UrlEncode(data) + "." + WebEncoders.Base64UrlEncode(signature));
    }

    internal async Task<IResult> HandleAsync(HttpContext context, RemoteSessionLifecycleRuntime runtime)
    {
        if (context.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer)
            || context.Request.Headers[ClaudeWorkspaceSaveHook.Header] is not { Count: 1 } values
            || Authenticate(runtime, values[0]) is not { } authorization)
            return Results.StatusCode(403);

        if (context.Request.ContentLength > 12_288)
            return Results.StatusCode(413);
        var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false })
            limit.MaxRequestBodySize = 12_288;

        HookInput? call;
        try { call = await context.Request.ReadFromJsonAsync<HookInput>(context.RequestAborted); }
        catch (BadHttpRequestException error) { return Results.StatusCode(error.StatusCode); }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return Results.BadRequest(); }

        if (call is not { Event: "PostToolUse" or "PostToolUseFailure", Session: { Length: > 0 and <= 128 } native,
                ToolUse: { Length: > 0 and <= 128 } toolUse, Cwd: { Length: > 0 and <= 2048 } cwd,
                Tool: "Write" or "Edit" or "MultiEdit" or "Bash" })
            return Results.NoContent();

        var binding = authorization.Binding;
        var query = new WorkspaceSaveToolQuery(authorization.RuntimeSessionId, binding.AgentId, binding.Scope.OwnerId,
            native, toolUse, call.Tool, cwd, call.Tool == "Bash" ? null : call.Input?.FilePath);
        if (!query.IsValid) return Results.NoContent();
        var receipts = await queue.ReadRemoteClaudeWorkspaceSaveToolNoticesAsync(query, binding, runtime, context.RequestAborted);
        if (receipts.Count == 0) return Results.NoContent();

        var references = string.Join(", ", receipts.Select(receipt => receipt.ToString("N")));
        var reason = $"The workspace save could not be confirmed. Attempted bytes are in recovery receipts {references}. Verify the file before describing it as saved.";
        return call.Event == "PostToolUseFailure"
            ? Results.Ok(new { hookSpecificOutput = new { hookEventName = call.Event, additionalContext = reason } })
            : Results.Ok(new { decision = "block", reason });
    }

    private Authorization? Authenticate(RemoteSessionLifecycleRuntime runtime, string? token)
    {
        if (token is not { Length: > 0 and <= 4096 }) return null;
        var split = token.IndexOf('.');
        if (split <= 0) return null;
        try
        {
            var bytes = WebEncoders.Base64UrlDecode(token[..split]);
            var proof = WebEncoders.Base64UrlDecode(token[(split + 1)..]);
            if (JsonSerializer.Deserialize<Authorization>(bytes, Json) is not
                    { Binding.Scope: not null, RuntimeSessionId: { Length: > 0 and <= 128 } } result
                || runtime.WorkspaceHookControllerKey(result.Binding) is not { } controllerKey
                || !CryptographicOperations.FixedTimeEquals(proof, Sign(bytes, controllerKey)))
                return null;
            return result;
        }
        catch (Exception error) when (error is FormatException or ArgumentException or JsonException) { return null; }
    }

    private byte[] Sign(byte[] payload, byte[] controllerKey)
    {
        // The worker nonce also makes old process credentials unusable after a worker restart.
        using var signer = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _key);
        signer.AppendData(SHA256.HashData(controllerKey));
        signer.AppendData(payload);
        return signer.GetHashAndReset();
    }

    private sealed record Authorization(WorkspaceMountBinding Binding, string RuntimeSessionId);
    private sealed record HookInput(
        [property: JsonPropertyName("session_id")] string? Session,
        [property: JsonPropertyName("tool_use_id")] string? ToolUse,
        [property: JsonPropertyName("hook_event_name")] string? Event,
        [property: JsonPropertyName("tool_name")] string? Tool,
        [property: JsonPropertyName("cwd")] string? Cwd,
        [property: JsonPropertyName("tool_input")] ToolInput? Input);

    private sealed record ToolInput([property: JsonPropertyName("file_path")] string? FilePath);
}
