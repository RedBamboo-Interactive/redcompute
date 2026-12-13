using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.NodeLink;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services.Nodes;

internal sealed record RemoteScratchRetirementRequest(string RuntimeSessionId, string NativeThreadId, int RetentionHours,
    bool FinalizeIdle = false);

internal sealed partial class RemoteSessionLifecycleRuntime
{
    private bool ScratchRetired(SessionRuntimeScope scope)
    {
        try { return scratch?.IsRetired(scope.NodeId, scope.RuntimeId, scope.LogicalSessionId, scope.Generation) == true; }
        catch (Exception error) when (ScratchUnavailable(error)) { return true; }
    }

    private async Task<RemoteLifecycleReceipt> ApplyScratchRetirementAsync(SessionRuntimeGrant grant, CancellationToken ct)
    {
        if (scratch is null) return Error(422, "node_scratch_unavailable");
        RemoteScratchRetirementRequest? request;
        try { request = JsonSerializer.Deserialize<RemoteScratchRetirementRequest>(grant.Payload, Json); }
        catch (JsonException) { return Error(400, "invalid_scratch_retirement"); }
        if (request is null || request.RetentionHours is < 1 or > 2160
            || string.IsNullOrWhiteSpace(request.RuntimeSessionId) || string.IsNullOrWhiteSpace(request.NativeThreadId))
            return Error(400, "invalid_scratch_retirement");

        await _lifecycle.WaitAsync(ct);
        try
        {
            if (!Authorized(grant.Operation, grant)) return Error(403, "invalid_runtime_grant");
            var scope = grant.Scope;
            if (await queue.ReadRemoteLifecycleStartAsync(scope, ct) is not { } start
                || JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(start.Body, Json) is not { } thread
                || request.RuntimeSessionId != thread.RuntimeSessionId || request.NativeThreadId != thread.NativeThreadId)
                return Error(409, "runtime_identity_mismatch");

            var now = time.GetUtcNow();
            if (!scratch.IsRetired(scope.NodeId, scope.RuntimeId, scope.LogicalSessionId, scope.Generation))
            {
                // A signed request is an explicit finalization decision. A parked session and
                // an ambiguous provider state remain resumable and cannot furnish a terminal receipt.
                if (queue.FindRemoteRuntimeBinding(thread.RuntimeSessionId)?.Scope != scope)
                    return Error(409, "runtime_identity_mismatch");
                if (await IsSealedAsync(scope, ct) || await queue.GetHeadAsync(thread.RuntimeSessionId, ct) is not null)
                    return Error(409, "scratch_binding_not_terminal");
                var (provider, info) = FindLocalSession(thread.RuntimeSessionId);
                if (info is null || info.ProviderSessionId != thread.NativeThreadId)
                    return Error(409, "runtime_identity_mismatch");

                if (request.FinalizeIdle && info.Status == SessionStatus.Idle
                    && provider is IIdleSessionParkingProvider parking
                    && !info.BackgroundTasks.Any(task => !BackgroundTaskStatuses.IsTerminal(task.Status)))
                {
                    if (!scratch.CanRecordRetirement(scope.NodeId, scope.RuntimeId, scope.LogicalSessionId, scope.Generation))
                        return Error(409, "scratch_allocation_unproven");
                    if (!Authorized(grant.Operation, grant)) return Error(403, "invalid_runtime_grant");
                    if (!await parking.TryParkIdleSessionAsync(thread.RuntimeSessionId, SessionStopReasons.UserStopped, CancellationToken.None))
                        return Error(409, "scratch_binding_not_terminal");
                    info = provider.GetSessionInfo(thread.RuntimeSessionId);
                }
                if (info is not { Status: SessionStatus.Stopped, StopReason: SessionStopReasons.UserStopped }
                    || info.ProviderSessionId != thread.NativeThreadId)
                    return Error(409, "scratch_binding_not_terminal");
                if (!Authorized(grant.Operation, grant)) return Error(403, "invalid_runtime_grant");
                if (!scratch.RecordRetirement(scope.NodeId, scope.RuntimeId, scope.LogicalSessionId, scope.Generation,
                        time.GetUtcNow().AddHours(request.RetentionHours)))
                    return Error(409, "scratch_allocation_unproven");
            }

            if (!Authorized(grant.Operation, grant)) return Error(403, "invalid_runtime_grant");
            var expired = scratch.TryExpire(scope.NodeId, scope.RuntimeId, scope.LogicalSessionId, scope.Generation, now);
            return Reply(expired ? 200 : 202, new { expired });
        }
        catch (Exception error) when (ScratchUnavailable(error))
        {
            return Error(503, "node_scratch_unavailable");
        }
        finally
        {
            _lifecycle.Release();
        }
    }
}
