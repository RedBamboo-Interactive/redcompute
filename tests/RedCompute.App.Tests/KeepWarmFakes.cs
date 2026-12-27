using RedCompute.App.Services.CacheKeepWarm;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.Plugin.Codex;
using RedCompute.PluginSdk;

namespace RedCompute.App.Tests;

/// <summary>What the cache keep-warm coordinator talks to, without a CLI, a queue or a job database.</summary>
internal static class KeepWarmFakes
{
    internal sealed class Sessions : ICacheKeepWarmSessions
    {
        public static readonly CacheKeepWarmAuthority Default = new("secret-token", JobProvenance.DirectRedCompute(
            "POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "request-1", null));

        public bool IsDeliveryPaused { get; set; }
        public bool Claimed { get; set; }
        public CacheKeepWarmAuthority? Authority { get; set; } = Default;
        public Func<string, string?> Logical { get; set; } = id => id;

        public (string Provider, string SessionId) NativeSession(UnifiedSessionInfo session) => (session.Provider, session.Id);
        public string? LogicalSessionId(string provider, string nativeSessionId) => Logical(nativeSessionId);
        public Task<bool> IsClaimedAsync(string sessionId, CancellationToken ct) => Task.FromResult(Claimed);
        public Task<CacheKeepWarmAuthority?> ReadAuthorityAsync(string sessionId, CancellationToken ct) => Task.FromResult(Authority);
    }

    /// <summary>A provider whose fork is a function. The lifetimes and policies are the real providers' own.</summary>
    internal sealed class Provider(string id, string model, TimeSpan lifetime, PromptCacheKeepWarmPolicy policy,
        double? reportedCost, Func<DateTimeOffset> clock) : IPromptCacheKeepWarmProvider
    {
        public static Provider Claude(Func<DateTimeOffset> clock) => new("claude-code", "claude-opus-5-6",
            TimeSpan.FromSeconds(ClaudeSessionService.KeepWarmTtlSeconds), ClaudeSessionService.KeepWarmPolicy, 0.053, clock);

        public static Provider Codex(Func<DateTimeOffset> clock) => new("codex", "gpt-6.2-sol",
            TimeSpan.FromSeconds(CodexPromptCache.GuaranteedSeconds), CodexPromptCache.KeepWarmPolicy, null, clock);

        private readonly object _gate = new();
        private readonly Dictionary<string, PromptCacheKeepWarmCandidate> _sessions = [];
        private readonly List<string> _launched = [];

        public string ProviderId => id;
        public bool KeepConversationsWarm { get; set; } = true;
        public PromptCacheKeepWarmPolicy KeepWarmPolicy => policy;
        public Func<PromptCacheRefresh>? Answer { get; set; }
        public Action? BeforeConfirm { get; set; }
        public Task Hold { get; set; } = Task.CompletedTask;
        public TaskCompletionSource Launched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<DateTimeOffset> Refreshes { get; } = [];
        public string[] LaunchedIds { get { lock (_gate) return [.. _launched]; } }
        public string? TokenSeen { get; private set; }
        public event Action<PromptCacheRequestObservation>? PromptCacheRequestObserved;

        /// <summary>100,000 tokens sent, all but 600 from cache, 20,000 of them the start every session shares.</summary>
        public PromptCacheRefresh Warm() => new(PromptCacheRefreshOutcome.Completed, model, 100_000, 99_400, 600, 4,
            reportedCost, StartupTokens: 20_000);

        /// <summary>The coordinator of an earlier start no longer listens.</summary>
        public void Forget() => PromptCacheRequestObserved = null;

        public PromptCacheKeepWarmCandidate Add(DateTimeOffset requestAt, string sessionId = "s1", int turns = 2)
            => Set(new(sessionId, null, model, Core.Sessions.SessionStatus.Idle, null, requestAt, lifetime, turns, 99_500));

        public PromptCacheKeepWarmCandidate Set(PromptCacheKeepWarmCandidate session)
        {
            lock (_gate) return _sessions[session.SessionId] = session;
        }

        public void Remove(string sessionId)
        {
            lock (_gate) _sessions.Remove(sessionId);
        }

        public void Request(string sessionId, DateTimeOffset at, long cached = 99_500)
        {
            DateTimeOffset previous;
            lock (_gate)
            {
                previous = _sessions[sessionId].LastRequestAt;
                _sessions[sessionId] = _sessions[sessionId] with { LastRequestAt = at };
            }
            PromptCacheRequestObserved?.Invoke(new(sessionId, previous, at, cached, model));
        }

        public IReadOnlyList<PromptCacheKeepWarmCandidate> GetKeepWarmCandidates(DateTimeOffset since)
        {
            lock (_gate) return _sessions.Values.Where(session => session.LastRequestAt >= since).ToArray();
        }

        public PromptCacheKeepWarmCandidate? GetKeepWarmCandidate(string sessionId)
        {
            lock (_gate) return _sessions.GetValueOrDefault(sessionId);
        }

        public async Task<PromptCacheRefresh> RefreshPromptCacheAsync(PromptCacheRefreshRequest request, CancellationToken ct)
        {
            BeforeConfirm?.Invoke();
            if (!await request.ConfirmLaunch()) return new(PromptCacheRefreshOutcome.NotLaunched);
            lock (_gate)
            {
                TokenSeen = SessionScratch.Environment(null)?.GetValueOrDefault("REDLEAF_EXECUTION_TOKEN");
                _launched.Add(request.SessionId);
                Refreshes.Add(clock());
            }
            Launched.TrySetResult();
            await Hold;
            return Answer?.Invoke() ?? Warm();
        }
    }

    internal sealed class Jobs : IJobTracker
    {
        private readonly Dictionary<Guid, JobRecord> _jobs = [];
        public List<(Guid Id, JobSubmission Submission)> Created { get; } = [];
        public Dictionary<Guid, double?> Costs { get; } = [];

        public JobRecord CreateJob(JobSubmission submission)
        {
            var job = new JobRecord { CapabilitySlug = submission.CapabilitySlug, ProviderName = submission.ProviderName };
            lock (_jobs)
            {
                _jobs[job.Id] = job;
                Created.Add((job.Id, submission));
            }
            return job;
        }

        public JobRecord? GetJob(Guid jobId) { lock (_jobs) return _jobs.GetValueOrDefault(jobId); }
        public void MarkRunning(Guid jobId) { }
        public void MarkCompleted(Guid jobId, string? outputLocation = null, long? outputSizeBytes = null,
            string? contentType = null, string? resultJson = null, double? costUsd = null) { lock (_jobs) Costs[jobId] = costUsd; }
        public void MarkFailed(Guid jobId, string errorMessage, string? errorDetails = null, string? resultJson = null) { }
        public void MarkCancelled(Guid jobId) { }
        public void UpdateName(Guid jobId, string name) { }
    }
}
