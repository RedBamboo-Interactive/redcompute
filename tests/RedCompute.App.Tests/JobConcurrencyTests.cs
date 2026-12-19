using Microsoft.EntityFrameworkCore;
using RedCompute.App.Data;
using RedCompute.App.Services.Jobs;
using RedCompute.Core.Jobs;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// GET /jobs/concurrency: how many jobs of each capability ran at once, bucket by bucket, so the Capabilities page draws
/// a day or a week without downloading every job of it.
/// </summary>
public sealed class JobConcurrencyTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Since = Now.AddMinutes(-10);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private const string Zero = "node_zero";
    private const string Remote = "node_remote";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "redcompute-concurrency-tests", Guid.NewGuid().ToString("N"));
    private readonly string _database;

    public JobConcurrencyTests()
    {
        _database = Path.Combine(_directory, "jobs.db");
        Directory.CreateDirectory(_directory);
        using var db = Db();
        db.Database.EnsureCreated();
        db.MigrateSchema();
    }

    private static JobConcurrencyCandidate Job(string slug, JobStatus status, double startMin, double? endMin,
        string? node = Zero, Guid? id = null)
        => new(id ?? Guid.NewGuid(), slug, status, Since.AddMinutes(startMin),
            endMin is { } e ? Since.AddMinutes(e) : null, node, false);

    private static IReadOnlyDictionary<string, JobConcurrencyBucket[]> Series(IEnumerable<JobConcurrencyCandidate> jobs,
        IReadOnlySet<Guid>? idle = null)
        => JobConcurrency.Series(jobs, Since, Minute, 10, Now, Now.AddMinutes(5), node => node ?? Zero, idle);

    [Fact]
    public void A_bucket_holds_the_peak_in_flight_at_once_and_its_node_split()
    {
        var series = Series([
            Job("ai-session", JobStatus.Completed, 0.2, 0.8),
            Job("ai-session", JobStatus.Completed, 0.5, 2.5, Remote),
            Job("ai-session", JobStatus.Completed, 0.6, 0.7),
            Job("tts", JobStatus.Completed, 4.1, 4.2),
        ]);

        var ai = series["ai-session"];
        Assert.Equal(3, ai[0].Peak);
        Assert.Equal(new Dictionary<string, int> { [Zero] = 2, [Remote] = 1 }, ai[0].ByNode);
        // Still in flight across the next bucket boundaries.
        Assert.Equal(1, ai[1].Peak);
        Assert.Equal(1, ai[2].Peak);
        Assert.Equal(new Dictionary<string, int> { [Remote] = 1 }, ai[2].ByNode);
        Assert.Equal(0, ai[3].Peak);
        Assert.Equal(1, series["tts"][4].Peak);
    }

    [Fact]
    public void Back_to_back_jobs_are_sequential_not_parallel()
    {
        var series = Series([
            Job("tts", JobStatus.Completed, 1.0, 1.5),
            Job("tts", JobStatus.Completed, 1.5, 1.9),
        ]);
        Assert.Equal(1, series["tts"][1].Peak);
        Assert.Equal(2, series["tts"][1].StartedByNode![Zero]);
    }

    [Fact]
    public void Starts_count_once_in_the_start_bucket_across_nodes_including_idle_sessions()
    {
        var idle = Job("ai-session", JobStatus.Running, 1, null, Remote);
        var series = Series([
            Job("ai-session", JobStatus.Completed, -1, 0.5),
            Job("ai-session", JobStatus.Completed, 1, 3.5),
            Job("ai-session", JobStatus.Running, 1.5, null),
            new(Guid.NewGuid(), "ai-session", JobStatus.Failed, null, Since.AddMinutes(1.9), Zero, false),
            Job("ai-session", JobStatus.Running, 10, null),
            idle,
        ], new HashSet<Guid> { idle.Id });

        var ai = series["ai-session"];
        Assert.Equal(new Dictionary<string, int> { [Zero] = 2, [Remote] = 1 }, ai[1].StartedByNode);
        Assert.Equal(new Dictionary<string, int> { [Zero] = 2 }, ai[1].ByNode);
        Assert.Equal(1, ai[1].Failures);
        Assert.All(ai.Where((_, i) => i != 1), bucket => Assert.Null(bucket.StartedByNode));

        var onlyIdle = Series([idle], new HashSet<Guid> { idle.Id })["ai-session"][1];
        Assert.Equal(0, onlyIdle.Peak);
        Assert.Equal(1, onlyIdle.StartedByNode![Remote]);
    }

    [Fact]
    public void A_job_that_ended_exactly_as_a_bucket_opens_is_not_in_it()
    {
        var series = Series([Job("tts", JobStatus.Completed, 0.5, 1.0)]);
        Assert.Equal(1, series["tts"][0].Peak);
        Assert.Equal(0, series["tts"][1].Peak);
    }

    [Fact]
    public void Failures_count_in_the_bucket_they_ended_in_even_without_a_start()
    {
        var neverStarted = new JobConcurrencyCandidate(Guid.NewGuid(), "image-gen", JobStatus.Failed, null, Since.AddMinutes(3.5), Zero, false);
        var series = Series([
            neverStarted,
            Job("image-gen", JobStatus.TimedOut, 2.0, 3.2),
            Job("image-gen", JobStatus.Cancelled, 5.0, 5.5),
        ]);
        var image = series["image-gen"];
        Assert.Equal(2, image[3].Failures);
        Assert.Equal(0, image[5].Failures);
        Assert.Equal(1, image[5].Peak);
    }

    [Fact]
    public void A_running_job_is_in_flight_until_now_unless_it_is_an_idle_session()
    {
        var idle = Job("ai-session", JobStatus.Running, 1, null);
        var series = Series([Job("ai-session", JobStatus.Running, 8.5, null), idle], new HashSet<Guid> { idle.Id });
        var ai = series["ai-session"];
        Assert.Equal(0, ai[1].Peak);
        Assert.Equal(1, ai[8].Peak);
        Assert.Equal(1, ai[9].Peak);
    }

    [Fact]
    public void Jobs_stamped_in_the_future_by_a_clock_jump_and_quiet_capabilities_are_left_out()
    {
        var series = Series([
            Job("tts", JobStatus.Completed, 2, 60),
            Job("music-gen", JobStatus.Completed, -30, -20),
        ]);
        Assert.Empty(series);
    }

    [Fact]
    public void A_job_with_no_node_counts_on_the_legacy_node()
    {
        var series = Series([Job("stt", JobStatus.Completed, 0.1, 0.4, node: null)]);
        Assert.Equal(new Dictionary<string, int> { [Zero] = 1 }, series["stt"][0].ByNode);
    }

    [Fact]
    public void A_week_of_thirty_minute_jobs_aggregates_without_reading_them_bucket_by_bucket()
    {
        var since = Now.AddDays(-7);
        var jobs = Enumerable.Range(0, 7 * 48).Select(i => new JobConcurrencyCandidate(Guid.NewGuid(), "ai-session",
            JobStatus.Completed, since.AddMinutes(30 * i + 1), since.AddMinutes(30 * i + 20), Zero, false)).ToList();
        var series = JobConcurrency.Series(jobs, since, TimeSpan.FromHours(4), 42, Now, Now, n => n ?? Zero);
        Assert.All(series["ai-session"], b => Assert.Equal(1, b.Peak));
    }

    [Fact]
    public void Bucket_count_covers_the_range_with_a_last_bucket_that_may_run_past_it()
    {
        Assert.Equal(48, JobConcurrency.BucketCount(Now.AddDays(-1), Now, TimeSpan.FromMinutes(30)));
        Assert.Equal(3, JobConcurrency.BucketCount(Now, Now.AddMinutes(2.5), Minute));
        Assert.Equal(1, JobConcurrency.BucketCount(Now, Now, Minute));
    }

    [Fact]
    public void Candidates_are_the_running_jobs_and_those_that_ended_inside_the_range()
    {
        var running = AddRaw("ai-session", JobStatus.Running, -120, null);
        var endedInside = AddRaw("tts", JobStatus.Completed, -15, -5);
        var startedBeforeEndedInside = AddRaw("ai-session", JobStatus.Completed, -600, -8);
        AddRaw("tts", JobStatus.Completed, -40, -20);
        AddRaw("tts", JobStatus.Queued, null, null);
        var failedUnstarted = AddRaw("image-gen", JobStatus.Failed, null, -3);
        var confidential = AddRaw("ai-session", JobStatus.Completed, -9, -4, confidential: true);
        AddRaw("tts", JobStatus.Completed, 2, 3);

        var jobs = new JobTrackingService(Db, () => Now);
        var all = jobs.GetConcurrencyCandidates(Since, Now).Select(j => j.Id).ToHashSet();
        Assert.Equal(new HashSet<Guid> { running, endedInside, startedBeforeEndedInside, failedUnstarted, confidential }, all);

        var readable = jobs.GetConcurrencyCandidates(Since, Now, job => !job.Confidential).Select(j => j.Id).ToHashSet();
        Assert.DoesNotContain(confidential, readable);
        Assert.Contains(running, readable);
    }

    [Fact]
    public void The_candidates_are_read_from_indexes_and_never_from_the_rows()
    {
        using var db = Db();
        db.Database.OpenConnection();
        using var command = JobTrackingService.ConcurrencyCandidates(db.Jobs, Since).CreateDbCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
        var steps = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) steps.Add(reader.GetString(3));
        var plan = string.Join(" | ", steps);
        Assert.Contains("COVERING INDEX IX_Jobs_Concurrency (CompletedAt>?)", plan);
        Assert.DoesNotContain("SCAN", plan);
    }

    [Fact]
    public void The_concurrency_index_is_built_once()
    {
        var path = Path.Combine(_directory, "fresh.db");
        using (var db = new RedComputeDbContext(path))
        {
            db.Database.EnsureCreated();
            db.MigrateSchema();
            Assert.NotNull(db.JobConcurrencyIndexBuiltIn);
        }
        using (var db = new RedComputeDbContext(path))
        {
            db.MigrateSchema();
            Assert.Null(db.JobConcurrencyIndexBuiltIn);
        }
    }

    private Guid AddRaw(string slug, JobStatus status, double? startMin, double? endMin, bool confidential = false)
    {
        using var db = Db();
        var job = new JobRecord
        {
            CapabilitySlug = slug, ProviderName = "Local", Status = status, Confidential = confidential,
            QueuedAt = Now.AddMinutes(startMin ?? endMin ?? 0).AddSeconds(-1),
            StartedAt = startMin is { } s ? Now.AddMinutes(s) : null,
            CompletedAt = endMin is { } e ? Now.AddMinutes(e) : null,
        };
        db.Jobs.Add(job);
        db.SaveChanges();
        return job.Id;
    }

    private RedComputeDbContext Db() => new(_database);

    public void Dispose()
    {
        SqliteCleanup();
        try { Directory.Delete(_directory, true); } catch { /* best effort */ }
    }

    private static void SqliteCleanup() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
}
