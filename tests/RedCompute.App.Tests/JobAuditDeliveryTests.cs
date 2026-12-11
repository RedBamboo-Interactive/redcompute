using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Streams;
using RedCompute.App.Data;
using RedCompute.App.Services.Jobs;
using RedCompute.Core.Jobs;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class JobAuditDeliveryTests
{

    [Fact]
    public async Task Ownerless_projection_and_dependent_event_stay_held_until_exact_provenance_repair()
    {
        await using var rig = await Rig.StartAsync();
        var broken = rig.AddJob(confidential: true);
        var healthy = rig.AddJob(confidential: false);
        Assert.Equal(4, await rig.Worker.ProcessBatchAsync(default));
        long projectionId;
        long eventOutboxId;
        Guid? eventId;
        string original;
        using (var db = rig.Db())
        {
            var projection = db.JobOutbox.Single(row => row.JobId == broken && row.Kind == JobOutboxKind.JobProjection);
            var evt = db.JobOutbox.Single(row => row.JobId == broken && row.Kind == JobOutboxKind.JobEvent);
            projectionId = projection.Id;
            eventOutboxId = evt.Id;
            eventId = evt.JobEventId;
            original = projection.PayloadJson;
            Assert.Null(projection.AcknowledgedAt);
            Assert.Null(evt.AcknowledgedAt);
            Assert.Equal(JobAuditHold.MissingOwner, db.JobAuditHolds.Find(projectionId)!.Reason);
            Assert.Equal(JobAuditHold.WaitingForProjection, db.JobAuditHolds.Find(eventOutboxId)!.Reason);
            Assert.All(db.JobOutbox.Where(row => row.JobId == healthy), row => Assert.NotNull(row.AcknowledgedAt));
        }

        await rig.Worker.ReconcileBatchAsync(default);
        rig.Clock += TimeSpan.FromHours(24);
        await rig.RestartAsync();
        Assert.Equal(0, await rig.Worker.ProcessBatchAsync(default));
        rig.Clock += JobAuditOutboxService.FullPassInterval;
        await rig.Worker.ReconcileBatchAsync(default);
        await rig.Worker.ReconcileBatchAsync(default);
        Assert.Equal(0, await rig.Worker.ProcessBatchAsync(default));
        Assert.Equal(0, rig.RejectedProjections);
        Assert.Equal(0, rig.MissingParentReads);
        Assert.Equal(1, rig.HealthyProjections);
        Assert.Single(rig.StoredEvents);

        var tracker = new JobTrackingService(rig.Db, () => rig.Clock);
        Assert.Equal(2, (await tracker.GetAuditHoldCountsAsync(default)).Sum(count => count.Count));
        var evidence = JobProvenance.DirectRedCompute("POST", "/synthetic-repair",
            new JobBeneficiary("user", "synthetic-owner"), null, null) with
        {
            Origin = new JobOrigin("redleaf", new JobAppReference("plugin", "code", null, "Code"),
                new JobEntrypoint("legacy", "synthetic-repair")),
            Assurance = JobProvenanceAssurance.BackfilledInferred,
        };
        Assert.False(tracker.ApplyBackfillEvidence(broken, evidence, new Dictionary<string, string> { ["beneficiary"] = "inferred" }));
        Assert.True(tracker.ApplyBackfillEvidence(broken, evidence, new Dictionary<string, string> { ["beneficiary"] = "exact" }));
        Assert.False(tracker.ApplyBackfillEvidence(broken, evidence, new Dictionary<string, string> { ["beneficiary"] = "exact" }));

        await rig.Worker.ProcessBatchAsync(default);
        await rig.Worker.ProcessBatchAsync(default);
        Assert.Equal(2, rig.HealthyProjections);
        Assert.Equal(3, rig.StoredEvents.Count);
        Assert.True(rig.StoredEvents.ContainsKey(JobAuditOutboxService.EventExternalId(eventId!.Value)));
        Assert.Empty(await tracker.GetAuditHoldCountsAsync(default));
        using (var db = rig.Db())
        {
            Assert.Null(db.JobOutbox.Find(projectionId)!.AcknowledgedAt);
            Assert.Equal(original, db.JobOutbox.Find(projectionId)!.PayloadJson);
            Assert.NotNull(db.JobAuditHolds.Find(projectionId)!.SupersededBy);
            Assert.NotNull(db.JobOutbox.Find(eventOutboxId)!.AcknowledgedAt);
            Assert.Null(db.JobAuditHolds.Find(eventOutboxId));
            // A normal retention pass may prune the replacement's acknowledged outbox row.
            db.JobOutbox.Where(row => row.JobId == broken && row.Kind == JobOutboxKind.JobProjection
                && row.AcknowledgedAt != null).ExecuteDelete();
        }
        rig.RemoveProjection(broken);
        await rig.Worker.ReconcileBatchAsync(default);
        Assert.Equal(1, await rig.Worker.ProcessBatchAsync(default));
        Assert.Equal(3, rig.HealthyProjections);
        Assert.Equal(3, rig.StoredEvents.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "remote_refusal")]
    [InlineData(HttpStatusCode.Unauthorized, "authentication_or_access")]
    [InlineData(HttpStatusCode.Forbidden, "authentication_or_access")]
    [InlineData(HttpStatusCode.NotFound, "remote_refusal")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "remote_unavailable")]
    public async Task Ambiguous_HTTP_failures_retry_under_the_existing_service_identity(HttpStatusCode status, string reason)
    {
        await using var rig = await Rig.StartAsync();
        rig.FirstProjectionError = status;
        var job = rig.AddJob(confidential: false);
        await rig.Worker.ProcessBatchAsync(default);
        using (var db = rig.Db())
        {
            var row = db.JobOutbox.Single(item => item.JobId == job && item.Kind == JobOutboxKind.JobProjection);
            Assert.Equal(1, row.Attempts);
            Assert.Contains(reason, row.LastError);
            Assert.Null(row.AcknowledgedAt);
            Assert.Empty(db.JobAuditHolds);
        }
        rig.Clock += TimeSpan.FromMinutes(5);
        await rig.RestartAsync();
        await rig.Worker.ProcessBatchAsync(default);
        using (var db = rig.Db())
            Assert.All(db.JobOutbox, row => Assert.NotNull(row.AcknowledgedAt));
        Assert.Equal(2, rig.HealthyProjections);
        Assert.Single(rig.StoredEvents);
    }

    [Fact]
    public async Task Older_snapshot_cannot_regress_the_mirror_and_lost_ack_reuses_event_identity()
    {
        await using var rig = await Rig.StartAsync();
        rig.FirstProjectionError = HttpStatusCode.ServiceUnavailable;
        rig.LoseFirstEventResponse = true;
        var job = rig.AddJob(confidential: false);
        await rig.Worker.ProcessBatchAsync(default);
        using (var db = rig.Db())
        {
            db.JobOutbox.Add(new JobOutboxMessage
            {
                JobId = job, Kind = JobOutboxKind.JobProjection,
                PayloadJson = """{"name":"synthetic-newer","status":"Completed"}""",
            });
            db.SaveChanges();
        }
        Assert.Equal(1, await rig.Worker.ProcessBatchAsync(default));
        Assert.Equal("Completed", rig.RemoteStatus);

        rig.Clock += TimeSpan.FromMinutes(5);
        Assert.Equal(1, await rig.Worker.ProcessBatchAsync(default));
        Assert.Single(rig.StoredEvents);
        using (var db = rig.Db())
        {
            Assert.Null(db.JobOutbox.Single(row => row.Kind == JobOutboxKind.JobEvent).AcknowledgedAt);
            var old = db.JobOutbox.Where(row => row.Kind == JobOutboxKind.JobProjection).OrderBy(row => row.Id).First();
            Assert.Null(old.AcknowledgedAt);
            Assert.Equal(JobAuditHold.SupersededAfterFailure, db.JobAuditHolds.Find(old.Id)!.Reason);
        }
        rig.Clock += TimeSpan.FromMinutes(5);
        await rig.RestartAsync();
        Assert.Equal(1, await rig.Worker.ProcessBatchAsync(default));
        Assert.Equal(2, rig.EventPostAttempts);
        Assert.Single(rig.StoredEvents);
        Assert.Equal("Completed", rig.RemoteStatus);
    }

    [Fact]
    public async Task Orphaned_snapshot_is_held_even_with_no_retention_configured()
    {
        await using var rig = await Rig.StartAsync();
        using (var db = rig.Db())
        {
            db.JobOutbox.Add(new JobOutboxMessage
            {
                JobId = Guid.NewGuid(), Kind = JobOutboxKind.JobProjection,
                PayloadJson = """{"name":"synthetic-orphan","status":"Completed"}""",
            });
            db.SaveChanges();
        }
        Assert.Equal(1, await rig.Worker.ProcessBatchAsync(default));
        rig.Clock += TimeSpan.FromDays(14);
        await rig.Worker.ReconcileBatchAsync(default);
        await rig.RestartAsync();
        Assert.Equal(0, await rig.Worker.ProcessBatchAsync(default));
        using var read = rig.Db();
        Assert.Null(Assert.Single(read.JobOutbox).AcknowledgedAt);
        Assert.Equal(JobAuditHold.MissingJob, Assert.Single(read.JobAuditHolds).Reason);
        Assert.Equal(0, rig.HealthyProjections);
    }

    [Fact]
    public async Task Purge_leaves_invalid_payload_and_dependent_event_as_evidence()
    {
        await using var rig = await Rig.StartAsync();
        rig.RetentionDays = 90;
        var job = rig.AddJob(confidential: true, status: JobStatus.Completed);
        using (var db = rig.Db())
        {
            var projection = db.JobOutbox.Single(row => row.JobId == job && row.Kind == JobOutboxKind.JobProjection);
            projection.PayloadJson = "{\"malformed\":";
            db.SaveChanges();
        }
        await rig.Worker.ProcessBatchAsync(default);
        rig.Clock += TimeSpan.FromDays(91);
        Assert.Equal(1, (await rig.Worker.PurgeExpiredAsync(default)).Jobs);
        using var read = rig.Db();
        Assert.Null(read.Jobs.Find(job));
        Assert.Equal(2, read.JobOutbox.Count());
        Assert.Equal(JobAuditHold.InvalidPayload, read.JobAuditHolds.Single(hold => hold.Reason != JobAuditHold.WaitingForProjection).Reason);
        Assert.Equal(0, await rig.Worker.ProcessBatchAsync(default));
    }

    private sealed class Rig(WebApplication server, string database) : IAsyncDisposable
    {
        private RedLeafStreamClient? _client;
        private readonly ConcurrentDictionary<string, Guid> _entities = new();
        public readonly ConcurrentDictionary<string, byte> StoredEvents = new();
        public readonly ConcurrentQueue<string> RetryLogs = new();
        public DateTimeOffset Clock = DateTimeOffset.UtcNow.AddMinutes(1);
        public int? RetentionDays;
        public HttpStatusCode? FirstProjectionError;
        public int RejectedProjections, HealthyProjections, MissingParentReads, EventPostAttempts;
        public bool LoseFirstEventResponse;
        public string? RemoteStatus;
        public JobAuditOutboxService Worker { get; private set; } = null!;
        public RedComputeDbContext Db() => new(database);
        public void RemoveProjection(Guid jobId) => _entities.TryRemove(JobAuditOutboxService.JobSlug(jobId), out _);

        public static async Task<Rig> StartAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "job-audit-delivery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var rig = new Rig(app, Path.Combine(root, "audit.sqlite"));
            using (var db = rig.Db())
            {
                db.Database.EnsureCreated();
                db.MigrateSchema();
            }

            app.MapGet("/api/entity-types/{slug}", () => Results.Ok(new { }));
            app.MapGet("/api/entities", () => Results.Ok(new
            {
                items = new[] { new { slug = JobAuditOutboxService.ComputeJobType, data = JsonSerializer.Serialize(new { retention_days = rig.RetentionDays }) } },
            }));
            app.MapGet("/api/entities/{slug}", (string slug) =>
            {
                if (slug == JobAuditOutboxService.EventStream) return Results.Ok(new { id = Guid.NewGuid() });
                if (rig._entities.TryGetValue(slug, out var id)) return Results.Ok(new { id });
                Interlocked.Increment(ref rig.MissingParentReads);
                return Results.NotFound();
            });
            app.MapPut("/api/entities/by-slug/{slug}", (string slug, JsonElement body) =>
            {
                var data = body.GetProperty("data");
                if (data.TryGetProperty("confidential", out var secret) && secret.ValueKind == JsonValueKind.True
                    && (!data.TryGetProperty("owner_id", out var owner) || owner.ValueKind == JsonValueKind.Null))
                {
                    Interlocked.Increment(ref rig.RejectedProjections);
                    return Results.BadRequest(new { error = "confidential_owner_required", missing = new[] { "owner_id" } });
                }
                var attempt = Interlocked.Increment(ref rig.HealthyProjections);
                if (attempt == 1 && rig.FirstProjectionError is { } status) return Results.StatusCode((int)status);
                var id = rig._entities.GetOrAdd(slug, _ => Guid.NewGuid());
                rig.RemoteStatus = data.GetProperty("status").GetString();
                return Results.Ok(new { id });
            });
            app.MapPost("/api/entities/exists", (JsonElement body) => Results.Ok(new
            {
                slugs = body.GetProperty("slugs").EnumerateArray().Select(x => x.GetString()!).Where(rig._entities.ContainsKey).ToArray(),
            }));
            app.MapPost("/api/streams/{stream}/records/exists", (JsonElement body) => Results.Ok(new
            {
                external_ids = body.GetProperty("external_ids").EnumerateArray().Select(x => x.GetString()!).Where(rig.StoredEvents.ContainsKey).ToArray(),
            }));
            app.MapPost("/api/streams/{stream}/records", (JsonElement body) =>
            {
                foreach (var row in body.GetProperty("records").EnumerateArray())
                    rig.StoredEvents[row.GetProperty("external_id").GetString()!] = 0;
                var attempt = Interlocked.Increment(ref rig.EventPostAttempts);
                return rig.LoseFirstEventResponse && attempt == 1 ? Results.StatusCode(503) : Results.Ok(new { });
            });
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            await rig.RestartAsync();
            return rig;
        }

        public async Task RestartAsync()
        {
            if (_client is not null) await _client.DisposeAsync();
            var jwt = new JwtService(new JwtOptions { SigningKey = new string('x', 64) });
            _client = new RedLeafStreamClient(server.Urls.Single(), "RedComputeTests", jwt);
            Worker = new JobAuditOutboxService(_client, (message, _) => RetryLogs.Enqueue(message), Db, () => Clock, () => Clock);
        }

        public Guid AddJob(bool confidential, JobStatus status = JobStatus.Queued)
        {
            using var db = Db();
            var job = new JobRecord
            {
                Id = Guid.NewGuid(), CapabilitySlug = "tts", ProviderName = "Synthetic",
                InputJson = "{}", QueuedAt = Clock.AddHours(-1), Status = status,
                Confidential = confidential,
            };
            var evt = new JobLifecycleEvent { JobId = job.Id, Kind = JobEventKind.Progress,
                DataJson = "{}", OccurredAt = Clock.AddHours(-1) };
            db.Jobs.Add(job);
            db.JobEvents.Add(evt);
            db.JobOutbox.AddRange(
                new JobOutboxMessage { JobId = job.Id, Kind = JobOutboxKind.JobProjection,
                    PayloadJson = JobTrackingService.SerializeProjection(job) },
                new JobOutboxMessage { JobId = job.Id, JobEventId = evt.Id, Kind = JobOutboxKind.JobEvent,
                    PayloadJson = JobTrackingService.SerializeEvent(evt) });
            db.SaveChanges();
            return job.Id;
        }


        public async ValueTask DisposeAsync()
        {
            if (_client is not null) await _client.DisposeAsync();
            await server.DisposeAsync();
            using (var db = Db())
                Microsoft.Data.Sqlite.SqliteConnection.ClearPool(
                    (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection());
            // The fixture owns this unique directory and only creates its SQLite database there.
            var directory = Path.GetDirectoryName(database)!;
            foreach (var file in Directory.EnumerateFiles(directory))
                File.Delete(file);
            Directory.Delete(directory);
        }
    }
}
