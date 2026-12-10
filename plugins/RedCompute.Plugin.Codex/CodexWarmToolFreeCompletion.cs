using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Plugin.Codex;

/// <summary>One ephemeral Codex conversation for an admitted call. The relay verifies each turn independently.</summary>
internal sealed class CodexWarmToolFreeCompletion(
    CodexAppServerConnection connection,
    IsolatedWorkingDirectory workspace,
    CodexToolFreeRelay.Lease lease,
    IHostPortForward forward,
    string threadId,
    string model) : IReusableToolFreeCompletion
{
    private int _busy;
    private int _disposed;

    public async Task<SessionGenerateResult> GenerateAsync(SessionGenerateRequest request, CancellationToken ct)
    {
        if (!request.RequireToolFree || request.Model != model || request.Images is { Count: > 0 }
            || Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _busy, 1) != 0)
            return Failure("Reusable completion unavailable");

        try
        {
            var done = new TaskCompletionSource<(string? Status, string? Id)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var replies = new List<string>();
            var sawUnexpectedItem = false;
            var beforeRequests = lease.Evidence.Requests;
            var beforeResponses = lease.Evidence.Responses;
            void Observe(string method, JsonElement value)
            {
                if (value.ValueKind != JsonValueKind.Object
                    || !value.TryGetProperty("threadId", out var id) || !id.ValueEquals(threadId))
                    return;

                if (method == "item/completed" && value.TryGetProperty("item", out var item))
                {
                    var type = item.GetProperty("type").GetString();
                    if (type == "agentMessage" && item.GetProperty("text").GetString() is { } text)
                        replies.Add(text);
                    else if (type is not ("userMessage" or "reasoning"))
                        sawUnexpectedItem = true;
                }
                else if (method == "turn/completed" && value.TryGetProperty("turn", out var turn))
                    done.TrySetResult((turn.GetProperty("status").GetString(), turn.GetProperty("id").GetString()));
            }

            connection.Notification += Observe;
            try
            {
                var started = await connection.SendRequestAsync("turn/start", new
                {
                    threadId,
                    model,
                    effort = request.Effort ?? "none",
                    input = new[] { new { type = "text", text = CodexProvider.BuildGeneratePrompt(
                        request.System, request.MessagesJson, request.MaxTokens) } },
                    approvalPolicy = "never",
                    sandboxPolicy = new { type = "readOnly", networkAccess = false },
                }, timeoutSeconds: 5, ct).ConfigureAwait(false);
                var turnId = started.GetProperty("turn").GetProperty("id").GetString();
                var (status, completedId) = await done.Task.WaitAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (status == "completed" && !string.IsNullOrEmpty(turnId) && completedId == turnId
                    && !sawUnexpectedItem && replies is [var reply]
                    && lease.Evidence.Requests == beforeRequests + 1 && lease.Evidence.Responses == beforeResponses + 1
                    && lease.Evidence.VerificationError is null)
                    return new SessionGenerateResult(true, reply, null, model, 0, 0, null, null,
                        SessionIsolation.VerifiedToolFree, "codex-model-boundary-relay");

                await DisposeAsync().ConfigureAwait(false);
                return Failure("Reusable completion could not be verified");
            }
            finally
            {
                connection.Notification -= Observe;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            return Failure("Reusable completion failed");
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private SessionGenerateResult Failure(string message) =>
        new(false, null, null, model, 0, 0, null, message);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lease.Dispose();
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try { await forward.DisposeAsync().ConfigureAwait(false); }
            finally { workspace.Dispose(); }
        }
    }
}

