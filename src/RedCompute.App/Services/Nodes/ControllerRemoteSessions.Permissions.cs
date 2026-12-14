using System.Globalization;
using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.Caching.Memory;
using RedCompute.Core.Sessions;
using RedCompute.NodeLink;

namespace RedCompute.App.Services.Nodes;

internal sealed partial class ControllerRemoteSessions
{
    private readonly MemoryCache _pendingPermissions = new(new MemoryCacheOptions { SizeLimit = 256 });
    private static readonly TimeSpan PermissionSnapshotLifetime = TimeSpan.FromSeconds(30);

    internal IReadOnlyList<PendingSessionQuestion> PendingPermissions(SessionRuntimeScope scope)
    {
        if (!_pendingPermissions.TryGetValue<PendingSessionQuestion[]>(scope, out var pending))
            return [];
        var now = (time ?? TimeProvider.System).GetUtcNow();
        return pending!.Where(question => question.ExpiresAt is null || question.ExpiresAt > now).ToArray();
    }

    internal bool ClearPendingPermissions(SessionRuntimeScope scope)
    {
        if (!_pendingPermissions.TryGetValue(scope, out _))
            return false;
        _pendingPermissions.Remove(scope);
        return true;
    }

    private bool ObservePendingPermissions(SessionRuntimeScope scope, IReadOnlyList<PendingSessionQuestion>? snapshot)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var prefix = PermissionRequestPrefix(scope);
        var pending = snapshot?.Where(question => question is { Kind: PendingSessionQuestion.PermissionKind, Permission: not null }
                && Identifier(question.RequestId) && (question.ExpiresAt is null || question.ExpiresAt > now))
            .Select(question => question with { RequestId = prefix + question.RequestId }).ToArray() ?? [];
        if (pending.Length == 0)
            return ClearPendingPermissions(scope);

        var changed = !PendingPermissions(scope).Select(question => question.RequestId)
            .SequenceEqual(pending.Select(question => question.RequestId), StringComparer.Ordinal);
        _pendingPermissions.Set(scope, pending, new MemoryCacheEntryOptions()
            .SetSize(1).SetAbsoluteExpiration(PermissionSnapshotLifetime));
        return changed;
    }

    internal async Task ResolvePermissionAsync(ClaimsPrincipal caller, string logicalId, string requestId,
        string decision, CancellationToken ct)
    {
        var (_, session) = await ReadOwnedAsync(caller, logicalId, ct);
        var scope = session.Scope;
        var prefix = PermissionRequestPrefix(scope);
        if (session.ActivationPending || !requestId.StartsWith(prefix, StringComparison.Ordinal)
            || !Identifier(requestId[prefix.Length..]))
            throw new ControllerRemoteSessionException(409, "request_not_pending");
        if (!SessionPermissionDecisions.IsKnown(decision))
            throw new ControllerRemoteSessionException(422, "invalid_permission_decision");

        var answer = new RemotePermissionDecision(requestId[prefix.Length..], decision);
        var receipt = await ApplyAsync<RemotePermissionReceipt>(caller, scope, SessionRuntimeOperation.ResolvePermission,
            answer.CommandId, ThreadRequest(session.Thread) with { PermissionDecision = answer }, HttpStatusCode.OK, ct);
        if (receipt.RequestId != answer.RequestId || receipt.Decision != decision)
            throw new ControllerRemoteSessionException(502, "permission_receipt_mismatch");

        var remaining = PendingPermissions(scope).Where(question => question.RequestId != requestId)
            .Select(question => question with { RequestId = question.RequestId[prefix.Length..] }).ToArray();
        ObservePendingPermissions(scope, remaining);
    }

    private static string PermissionRequestPrefix(SessionRuntimeScope scope) =>
        $"remote-permission:{scope.LogicalSessionId}:{scope.Generation.ToString(CultureInfo.InvariantCulture)}:";
}
