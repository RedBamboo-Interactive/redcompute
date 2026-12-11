using RedCompute.Core.Jobs;

namespace RedCompute.App.Data;

/// <summary>A durable delivery decision attached to an unacknowledged outbox message.</summary>
internal sealed class JobAuditHold
{
    internal const string MissingOwner = "confidential_owner_required";
    internal const string InvalidPayload = "invalid_payload";
    internal const string MissingJob = "source_job_missing";
    internal const string WaitingForProjection = "waiting_for_projection";
    internal const string Superseded = "superseded_projection";
    internal const string SupersededAfterFailure = "superseded_after_failure";

    public long OutboxId { get; set; }
    public Guid JobId { get; set; }
    public string Reason { get; set; } = "";
    public DateTimeOffset HeldAt { get; set; }
    public long? SupersededBy { get; set; }

    internal static IQueryable<JobOutboxMessage> PurgeableOutbox(RedComputeDbContext db, Guid[] jobIds)
    {
        var evidence = db.JobAuditHolds.Where(hold => hold.Reason != Superseded);
        return db.JobOutbox.Where(message => jobIds.Contains(message.JobId)
            && !evidence.Any(hold => hold.OutboxId == message.Id)
            && (message.AcknowledgedAt != null
                || db.JobAuditHolds.Any(hold => hold.OutboxId == message.Id && hold.Reason == Superseded)
                || !evidence.Any(hold => hold.JobId == message.JobId)));
    }
}
