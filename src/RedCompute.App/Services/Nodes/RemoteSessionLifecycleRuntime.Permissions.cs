using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.NodeLink;

namespace RedCompute.App.Services.Nodes;

internal sealed record RemotePermissionDecision(string RequestId, string Decision)
{
    internal string CommandId => "permission:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RequestId)));
}

internal sealed record RemotePermissionReceipt(string RequestId, string Decision);

internal sealed partial class RemoteSessionLifecycleRuntime
{
    private IReadOnlyList<PendingSessionQuestion> ReadPendingPermissions(RemoteSessionRuntimeWorkspace workspace,
        RemoteSessionLifecycleThread thread)
    {
        const int maxSnapshotBytes = 256 * 1024;
        var current = workspace.Provider.GetSessionInfo(thread.RuntimeSessionId);
        if (!PermissionSessionMatches(current, workspace, thread))
            return [];

        var pending = new List<PendingSessionQuestion>();
        var remaining = maxSnapshotBytes;
        foreach (var permission in workspace.Provider.GetPendingQuestions(thread.RuntimeSessionId))
        {
            if (!IsLivePermission(permission))
                continue;
            var size = JsonSerializer.SerializeToUtf8Bytes(permission, Json).Length;
            if (size > remaining)
                break;
            remaining -= size;
            pending.Add(permission);
        }

        return pending;
    }

    private async Task<RemoteLifecycleReceipt> ResolvePermissionAsync(SessionRuntimeGrant grant,
        RemotePermissionDecision answer, RemoteSessionRuntimeWorkspace workspace, RemoteSessionLifecycleThread thread,
        CancellationToken ct)
    {
        if (!ControllerRemoteSessions.Identifier(answer.RequestId) || !SessionPermissionDecisions.IsKnown(answer.Decision)
            || answer.CommandId != grant.RequestId)
            return Error(422, "invalid_permission_decision");

        var provider = workspace.Provider;
        var current = provider.GetSessionInfo(thread.RuntimeSessionId);
        var pending = PermissionSessionMatches(current, workspace, thread)
            ? provider.GetPendingQuestions(thread.RuntimeSessionId)
                .FirstOrDefault(question => question.RequestId == answer.RequestId && IsLivePermission(question))
            : null;
        if (pending is not null && !pending.Permission!.Options.Contains(answer.Decision, StringComparer.Ordinal))
            return Error(422, "invalid_permission_decision");

        var reservation = await queue.ReserveRemoteLifecycleAsync(grant, ct);
        if (reservation.State == RemoteLifecycleState.Conflict)
            return Error(409, "permission_decision_conflict");
        if (reservation.Receipt is { } receipt)
            return receipt;

        RemoteLifecycleReceipt result;
        if (pending is null)
            result = Error(409, reservation.State == RemoteLifecycleState.Pending
                ? "permission_outcome_unknown" : "request_not_pending");
        else
        {
            // A new grant for the exact same command may recover a reservation while the original
            // request is still parked. Providers consume the request ID at most once.
            if (!Authorized(grant.Operation, grant))
                return Error(403, "invalid_runtime_grant");
            result = provider.SubmitQuestionAnswer(thread.RuntimeSessionId, new SessionQuestionAnswer
            {
                RequestId = answer.RequestId,
                Decision = answer.Decision,
            }) switch
            {
                QuestionAnswerResult.Allowed or QuestionAnswerResult.Denied =>
                    Reply(200, new RemotePermissionReceipt(answer.RequestId, answer.Decision)),
                QuestionAnswerResult.InvalidDecision => Error(422, "invalid_permission_decision"),
                QuestionAnswerResult.RequestNotFound or QuestionAnswerResult.SessionNotFound => Error(409, "request_not_pending"),
                _ => Error(500, "answer_failed"),
            };
        }

        await queue.CompleteRemoteLifecycleAsync(grant, result, CancellationToken.None);
        return result;
    }

    private bool IsLivePermission(PendingSessionQuestion question) =>
        question is { Kind: PendingSessionQuestion.PermissionKind, Permission: not null }
        && ControllerRemoteSessions.Identifier(question.RequestId)
        && (question.ExpiresAt is null || question.ExpiresAt > time.GetUtcNow());

    private static bool PermissionSessionMatches(UnifiedSessionInfo? current, RemoteSessionRuntimeWorkspace workspace,
        RemoteSessionLifecycleThread thread) => current is { Status: not (SessionStatus.Error or SessionStatus.Stopped) }
        && Matches(current, thread.RuntimeSessionId, workspace) && current.ProviderSessionId == thread.NativeThreadId;
}
