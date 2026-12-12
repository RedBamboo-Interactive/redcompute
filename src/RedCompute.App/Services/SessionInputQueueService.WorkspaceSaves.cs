using RedCompute.Core.Sessions;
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

    internal async Task<SessionInputQueueItem?> AdmitWorkspaceSaveNoticeAsync(LocalWorkspaceSaveNotice notice,
        IEnumerable<UnifiedSessionInfo> liveSessions, IHostContainment containment, CancellationToken ct)
    {
        if (FindWorkspaceSaveWriter(notice, liveSessions, containment) is not { } target
            || target.Provider.GetExactSteeringTurn(target.Session.Id) is not { Length: > 0 } nativeTurn
            || _store.GetOpenWorkspaceWriterTurn(target.Session.Id)?.TurnId != target.Turn.TurnId
            || target.Provider.GetExactSteeringTurn(target.Session.Id) != nativeTurn)
            return null;

        var submission = WorkspaceSaveParticipation.Submission(notice.Outcome, target.Session, new(target.Turn.TurnId, nativeTurn));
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
