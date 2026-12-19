using System.Text.Json.Serialization;
using RedCompute.Core.Jobs;

namespace RedCompute.App.Services.Jobs;

/// <summary>What the concurrency aggregate reads of one job: when it ran, where, and how it ended.</summary>
public sealed record JobConcurrencyCandidate(
    Guid Id,
    string CapabilitySlug,
    JobStatus Status,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? NodeId,
    bool Confidential);

/// <summary>One bucket's peak and node split, failures, and jobs started by node.</summary>
public sealed record JobConcurrencyBucket(int Peak, IReadOnlyDictionary<string, int> ByNode, int Failures,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, int>? StartedByNode = null)
{
    public static readonly JobConcurrencyBucket Empty = new(0, new Dictionary<string, int>(), 0);
}

/// <summary>
/// How many jobs of each capability ran at once, bucket by bucket. A job is in flight from StartedAt to
/// CompletedAt (to now while it runs). Within a bucket the peak is the largest number in flight at any
/// instant; a job ending at the instant another starts does not overlap it.
/// </summary>
public static class JobConcurrency
{
    /// <summary>The most buckets one request may ask for.</summary>
    public const int MaxBuckets = 1000;
    /// <summary>The longest range one request may cover.</summary>
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(31);
    /// <summary>The shortest bucket.</summary>
    public static readonly TimeSpan MinBucket = TimeSpan.FromSeconds(10);

    private static readonly HashSet<JobStatus> Failed = [JobStatus.Failed, JobStatus.TimedOut];

    /// <summary>The number of buckets covering [since, until): the last one may run past until.</summary>
    public static int BucketCount(DateTimeOffset since, DateTimeOffset until, TimeSpan bucket)
        => Math.Max(1, (int)Math.Ceiling((until - since).Ticks / (double)bucket.Ticks));

    /// <summary>
    /// The series of every capability that ran or failed in [since, since + count × bucket). Jobs stamped later
    /// than <paramref name="latestPlausible"/> (a clock jump wrote them) are left out. An open AI session waiting
    /// for input counts once in its start bucket and is excluded from the in-flight peak. A job with no node counts
    /// on <paramref name="resolveNode"/>'s answer for null.
    /// </summary>
    public static IReadOnlyDictionary<string, JobConcurrencyBucket[]> Series(
        IEnumerable<JobConcurrencyCandidate> jobs,
        DateTimeOffset since,
        TimeSpan bucket,
        int count,
        DateTimeOffset now,
        DateTimeOffset latestPlausible,
        Func<string?, string> resolveNode,
        IReadOnlySet<Guid>? excludeRunning = null)
    {
        var first = since.UtcTicks;
        var size = bucket.Ticks;
        var end = first + size * count;
        var nowTicks = now.UtcTicks;

        var failures = new Dictionary<string, int[]>(StringComparer.Ordinal);
        var starts = new Dictionary<string, Dictionary<string, int>?[]>(StringComparer.Ordinal);
        var events = new Dictionary<string, List<(long At, int Delta, string Node)>>(StringComparer.Ordinal);

        foreach (var job in jobs)
        {
            if (job.StartedAt > latestPlausible || job.CompletedAt > latestPlausible) continue;

            if (job.CompletedAt is { } ended && Failed.Contains(job.Status))
            {
                var i = (ended.UtcTicks - first) / size;
                if (ended.UtcTicks >= first && i < count)
                {
                    if (!failures.TryGetValue(job.CapabilitySlug, out var counts))
                        failures[job.CapabilitySlug] = counts = new int[count];
                    counts[i]++;
                }
            }

            if (job.StartedAt is not { } started || job.Status == JobStatus.Queued) continue;
            var from = started.UtcTicks;
            if (from >= end) continue;

            var node = resolveNode(job.NodeId);
            if (from >= first && from <= nowTicks)
            {
                if (!starts.TryGetValue(job.CapabilitySlug, out var counts))
                    starts[job.CapabilitySlug] = counts = new Dictionary<string, int>?[count];
                var byNode = counts[(from - first) / size] ??= new Dictionary<string, int>(StringComparer.Ordinal);
                byNode[node] = byNode.GetValueOrDefault(node) + 1;
            }

            if (job.Status == JobStatus.Running && excludeRunning?.Contains(job.Id) == true) continue;
            // A running job runs at least until now; a job that has not ended yet but is no longer Running
            // (a state written without its end) ends where it started.
            var to = job.CompletedAt?.UtcTicks
                ?? (job.Status == JobStatus.Running ? Math.Max(nowTicks, from) : from);
            if (to <= from) to = from + TimeSpan.TicksPerMillisecond;
            if (to <= first) continue;
            if (!events.TryGetValue(job.CapabilitySlug, out var list))
                events[job.CapabilitySlug] = list = [];
            list.Add((from, +1, node));
            list.Add((to, -1, node));
        }

        var result = new Dictionary<string, JobConcurrencyBucket[]>(StringComparer.Ordinal);
        foreach (var slug in events.Keys.Union(failures.Keys).Union(starts.Keys))
        {
            var buckets = new JobConcurrencyBucket[count];
            failures.TryGetValue(slug, out var failed);
            starts.TryGetValue(slug, out var started);
            var list = events.TryGetValue(slug, out var l) ? l : [];
            // Ends before starts at the same instant: back-to-back jobs are sequential, not parallel.
            list.Sort((x, y) => x.At != y.At ? x.At.CompareTo(y.At) : x.Delta.CompareTo(y.Delta));

            var current = new Dictionary<string, int>(StringComparer.Ordinal);
            var total = 0;
            var e = 0;
            for (var b = 0; b < count; b++)
            {
                var bStart = first + b * size;
                var bEnd = bStart + size;
                // Everything up to and including the bucket's first instant: what is in flight as it opens.
                while (e < list.Count && list[e].At <= bStart) Apply(list[e++]);
                var peak = total;
                var byNode = Snapshot(current);
                while (e < list.Count && list[e].At < bEnd)
                {
                    Apply(list[e++]);
                    if (total > peak)
                    {
                        peak = total;
                        byNode = Snapshot(current);
                    }
                }
                var f = failed?[b] ?? 0;
                var startedByNode = started?[b];
                buckets[b] = peak == 0 && f == 0 && startedByNode is null
                    ? JobConcurrencyBucket.Empty
                    : new JobConcurrencyBucket(peak, byNode, f, startedByNode);
            }
            if (buckets.Any(x => x != JobConcurrencyBucket.Empty)) result[slug] = buckets;

            void Apply((long At, int Delta, string Node) ev)
            {
                current[ev.Node] = current.GetValueOrDefault(ev.Node) + ev.Delta;
                total += ev.Delta;
            }
        }
        return result;
    }

    private static Dictionary<string, int> Snapshot(Dictionary<string, int> current)
    {
        var copy = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (node, n) in current)
            if (n > 0) copy[node] = n;
        return copy;
    }
}
