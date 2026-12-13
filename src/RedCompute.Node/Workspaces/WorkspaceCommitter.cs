using System.Security.Cryptography;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;

namespace RedCompute.Node.Workspaces;

internal sealed record WorkspaceCommitOutcome(int StatusCode, string? Error, uint? Revision = null)
{
    internal bool Committed => StatusCode == 200 && Revision is not null;
}

/// <summary>Persists each save before exchange and retains uncertain or conflicting bytes for resolution.</summary>
internal sealed class WorkspaceCommitter(
    WorkspaceWriteRecoveryStore recovery,
    Func<WorkspaceProjectionRequest, ReadOnlyMemory<byte>, CancellationToken, Task<WorkspaceProjectionReply>> exchange)
{
    internal void Stage(WorkspaceProjectionRequest request, ReadOnlyMemory<byte> content, bool replaceUnsent)
        => recovery.Stage(Draft(request, content), replaceUnsent);

    internal void DiscardUnsent(WorkspaceProjectionRequest request, ReadOnlyMemory<byte> content)
    {
        var draft = Draft(request, content);
        try { recovery.DiscardUnsent(draft); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static WorkspaceWriteDraft Draft(WorkspaceProjectionRequest request, ReadOnlyMemory<byte> content)
    {
        var binding = request.Binding;
        var scope = new WorkspaceRecoveryScope(binding.AgentId, request.WorkspaceId!.Value, binding.Scope.LogicalSessionId,
            binding.Scope.Generation, binding.Scope.OwnerId, binding.Scope.RuntimeId);
        return new(request.OperationId!.Value, scope, request.Path, request.BaseRevision!.Value, content.ToArray(),
            request.PageId!.Value, request.ParentId);
    }

    internal async Task<WorkspaceCommitOutcome> CommitAsync(WorkspaceProjectionRequest request,
        ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        if (!WorkspaceProjectionProtocol.IsSave(request.Operation) || !request.IsValid(request.Binding.Scope.NodeId)
            || request.Length != content.Length)
            throw new ArgumentException("The workspace save attempt is invalid.", nameof(request));

        var draft = Draft(request, content);
        var scope = draft.Scope;
        try { recovery.Stage(draft); }
        catch (InvalidOperationException) { return new(409, "workspace_operation_conflict"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(507, "workspace_recovery_unavailable");
        }

        WorkspaceProjectionReply reply;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            reply = await exchange(request, draft.Content, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or LinkChannelResetException)
        {
            return new(503, "workspace_save_unconfirmed");
        }

        if (reply.Status is { StatusCode: 200, Revision: { } revision }
            && reply.Status.WorkspaceId == scope.WorkspaceId && reply.Body.Length == 0)
        {
            // A lost local cleanup leaves an idempotent candidate. The server receipt already committed.
            var digest = Convert.ToHexString(SHA256.HashData(draft.Content));
            try { recovery.ConfirmCommitted(scope, draft.OperationId, digest); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return new(200, null, revision);
        }

        return reply.Status.StatusCode == 200
            ? new(503, "workspace_save_unconfirmed")
            : new(reply.Status.StatusCode, reply.Status.Error ?? "workspace_save_failed");
    }
}
