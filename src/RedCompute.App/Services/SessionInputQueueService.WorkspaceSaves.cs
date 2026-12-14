using RedCompute.App.Services.Nodes;
using RedCompute.Core.Sessions;
using RedCompute.NodeLink.Workspaces;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.App.Services;

public sealed partial class SessionInputQueueService
{
    private readonly WorkspaceSaveToolNotices _workspaceSaveToolNotices = new();

    internal bool RetainWorkspaceSaveToolNotice(LocalWorkspaceSaveNotice notice,
        IEnumerable<UnifiedSessionInfo> liveSessions, IHostContainment containment)
    {
        if (FindWorkspaceSaveWriter(notice, liveSessions, containment) is not { } target
            || target.Session.Provider != "claude-code" || target.Session.ProviderSessionId is not { Length: > 0 } native)
            return false;
        return _workspaceSaveToolNotices.Retain(notice.Outcome, target.Session.Id, target.Turn.TurnId, native, DateTimeOffset.UtcNow);
    }

    internal IReadOnlyList<Guid> ReadWorkspaceSaveToolNotices(WorkspaceSaveToolQuery query)
    {
        if (!query.IsValid || !_workspaceSaveToolNotices.HasPending(query.SessionId, DateTimeOffset.UtcNow))
            return [];
        var (_, session) = FindSession(query.SessionId);
        if (session?.Status != SessionStatus.Active || session.Provider != "claude-code"
            || session.ProviderSessionId != query.NativeSessionId || session.UserId != query.UserId
            || !Guid.TryParse(session.OwnerAgentId, out var agentId) || agentId != query.AgentId
            || session.ProjectPath is not { Length: > 0 } root || HasStopIntent(query.SessionId)
            || _store.GetOpenWorkspaceWriterTurn(query.SessionId) is not { ActiveSeen: true } turn)
            return [];
        return _workspaceSaveToolNotices.Claim(query, root, turn.TurnId, DateTimeOffset.UtcNow);
    }

    internal async Task<IReadOnlyList<Guid>> ReadRemoteClaudeWorkspaceSaveToolNoticesAsync(
        WorkspaceSaveToolQuery query, WorkspaceMountBinding binding, RemoteSessionLifecycleRuntime runtime, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!query.IsValid || query.AgentId != binding.AgentId || query.UserId != binding.Scope.OwnerId
            || !_workspaceSaveToolNotices.HasPending(query.SessionId, now))
            return [];

        var (_, session) = await runtime.FindWorkspaceSaveSessionAsync(binding, ct);
        if (session?.Id != query.SessionId || session.Status != SessionStatus.Active || session.Provider != "claude-code"
            || session.ProviderSessionId != query.NativeSessionId || session.UserId != query.UserId
            || session.ProjectPath is not { Length: > 0 } root || HasStopIntent(query.SessionId)
            || _store.GetOpenWorkspaceWriterTurn(query.SessionId) is not { ActiveSeen: true } turn)
            return [];

        var receipts = _workspaceSaveToolNotices.Claim(query, root, turn.TurnId, now);
        return _store.GetOpenWorkspaceWriterTurn(query.SessionId)?.TurnId == turn.TurnId ? receipts : [];
    }

    internal async Task<SessionInputQueueItem?> AdmitWorkspaceSaveNoticeAsync(LocalWorkspaceSaveNotice notice,
        IEnumerable<UnifiedSessionInfo> liveSessions, IHostContainment containment, CancellationToken ct)
    {
        if (FindWorkspaceSaveWriter(notice, liveSessions, containment) is not { } target) return null;
        return await AdmitFencedWorkspaceSaveAsync(notice.Outcome, target.Provider, target.Session, target.Turn, ct);
    }

    internal async Task<bool> AdmitRemoteWorkspaceSaveAsync(WorkspaceSaveFailure failure, RemoteSessionLifecycleRuntime runtime,
        IHostContainment containment, CancellationToken ct)
    {
        if (!failure.IsValid || _deliveryPaused() || failure.OccurredAt > DateTimeOffset.UtcNow.AddSeconds(1))
            return false;
        var (provider, session) = await runtime.FindWorkspaceSaveSessionAsync(failure.Binding, ct);
        var writer = new LocalWorkspaceWriter(failure.WriterPid, failure.WriterCreatedUtcTicks);
        if (provider is null || session?.Status != SessionStatus.Active || session.StartedAt > failure.OccurredAt
            || session.UserId != failure.Binding.Scope.OwnerId || HasStopIntent(session.Id)
            || session.WorkspaceWriterRootPid is not { } rootPid
            || !WorkspaceSaveParticipation.OwnsWriter(containment.FindByRoot(rootPid), writer)
            || _store.GetOpenWorkspaceWriterTurn(session.Id) is not { ActiveSeen: true } turn
            || turn.OpenedAt > failure.OccurredAt)
            return false;

        var notice = new WorkspaceSaveNotice(failure.OperationId, failure.Binding.AgentId, failure.WorkspaceId,
            failure.OccurredAt, failure.Reason, failure.RelativePath);
        if (session.Provider == "claude-code" && session.ProviderSessionId is { Length: > 0 } native)
            return _store.GetOpenWorkspaceWriterTurn(session.Id)?.TurnId == turn.TurnId
                && _workspaceSaveToolNotices.Retain(notice, session.Id, turn.TurnId, native, DateTimeOffset.UtcNow);
        return await AdmitFencedWorkspaceSaveAsync(notice, provider, session, turn, ct) is not null;
    }

    private async Task<SessionInputQueueItem?> AdmitFencedWorkspaceSaveAsync(WorkspaceSaveNotice notice,
        ISessionProvider provider, UnifiedSessionInfo session, SessionTurnRecord turn, CancellationToken ct)
    {
        if (provider.GetExactSteeringTurn(session.Id) is not { Length: > 0 } nativeTurn
            || _store.GetOpenWorkspaceWriterTurn(session.Id)?.TurnId != turn.TurnId
            || provider.GetExactSteeringTurn(session.Id) != nativeTurn)
            return null;

        var submission = WorkspaceSaveParticipation.Submission(notice, session, new(turn.TurnId, nativeTurn));
        var admitted = await AdmitAsync(submission, ct, waitForDelivery: false);
        return admitted.Item;
    }

    private (ISessionProvider Provider, UnifiedSessionInfo Session, SessionTurnRecord Turn)? FindWorkspaceSaveWriter(
        LocalWorkspaceSaveNotice notice, IEnumerable<UnifiedSessionInfo> liveSessions, IHostContainment containment)
    {
        if (!notice.Outcome.IsValid || !notice.Writer.IsValid || _deliveryPaused()) return null;
        var now = DateTimeOffset.UtcNow;
        if (notice.Outcome.OccurredAt > now.AddSeconds(1) || notice.Outcome.OccurredAt < now.AddSeconds(-30))
            return null;

        var selected = WorkspaceSaveParticipation.FindLocalWriter(notice.Outcome, notice.Writer,
            liveSessions, containment.FindByRoot);
        if (selected is null || HasStopIntent(selected.Id)) return null;
        var (provider, current) = FindSession(selected.Id);
        if (provider is null || current?.Status != SessionStatus.Active
            || current.WorkspaceWriterRootPid != selected.WorkspaceWriterRootPid || current.OwnerAgentId != selected.OwnerAgentId
            || current.UserId != selected.UserId)
            return null;
        var turn = _store.GetOpenWorkspaceWriterTurn(current.Id);
        return turn is { ActiveSeen: true } && turn.OpenedAt <= notice.Outcome.OccurredAt
            ? (provider, current, turn) : null;
    }
}
