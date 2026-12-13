using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.App.Services;

internal sealed record WorkspaceSaveNotice(Guid OperationId, Guid AgentId, Guid WorkspaceId,
    DateTimeOffset OccurredAt, string Reason, string? RelativePath = null)
{
    internal bool IsValid => OperationId != Guid.Empty && AgentId != Guid.Empty && WorkspaceId != Guid.Empty
        && Reason is "workspace_save_unconfirmed" or "workspace_save_failed" or "workspace_revision_conflict";
}

internal sealed record LocalWorkspaceWriter(int ProcessId, long CreatedUtcTicks)
{
    internal bool IsValid => ProcessId > 0 && CreatedUtcTicks is > 0 and <= 3155378975999999999L;
}

internal sealed record LocalWorkspaceSaveNotice(WorkspaceSaveNotice Outcome, LocalWorkspaceWriter Writer);

internal sealed record WorkspaceSaveTarget(string TurnId, string NativeTurnId);

internal static class WorkspaceSaveParticipation
{
    internal const string Route = "/nodes/internal/workspace-save-notice";
    private const string ActorId = "workspace-filesystem";
    private const string TurnContext = "workspace-save-turn";

    internal static WorkspaceSaveTarget? TargetOf(SessionInputQueueItem item)
    {
        var provenance = item.Provenance;
        if (provenance.Assurance != JobProvenanceAssurance.Verified || provenance.Actor.Id != ActorId
            || provenance.Origin.Service != "redleaf" || provenance.Origin.Entrypoint.Route != Route)
            return null;
        var target = provenance.Context.FirstOrDefault(entry => entry.Kind == TurnContext);
        return target?.Id is { Length: > 0 } turn && target.EntityId is { Length: > 0 } native ? new(turn, native) : null;
    }

    internal static SessionInputQueueSubmission Submission(WorkspaceSaveNotice notice, UnifiedSessionInfo session,
        WorkspaceSaveTarget target)
    {
        var uid = "workspace-save-" + notice.OperationId.ToString("N");
        var text = $"Workspace save could not be confirmed. The attempted bytes were kept in recovery receipt {notice.OperationId:N}. Verify the file before describing it as saved.";
        var provenance = new JobProvenance(JobProvenance.CurrentSchemaVersion,
            new("redleaf", new("system", ActorId, null, "Agent workspace"), new("internal", Route)),
            new("service", "Agent workspace", Id: ActorId), new("user", session.UserId),
            [new(TurnContext, target.TurnId, target.NativeTurnId)], new(), JobProvenanceAssurance.Verified, notice.OccurredAt)
        { Cause = JobCauses.App };
        return new(session.Id, session.UserId!, [new("text", text)], text, null, provenance,
            SessionInputDeliveryPolicy.SteerCurrent, uid, [], uid);
    }

    /// <summary>Find exactly one active Agent session that owns this process identity in its containment tree.</summary>
    internal static UnifiedSessionInfo? FindLocalWriter(WorkspaceSaveNotice notice, LocalWorkspaceWriter writer,
        IEnumerable<UnifiedSessionInfo> candidates, Func<int, IContainedTree?> findTree)
    {
        if (!notice.IsValid || !writer.IsValid) return null;

        UnifiedSessionInfo? target = null;
        foreach (var candidate in candidates)
        {
            if (candidate.Status != SessionStatus.Active || candidate.WorkspaceWriterRootPid is not { } rootPid
                || !Guid.TryParse(candidate.OwnerAgentId, out var ownerAgent) || ownerAgent != notice.AgentId
                || string.IsNullOrWhiteSpace(candidate.UserId) || candidate.StartedAt > notice.OccurredAt
                || !OwnsWriter(findTree(rootPid), writer))
                continue;
            if (target is not null)
                return null;
            target = candidate;
        }
        return target;
    }

    internal static bool OwnsWriter(IContainedTree? tree, LocalWorkspaceWriter writer)
    {
        if (tree is null || tree.IsKept || tree.IsReaped)
            return false;
        if (tree.Tracks(writer.ProcessId, writer.CreatedUtcTicks))
            return true;
        return tree.Refresh().Any(child => child.Pid == writer.ProcessId && child.CreatedUtcTicks == writer.CreatedUtcTicks);
    }
}
