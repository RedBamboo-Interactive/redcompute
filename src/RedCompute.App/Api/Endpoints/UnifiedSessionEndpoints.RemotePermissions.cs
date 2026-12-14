using System.Text.Json;
using Microsoft.AspNetCore.Http;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Sessions;
using RedCompute.NodeLink;

namespace RedCompute.App.Api.Endpoints;

public static partial class UnifiedSessionEndpoints
{
    private static IResult ApprovalRequiresPerson() => Error(403, "approval_requires_person",
        "Approving a tool call needs you, signed in. Agents can't approve it, and neither can automatic local access, because any program on this computer can use that.");

    internal sealed partial class RemoteSessions
    {
        internal IReadOnlyList<PendingSessionQuestion> PendingPermissions(SessionRuntimeScope scope) =>
            controller.PendingPermissions(scope);

        internal async Task<IResult> ResolvePermissionAsync(HttpContext ctx, string id, Func<UnifiedSessionInfo, bool> canRead)
        {
            var ct = ctx.RequestAborted;
            try
            {
                var info = await ReadOwnedAsync(ctx, id);
                if (info is null)
                    return Error(404, "session_not_found", "Session not found.");
                if (!canRead(info))
                    return ComputeResourceAccess.SessionDenied(info);
                if (!ComputeResourceAccess.IsPersonPresent(ctx))
                    return ApprovalRequiresPerson();

                var answer = await ctx.Request.ReadFromJsonAsync<RemotePermissionDecision>(ct);
                if (answer?.RequestId is not { Length: > 0 and <= 320 }
                    || !SessionPermissionDecisions.IsKnown(answer.Decision))
                    return Error(422, "invalid_permission_decision", "Supply a pending requestId and a decision offered by the tool.");
                await queue.WithSessionLockAsync(id, () => controller.ResolvePermissionAsync(ctx.User, id,
                    answer.RequestId, answer.Decision, ct), ct);
                queue.BroadcastRemoteSessionChanged(id, info.Provider);
                queue.Signal(id);
                return Results.Json(new
                {
                    answered = true,
                    outcome = SessionPermissionDecisions.Outcome(answer.Decision),
                    decision = answer.Decision,
                    kind = PendingSessionQuestion.PermissionKind,
                });
            }
            catch (JsonException)
            {
                return Error(400, "invalid_body", "Request body must be valid JSON.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsExpected(ex)) { return Failure(ex); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return Error(503, "remote_session_unavailable", "Retry the exact permission decision.");
            }
        }
    }
}
