using RedCompute.Core.Sessions;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.App.Services;

public sealed partial class SessionInputQueueService
{
    internal async Task<SessionInputQueueItem?> AdmitWorkspaceSaveNoticeAsync(LocalWorkspaceSaveNotice notice,
        IEnumerable<UnifiedSessionInfo> liveSessions, IHostContainment containment, CancellationToken ct)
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
            || current.UserId != selected.UserId || provider.GetExactSteeringTurn(selected.Id) is not { Length: > 0 } nativeTurn)
            return null;
        var turn = _store.GetOpenWorkspaceWriterTurn(current.Id);
        if (turn is not { ActiveSeen: true } || turn.OpenedAt > notice.Outcome.OccurredAt
            || provider.GetExactSteeringTurn(selected.Id) != nativeTurn)
            return null;

        var submission = WorkspaceSaveParticipation.Submission(notice.Outcome, current, new(turn.TurnId, nativeTurn));
        var admitted = await AdmitAsync(submission, ct, waitForDelivery: false);
        return admitted.Item;
    }
}
