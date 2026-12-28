using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services.CacheKeepWarm;

/// <summary>What the coordinator must know of a session beyond its provider.</summary>
internal interface ICacheKeepWarmSessions
{
    /// <summary>Delivery is paused: an update or a restart is on its way.</summary>
    bool IsDeliveryPaused { get; }

    /// <summary>The session clients know, when this provider session is the one it runs on now; null otherwise.</summary>
    string? LogicalSessionId(string provider, string nativeSessionId);

    /// <summary>The provider session a session clients know runs on now.</summary>
    (string Provider, string SessionId) NativeSession(UnifiedSessionInfo session);

    /// <summary>Input is waiting, or somebody asked the session to stop.</summary>
    Task<bool> IsClaimedAsync(string sessionId, CancellationToken ct);

    /// <summary>The authority a resume of the session would run with now; null when there is none.</summary>
    Task<CacheKeepWarmAuthority?> ReadAuthorityAsync(string sessionId, CancellationToken ct);
}

/// <param name="Token">The session's execution token: a secret, never logged. Null for a session that gets none.</param>
internal sealed record CacheKeepWarmAuthority(string? Token, JobProvenance Provenance)
{
    public override string ToString() => "CacheKeepWarmAuthority { token = [redacted] }";
}

/// <summary>
/// Refreshes the prompt cache of a session that is about to lose it, through its provider's throwaway fork
/// (<see cref="IPromptCacheKeepWarmProvider"/>), so the next real message does not pay to write the whole
/// conversation again. It decides when, how many at once and when to stop, and records what each refresh cost
/// and saved; what is refreshed, and how, is the provider's.
/// </summary>
/// <remarks>
/// A due time is derived on every sweep from the session's last real request and the stored refreshes since, so
/// a restart forgets nothing and repeats nothing. A refresh is not activity: it takes no session lock, moves no
/// last activity and delays no parking. It never retries: anything but a refresh that read the cache ends
/// keep-warm for that session until a real request arrives.
/// </remarks>
internal sealed class CacheKeepWarmCoordinator
{
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);
    /// <summary>Providers and queued work come first after a start.</summary>
    internal static readonly TimeSpan BootDelay = TimeSpan.FromSeconds(30);
    internal const int MaxInFlight = 2;
    /// <summary>With less life than this left, the refresh could arrive after the cache is gone and write it whole.</summary>
    internal static readonly TimeSpan MinimumLifeLeft = TimeSpan.FromSeconds(30);
    /// <summary>Sweeps and refreshes take time; without this the last refresh inside the limit would drift past it.</summary>
    internal static readonly TimeSpan StopTolerance = TimeSpan.FromMinutes(2);
    /// <summary>Before a refresh that could not start (input queued, no authority yet) is looked at again.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    /// <summary>The provider's own reset time wins when it said one.</summary>
    internal static readonly TimeSpan ProviderPause = TimeSpan.FromHours(1);
    /// <summary>Refreshes in a row that did not read the cache before the whole provider pauses: something changed for all.</summary>
    internal const int MissesBeforePause = 3;
    /// <summary>The share of the conversation a refresh must read from cache to count as one.</summary>
    internal const double WarmShare = 0.8;
    /// <summary>
    /// Until this version ran, a Claude refresh was booked at the CLI's total, which can include what the session
    /// spent before. Those from before this moment are priced again from their tokens.
    /// </summary>
    internal static readonly DateTimeOffset CarriedCostsBefore = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

    private readonly IReadOnlyList<IPromptCacheKeepWarmProvider> _providers;
    private readonly ICacheKeepWarmSessions _sessions;
    private readonly CacheKeepWarmStore _store;
    private readonly IJobTracker _jobs;
    private readonly Func<string, ModelTokenPricing?> _pricing;
    private readonly Action<string, string> _changed;
    private readonly Action<string, Guid?> _log;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConcurrentDictionary<(string Provider, string SessionId), Task> _inFlight = new();
    private readonly ConcurrentDictionary<(string Provider, string SessionId), DateTimeOffset> _notBefore = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pausedUntil = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _misses = new(StringComparer.Ordinal);
    /// <summary>Sweeps that still look for carried costs: model prices can load minutes after a start.</summary>
    private int _correctionSweeps = 20;
    /// <summary>Whether clients last heard that a refresh is planned.</summary>
    private readonly ConcurrentDictionary<(string Provider, string SessionId), bool> _announced = new();

    /// <param name="changed">
    /// Clients should hear of a session again, (provider id, provider session id): a refresh ended, or one is planned
    /// now and was not before, or the other way round.
    /// </param>
    public CacheKeepWarmCoordinator(IEnumerable<IPromptCacheKeepWarmProvider> providers, ICacheKeepWarmSessions sessions,
        CacheKeepWarmStore store, IJobTracker jobs, Func<string, ModelTokenPricing?> pricing, Action<string, string> changed,
        Action<string, Guid?> log, Func<DateTimeOffset>? utcNow = null)
    {
        _providers = providers.Distinct<IPromptCacheKeepWarmProvider>(ReferenceEqualityComparer.Instance).ToArray();
        _sessions = sessions;
        _store = store;
        _jobs = jobs;
        _pricing = pricing;
        _changed = changed;
        _log = log;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        foreach (var provider in _providers)
            provider.PromptCacheRequestObserved += request => OnRequest(provider, request);
    }

    /// <summary>What the provider's usage answer says of keep-warm; null for a provider that has none.</summary>
    public ProviderKeepWarmUsage? Usage(string provider)
        => Find(provider) is { } found
            ? _store.Usage(provider, found.KeepConversationsWarm, _utcNow()) : null;

    /// <summary>Lays what keep-warm did, and plans, over a session leaving RedCompute.</summary>
    /// <param name="announced">It leaves as an event, so clients know from now on whether a refresh is planned.</param>
    public UnifiedSessionInfo Apply(UnifiedSessionInfo session, bool announced = false)
    {
        if (session.PromptCache is not { } cache) return session;
        var now = _utcNow();
        var native = _sessions.NativeSession(session);
        DateTimeOffset? next = null;
        // The session's own copy rules nearly every read out before its provider is asked.
        if (session.Status is SessionStatus.Idle or SessionStatus.Stopped && cache.LastRequestAt is { } requestAt
            && Find(native.Provider) is { } provider && requestAt >= Oldest(provider.KeepWarmPolicy, now)
            && provider.GetKeepWarmCandidate(native.SessionId) is { } candidate)
            next = NextRefreshAt(provider, candidate, now);
        if (announced) _announced[native] = next is not null;
        session.PromptCache = cache with { KeepWarm = _store.ForSession(session.Id, next) };
        return session;
    }

    public Task RunAsync(CancellationToken ct) => DetachedWork.Start(() => RunLoopAsync(ct));

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(BootDelay, ct);
            while (true)
            {
                try { Sweep(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log($"[KeepWarm] Sweep failed: {ex.Message}", null);
                }
                await Task.Delay(SweepInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private IPromptCacheKeepWarmProvider? Find(string provider)
        => _providers.FirstOrDefault(candidate => candidate.ProviderId == provider);

    /// <summary>A session whose last real request is older than this has nothing left to refresh.</summary>
    private static DateTimeOffset Oldest(PromptCacheKeepWarmPolicy policy, DateTimeOffset now)
        => now - policy.StopAfter - StopTolerance - policy.RefreshBefore;

    /// <summary>
    /// Starts the refreshes that are due, the cache that ends first going first, and tells clients of every session
    /// for which one is planned now and was not before, or the other way round.
    /// </summary>
    internal void Sweep(CancellationToken ct = default)
    {
        if (_sessions.IsDeliveryPaused) return;
        CorrectCarriedCosts();
        var now = _utcNow();
        var due = new List<(DateTimeOffset Expiry, IPromptCacheKeepWarmProvider Provider, PromptCacheKeepWarmCandidate Session)>();
        var seen = new HashSet<(string, string)>();
        foreach (var provider in _providers)
            foreach (var session in provider.GetKeepWarmCandidates(Oldest(provider.KeepWarmPolicy, now)))
            {
                var key = (provider.ProviderId, session.SessionId);
                seen.Add(key);
                var next = NextRefreshAt(provider, session, now);
                if (next <= now) due.Add((Plan(provider, session)!.Value.Expiry, provider, session));
                // One in flight is announced when it ends.
                if (!_inFlight.ContainsKey(key)) Announce(key, next is not null);
            }
        // No candidate any more: archived, another lifetime, an invalidated cache, or too long ago.
        foreach (var key in _announced.Keys.Where(key => !seen.Contains(key)))
        {
            Announce(key, planned: false);
            _announced.TryRemove(key, out _);
        }
        foreach (var (_, provider, session) in due.OrderBy(item => item.Expiry))
        {
            if (_inFlight.Count >= MaxInFlight) return;
            var key = (provider.ProviderId, session.SessionId);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_inFlight.TryAdd(key, finished.Task)) continue;
            _ = DetachedWork.Start(async () =>
            {
                try { await RefreshAsync(provider, session, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    _notBefore[key] = _utcNow() + RetryDelay;
                    _log($"[KeepWarm] {provider.ProviderId} session {session.SessionId}: {ex.Message}", session.JobId);
                }
                finally
                {
                    _inFlight.TryRemove(key, out _);
                    // The next one due does not wait for a sweep: many caches can end in the same minutes.
                    try { if (!ct.IsCancellationRequested) Sweep(ct); }
                    catch (Exception ex) { _log($"[KeepWarm] Sweep failed: {ex.Message}", null); }
                    finished.SetResult();
                }
            });
        }
    }

    private void Announce((string Provider, string SessionId) key, bool planned)
    {
        // Seen for the first time: clients read it like any other session.
        if (_announced.GetOrAdd(key, planned) == planned) return;
        _announced[key] = planned;
        _changed(key.Provider, key.SessionId);
    }

    /// <summary>Waits until no refresh is in flight.</summary>
    internal async Task SettleAsync()
    {
        while (_inFlight.Values.ToArray() is { Length: > 0 } running) await Task.WhenAll(running);
    }

    /// <summary>
    /// When the session's next refresh starts, which can be a moment ago; null when none will come as things are now:
    /// switched off, not eligible, past the limit, the cache lost, or the provider paused until it would be.
    /// </summary>
    private DateTimeOffset? NextRefreshAt(IPromptCacheKeepWarmProvider provider, PromptCacheKeepWarmCandidate session, DateTimeOffset now)
    {
        if (!provider.KeepConversationsWarm || Plan(provider, session) is not { } plan) return null;
        var next = plan.DueAt;
        if (_pausedUntil.TryGetValue(provider.ProviderId, out var paused) && paused > next) next = paused;
        if (_notBefore.TryGetValue((provider.ProviderId, session.SessionId), out var notBefore) && notBefore > next) next = notBefore;
        var latest = plan.Expiry - MinimumLifeLeft;
        return next < latest && now < latest ? next : null;
    }

    /// <summary>When the session's cache is to be refreshed next and when it ends; null when it is not to be.</summary>
    private (DateTimeOffset DueAt, DateTimeOffset Expiry)? Plan(IPromptCacheKeepWarmProvider provider, PromptCacheKeepWarmCandidate session)
    {
        // A session nobody came back to after its first turn never pays for a refresh.
        if (session.UserTurns < 2 || !IsResting(session)) return null;
        var anchor = session.LastRequestAt;
        foreach (var refresh in _store.Since(provider.ProviderId, session.SessionId, session.LastRequestAt))
        {
            if (refresh.Outcome != CacheRefreshOutcomes.Refreshed) return null;
            if (refresh.StartedAt > anchor) anchor = refresh.StartedAt;
        }
        var policy = provider.KeepWarmPolicy;
        var expiry = anchor + session.Lifetime;
        var dueAt = expiry - policy.RefreshBefore;
        return dueAt <= session.LastRequestAt + policy.StopAfter + StopTolerance ? (dueAt, expiry) : null;
    }

    /// <summary>
    /// No turn is running and the next message continues this conversation: idle, or stopped only until then
    /// (parked, or by a restart). Stopped by a person, failed, or stopped because its tools changed: never.
    /// </summary>
    private static bool IsResting(PromptCacheKeepWarmCandidate session)
        => session.Status == SessionStatus.Idle
            || session.Status == SessionStatus.Stopped && session.StopReason != SessionStopReasons.NativeMcpPolicyChanged
                && SessionStopReasons.IsAutoResumable(session.StopReason);

    private async Task RefreshAsync(IPromptCacheKeepWarmProvider provider, PromptCacheKeepWarmCandidate session, CancellationToken ct)
    {
        var key = (provider.ProviderId, session.SessionId);
        if (_sessions.LogicalSessionId(provider.ProviderId, session.SessionId) is not { } logicalId
            || await _sessions.IsClaimedAsync(logicalId, ct)
            || await _sessions.ReadAuthorityAsync(logicalId, ct) is not { } authority)
        {
            _notBefore[key] = _utcNow() + RetryDelay;
            return;
        }

        CacheRefreshRecord? record = null;
        // Everything is asked again at the last moment: minutes can pass behind a CLI update.
        async Task<bool> ConfirmAsync()
        {
            var now = _utcNow();
            if (_sessions.IsDeliveryPaused
                || provider.GetKeepWarmCandidate(session.SessionId) is not { } current
                || current.LastRequestAt != session.LastRequestAt || !(NextRefreshAt(provider, current, now) <= now)
                || _sessions.LogicalSessionId(provider.ProviderId, session.SessionId) != logicalId
                || await _sessions.IsClaimedAsync(logicalId, ct))
                return false;
            record = _store.Begin(new(0, provider.ProviderId, logicalId, session.SessionId, current.Model,
                current.LastRequestAt, now, current.Lifetime, CacheRefreshOutcomes.Started));
            return true;
        }

        PromptCacheRefresh result;
        try
        {
            using var scope = authority.Token is { } token ? SessionScratch.PushExecutionToken(token) : null;
            result = await provider.RefreshPromptCacheAsync(new(session.SessionId, authority.Provenance, ConfirmAsync), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (record is not null) _store.Discard(record);
            throw;
        }
        catch (Exception ex)
        {
            result = new(PromptCacheRefreshOutcome.Failed, session.Model, Error: ex.Message);
        }

        if (record is null || result.Outcome == PromptCacheRefreshOutcome.NotLaunched)
        {
            if (record is not null) _store.Discard(record);
            _notBefore[key] = _utcNow() + RetryDelay;
            return;
        }
        Finish(provider, session, authority.Provenance, record, result);
    }

    private void Finish(IPromptCacheKeepWarmProvider provider, PromptCacheKeepWarmCandidate session, JobProvenance provenance,
        CacheRefreshRecord record, PromptCacheRefresh result)
    {
        var model = result.Model ?? record.Model;
        record = record with
        {
            Model = model, CompletedAt = _utcNow(), Outcome = Outcome(result, session.ContextTokens),
            InputTokens = result.InputTokens, CachedTokens = result.CachedTokens, WrittenTokens = result.WrittenTokens,
            OutputTokens = result.OutputTokens, StartupTokens = result.StartupTokens, Error = OneLine(result.Error),
            CostUsd = Cost(result, Price(model), provider.KeepWarmPolicy.WriteMultiplier),
        };
        try { record = record with { JobId = CountSpend(session, provenance, record) }; }
        catch (Exception ex)
        {
            _log($"[KeepWarm] The refresh of {session.SessionId} could not be counted as a job: {ex.Message}", session.JobId);
        }
        _store.Complete(record);
        Pace(record, result.RetryAfter);
        var cost = record.CostUsd is { } usd ? "$" + usd.ToString("0.0000", CultureInfo.InvariantCulture) : "unknown";
        _log($"[KeepWarm] {record.Provider} session {record.SessionId}: {record.Outcome}, cached tokens read "
            + $"{Tokens(record.CachedTokens)}, tokens written {Tokens(record.WrittenTokens)}, cost {cost}"
            + (record.Error is { } error ? $" ({error})" : ""), session.JobId);
        _changed(record.Provider, record.NativeSessionId);
    }

    /// <summary>
    /// Whether the refresh read the conversation from cache, apart from the start other sessions keep warm anyway.
    /// The conversation is what its last real request sent: a refresh adds words of its own, which are never cached.
    /// </summary>
    internal static string Outcome(PromptCacheRefresh result, long? contextTokens) => result.Outcome switch
    {
        PromptCacheRefreshOutcome.Completed when result is { InputTokens: { } input, CachedTokens: { } cached }
            => cached - (result.StartupTokens ?? 0) >= WarmShare * (Math.Min(contextTokens ?? input, input) - (result.StartupTokens ?? 0))
                ? CacheRefreshOutcomes.Refreshed : CacheRefreshOutcomes.Cold,
        PromptCacheRefreshOutcome.ShorterLifetime => CacheRefreshOutcomes.ShorterLifetime,
        PromptCacheRefreshOutcome.UsageLimited => CacheRefreshOutcomes.UsageLimited,
        _ => CacheRefreshOutcomes.Failed,
    };

    /// <summary>What the provider reported, otherwise its tokens at list prices; null when either is unknown.</summary>
    internal static double? Cost(PromptCacheRefresh result, ModelTokenPricing? price, double writeMultiplier)
        => result.CostUsd ?? TokenCost(result.CachedTokens, result.WrittenTokens, result.OutputTokens, price, writeMultiplier);

    private static double? TokenCost(long? cachedTokens, long? writtenTokens, long? outputTokens, ModelTokenPricing? price,
        double writeMultiplier)
        => price is not null && cachedTokens is { } cached && writtenTokens is { } written && outputTokens is { } output
            ? (cached * price.CachedInputUsdPerMillion + written * price.InputUsdPerMillion * writeMultiplier
                + output * price.OutputUsdPerMillion) / 1_000_000
            : null;

    /// <summary>Prices the refreshes from before <see cref="CarriedCostsBefore"/> again. Repeating it changes nothing.</summary>
    private void CorrectCarriedCosts()
    {
        if (_correctionSweeps == 0 || Find("claude-code") is not { } claude) return;
        _correctionSweeps--;
        var corrected = _store.Reprice(claude.ProviderId, CarriedCostsBefore, refresh => TokenCost(refresh.CachedTokens,
            refresh.WrittenTokens, refresh.OutputTokens, Price(refresh.Model), claude.KeepWarmPolicy.WriteMultiplier));
        if (corrected > 0) _log($"[KeepWarm] Corrected the cost of {corrected} earlier refresh(es)", null);
    }

    private ModelTokenPricing? Price(string? model) => model is null ? null : _pricing(model);

    private static string Tokens(long? count) => count?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    private void Pace(CacheRefreshRecord record, DateTimeOffset? retryAfter)
    {
        if (record.Outcome == CacheRefreshOutcomes.Refreshed)
        {
            _misses.TryRemove(record.Provider, out _);
            return;
        }
        var limited = record.Outcome == CacheRefreshOutcomes.UsageLimited;
        if (_misses.AddOrUpdate(record.Provider, 1, (_, count) => count + 1) < MissesBeforePause && !limited) return;
        _misses.TryRemove(record.Provider, out _);
        var now = _utcNow();
        var until = limited && retryAfter > now ? retryAfter.Value : now + ProviderPause;
        _pausedUntil[record.Provider] = until;
        var why = limited ? "usage limit" : $"{MissesBeforePause} refreshes in a row did not read the cache";
        _log($"[KeepWarm] {record.Provider}: no refresh before {until:O} ({why})", null);
    }

    /// <summary>
    /// The refresh as a job of its own under the session's, where RedCompute counts what providers cost. The
    /// conversation's own cost and turns stay untouched.
    /// </summary>
    private Guid CountSpend(PromptCacheKeepWarmCandidate session, JobProvenance provenance, CacheRefreshRecord record)
    {
        var parent = session.JobId is { } parentId ? _jobs.GetJob(parentId) : null;
        var job = _jobs.CreateJob(new JobSubmission("ai-session", parent?.ProviderName ?? record.Provider,
            JsonSerializer.Serialize(new { operation = "cache-keep-warm", sessionId = record.SessionId, model = record.Model }),
            provenance with
            {
                Trace = provenance.Trace with { ParentJobId = session.JobId?.ToString() },
                Cause = JobCauses.App,
                CapturedAt = _utcNow(),
            },
            Name: "Cache keep-warm", Rationale: "Kept a session's prompt cache from expiring",
            // Unknown counts as confidential, as everywhere else.
            Confidential: parent?.Confidential != false));
        _jobs.MarkRunning(job.Id);
        var result = JsonSerializer.Serialize(new
        {
            outcome = record.Outcome, cachedTokens = record.CachedTokens, writtenTokens = record.WrittenTokens,
            outputTokens = record.OutputTokens, costUsd = record.CostUsd,
        });
        // A cold refresh was answered and billed too: its job completes, with its cost.
        if (record.InputTokens is not null || record.CostUsd is not null)
            _jobs.MarkCompleted(job.Id, resultJson: result, costUsd: record.CostUsd);
        else
            _jobs.MarkFailed(job.Id, record.Error ?? "The refresh failed", resultJson: result);
        return job.Id;
    }

    /// <summary>
    /// A real request came. When it is later than the cache would have lived, a refresh ran in between and the
    /// request did read the cache, the refresh saved writing those tokens again.
    /// </summary>
    private void OnRequest(IPromptCacheKeepWarmProvider provider, PromptCacheRequestObservation request)
    {
        try
        {
            _notBefore.TryRemove((provider.ProviderId, request.SessionId), out _);
            if (request.PreviousRequestAt is not { } previous) return;
            var refresh = _store.Since(provider.ProviderId, request.SessionId, previous)
                .LastOrDefault(item => item.Outcome == CacheRefreshOutcomes.Refreshed && item.StartedAt < request.RequestAt);
            var gap = request.RequestAt - previous;
            if (refresh is null || gap <= refresh.Lifetime) return;
            // Without the shared start nobody can say how much of the read was the conversation's own.
            if (refresh is not { StartupTokens: { } startup, CachedTokens: { } kept }) return;
            var saved = Math.Min(request.CachedTokens, kept) - startup;
            if (saved <= 0) return;

            var policy = provider.KeepWarmPolicy;
            // The discount is on the money only: the tokens really were read from the kept cache.
            double? gross = Price(refresh.Model) is { } price
                ? saved * (price.InputUsdPerMillion * policy.WriteMultiplier - price.CachedInputUsdPerMillion) / 1_000_000
                    * (policy.ChanceLost?.Invoke(gap) ?? 1)
                : null;
            _store.Record(new(provider.ProviderId, refresh.SessionId, request.SessionId, refresh.Model, previous,
                request.RequestAt, request.CachedTokens, saved, gross));
        }
        catch (Exception ex)
        {
            _log($"[KeepWarm] A request of {request.SessionId} could not be checked for savings: {ex.Message}", null);
        }
    }

    private static string? OneLine(string? error)
        => error?.ReplaceLineEndings(" ") is { Length: > 300 } text ? text[..300] : error?.ReplaceLineEndings(" ");
}
