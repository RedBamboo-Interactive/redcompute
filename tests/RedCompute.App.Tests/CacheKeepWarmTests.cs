using System.Text.Json;
using System.Text.Json.Serialization;
using RedCompute.App.Services.CacheKeepWarm;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>When a session's prompt cache is refreshed, when it is not, and what is recorded; on a clock only the test moves.</summary>
public sealed class CacheKeepWarmTests : IDisposable
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-27T10:00:00Z");

    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(), "cache-keep-warm", Guid.NewGuid().ToString("N"));
    private readonly KeepWarmFakes.Sessions _sessions = new();
    private readonly KeepWarmFakes.Jobs _jobs = new();
    private readonly List<string> _log = [];
    private readonly List<string> _changed = [];
    // List prices per million tokens: input, cached input, output.
    private readonly Dictionary<string, ModelTokenPricing> _prices = new()
    {
        ["claude-opus-5-6"] = new(4, 0.2, 20),
        ["gpt-6.2-sol"] = new(2, 0.1, 10),
    };
    /// <summary>What <see cref="KeepWarmFakes.Provider.Warm"/> costs on Claude: 99,400 read, 600 written at twice the input price, 4 out.</summary>
    private const double ClaudeRefreshUsd = (99_400 * 0.2 + 600 * 4 * 2 + 4 * 20) / 1e6;
    private readonly KeepWarmFakes.Provider _claude;
    private readonly KeepWarmFakes.Provider _codex;
    private DateTimeOffset _now = Start;
    private CacheKeepWarmStore _store = null!;
    private CacheKeepWarmCoordinator _coordinator = null!;

    public CacheKeepWarmTests()
    {
        _claude = KeepWarmFakes.Provider.Claude(() => _now);
        _codex = KeepWarmFakes.Provider.Codex(() => _now);
        Boot();
    }

    /// <summary>RedCompute starting: the store is read again and nothing else is remembered.</summary>
    private void Boot()
    {
        _claude.Forget();
        _codex.Forget();
        _store = new CacheKeepWarmStore(Path.Combine(_root, "redcompute.db"));
        _coordinator = new CacheKeepWarmCoordinator([_claude, _codex], _sessions, _store, _jobs,
            model => _prices.GetValueOrDefault(model), Broadcast,
            (line, _) => { lock (_log) _log.Add(line); }, () => _now);
    }

    /// <summary>As RedCompute sends it: the event is the session, with what is planned laid over it.</summary>
    private void Broadcast(string provider, string sessionId)
    {
        _changed.Add($"{provider}/{sessionId}");
        if ((provider == "codex" ? _codex : _claude).GetKeepWarmCandidate(sessionId) is { } session)
            _coordinator.Apply(Session(sessionId, session.Status, provider, session.LastRequestAt), announced: true);
    }

    private async Task SweepAt(double minutes)
    {
        _now = Start.AddMinutes(minutes);
        _coordinator.Sweep();
        await _coordinator.SettleAsync();
    }

    /// <summary>Sweeps every 15 s, as RedCompute does.</summary>
    private async Task RunUntil(double minutes, double from = 0)
    {
        for (var at = from; at <= minutes; at += 0.25) await SweepAt(at);
    }

    private static double[] Minutes(KeepWarmFakes.Provider provider)
        => provider.Refreshes.Select(at => (at - Start).TotalMinutes).ToArray();

    // --- when ---

    [Fact]
    public async Task Claude_is_refreshed_three_minutes_before_the_hour_and_each_refresh_starts_it_again_until_three_hours()
    {
        _claude.Add(Start);
        await RunUntil(6 * 60);
        Assert.Equal([57, 114, 171], Minutes(_claude));
    }

    [Fact]
    public async Task Codex_is_refreshed_twice_and_never_after_fifty_minutes()
    {
        _codex.Add(Start);
        await RunUntil(4 * 60);
        Assert.Equal([25, 50], Minutes(_codex));
    }

    [Fact]
    public async Task The_second_codex_refresh_still_runs_when_sweeps_are_a_little_late()
    {
        _codex.Add(Start);
        await SweepAt(25.2);
        await SweepAt(50.1);
        await SweepAt(50.4);
        Assert.Equal(2, _codex.Refreshes.Count);
    }

    [Fact]
    public async Task A_real_request_starts_the_clock_again()
    {
        _claude.Add(Start);
        await SweepAt(57);
        _claude.Request("s1", Start.AddMinutes(70));
        // Three hours from the last real request, not from the first.
        await RunUntil(6 * 60, from: 70);
        Assert.Equal([57, 127, 184, 241], Minutes(_claude));
    }

    [Theory]
    [InlineData(59.6)] // too little life left to arrive in time
    [InlineData(61)]
    [InlineData(170)]
    public async Task An_expired_cache_is_never_refreshed(double minutes)
    {
        _claude.Add(Start);
        await SweepAt(minutes);
        Assert.Empty(_claude.Refreshes);
    }

    [Fact]
    public async Task Only_from_the_second_user_turn_on()
    {
        var session = _claude.Add(Start, turns: 1);
        await SweepAt(57);
        Assert.Empty(_claude.Refreshes);
        _claude.Set(session with { UserTurns = 2 });
        await SweepAt(57.25);
        Assert.Single(_claude.Refreshes);
    }

    [Theory]
    [InlineData(SessionStatus.Idle, null, true)]
    [InlineData(SessionStatus.Stopped, SessionStopReasons.IdleTimeout, true)] // parked: the fork needs no process of the session's
    [InlineData(SessionStatus.Stopped, SessionStopReasons.MaintenanceRestart, true)]
    [InlineData(SessionStatus.Stopped, SessionStopReasons.OrphanedOnRestart, true)]
    [InlineData(SessionStatus.Stopped, SessionStopReasons.UserStopped, false)] // also how an archived discussion arrives
    [InlineData(SessionStatus.Stopped, SessionStopReasons.NativeMcpPolicyChanged, false)]
    [InlineData(SessionStatus.Stopped, SessionStopReasons.MemoryLimit, false)]
    [InlineData(SessionStatus.Stopped, null, false)]
    [InlineData(SessionStatus.Active, null, false)]
    [InlineData(SessionStatus.Starting, null, false)]
    [InlineData(SessionStatus.Error, null, false)]
    public async Task Only_a_resting_session_that_goes_on_with_the_next_message(SessionStatus status, string? reason, bool refreshed)
    {
        _claude.Set(_claude.Add(Start) with { Status = status, StopReason = reason });
        await SweepAt(58);
        Assert.Equal(refreshed ? 1 : 0, _claude.Refreshes.Count);
    }

    [Fact]
    public async Task Not_while_input_is_queued_or_delivery_is_paused()
    {
        _claude.Add(Start);
        _sessions.IsDeliveryPaused = true;
        await SweepAt(57);
        _sessions.IsDeliveryPaused = false;
        _sessions.Claimed = true;
        await SweepAt(57.25);
        Assert.Empty(_claude.Refreshes);

        _sessions.Claimed = false;
        await SweepAt(57.5); // Looked at again half a minute later, not on every sweep.
        Assert.Empty(_claude.Refreshes);
        await SweepAt(57.75);
        Assert.Single(_claude.Refreshes);
    }

    [Fact]
    public async Task Not_without_the_sessions_authority_nor_for_a_thread_the_session_no_longer_runs_on()
    {
        _claude.Add(Start);
        _sessions.Authority = null;
        await SweepAt(57);
        _sessions.Authority = KeepWarmFakes.Sessions.Default;
        _sessions.Logical = _ => null;
        await SweepAt(58);
        Assert.Empty(_claude.Refreshes);
        Assert.Empty(_jobs.Created);
    }

    [Fact]
    public async Task The_refresh_runs_with_the_sessions_token_which_is_never_logged()
    {
        _claude.Add(Start);
        await SweepAt(57);
        Assert.Equal("secret-token", _claude.TokenSeen);
        Assert.DoesNotContain(_log, line => line.Contains("secret-token"));
        Assert.DoesNotContain("secret-token", KeepWarmFakes.Sessions.Default.ToString());
    }

    // --- the switch ---

    [Fact]
    public async Task Off_starts_nothing_and_on_again_applies_at_once()
    {
        _claude.Add(Start);
        _claude.KeepConversationsWarm = false;
        await SweepAt(57);
        Assert.Empty(_claude.Refreshes);
        _claude.KeepConversationsWarm = true;
        await SweepAt(57.25);
        Assert.Single(_claude.Refreshes);
    }

    [Fact]
    public async Task Switched_off_between_scheduling_and_launch_launches_nothing()
    {
        _claude.Add(Start);
        _claude.BeforeConfirm = () => _claude.KeepConversationsWarm = false;
        await SweepAt(57);
        Assert.Empty(_claude.Refreshes);
        Assert.Empty(_jobs.Created);
        Assert.Null(_store.ForSession("s1"));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void The_setting_is_on_unless_it_says_false(object? value, bool on)
    {
        var config = new ProviderConfig { Type = "test", Extra = value is null ? null : new() { [PromptCacheKeepWarmSettings.SettingKey] = value } };
        Assert.Equal(on, PromptCacheKeepWarmSettings.IsEnabled(config));
    }

    // --- races ---

    [Fact]
    public async Task A_message_that_came_before_the_launch_wins()
    {
        var session = _claude.Add(Start);
        _claude.BeforeConfirm = () => _claude.Set(session with { Status = SessionStatus.Active });
        await SweepAt(57);
        _claude.Set(session);
        _claude.BeforeConfirm = () => _sessions.Claimed = true;
        await SweepAt(58);
        Assert.Empty(_claude.Refreshes);
    }

    [Fact]
    public async Task A_real_turn_during_a_refresh_is_the_new_start_and_the_refresh_counts_for_the_old_one()
    {
        _claude.Add(Start);
        var answer = new TaskCompletionSource();
        _claude.Hold = answer.Task;
        _now = Start.AddMinutes(57);
        _coordinator.Sweep();
        await _claude.Launched.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _now = Start.AddMinutes(57.25);
        _claude.Request("s1", _now);
        answer.SetResult();
        await _coordinator.SettleAsync();

        Assert.Equal(1, _store.ForSession("s1")!.Refreshes);
        Assert.Equal(0, _store.ForSession("s1")!.RewritesAvoided); // The cache was still alive on its own.
        await RunUntil(115, from: 57.5);
        Assert.Equal([57, 114.25], Minutes(_claude));
    }

    [Fact]
    public async Task At_most_two_at_once_the_cache_that_ends_first_going_first()
    {
        for (var i = 0; i < 5; i++) _claude.Add(Start.AddSeconds(-i), $"s{i}");
        var answer = new TaskCompletionSource();
        _claude.Hold = answer.Task;
        _now = Start.AddMinutes(57);
        _coordinator.Sweep();
        _coordinator.Sweep();
        await WaitFor(() => _claude.LaunchedIds.Length == 2);
        Assert.Equal(["s3", "s4"], _claude.LaunchedIds.Order());
        // Each one that ends lets the next one start, without waiting for a sweep.
        answer.SetResult();
        await _coordinator.SettleAsync();
                Assert.Equal(["s0", "s1", "s2", "s3", "s4"], _claude.LaunchedIds.Order());
    }

    // --- restart ---

    [Fact]
    public async Task Due_times_survive_a_restart_without_repeating_a_refresh()
    {
        _claude.Add(Start);
        await SweepAt(57);
        Boot();
        await RunUntil(115, from: 57.25);
        Assert.Equal([57, 114], Minutes(_claude));
        Assert.Equal(2, _store.ForSession("s1")!.Refreshes);
    }

    [Fact]
    public async Task A_refresh_cut_by_a_crash_is_not_repeated()
    {
        _claude.Add(Start);
        _store.Begin(new(0, "claude-code", "s1", "s1", "claude-opus-5-6", Start, Start.AddMinutes(57),
            TimeSpan.FromHours(1), CacheRefreshOutcomes.Started));
        Boot();
        await SweepAt(58);
        Assert.Empty(_claude.Refreshes);
        Assert.Equal(CacheRefreshOutcomes.Failed, Assert.Single(_store.Since("claude-code", "s1", Start)).Outcome);
    }

    [Fact]
    public async Task A_refresh_ended_by_our_own_shutdown_leaves_nothing_behind()
    {
        _codex.Add(Start);
        using var stop = new CancellationTokenSource();
        _codex.Hold = Task.Delay(Timeout.Infinite, stop.Token);
        _now = Start.AddMinutes(25);
        _coordinator.Sweep(stop.Token);
        await _codex.Launched.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var ending = _coordinator.SettleAsync();
        stop.Cancel();
        await ending;
        Assert.Null(_store.ForSession("s1"));
        Assert.Empty(_store.Since("codex", "s1", Start));
    }

    // --- a refresh that did not work ---

    [Theory]
    [InlineData(PromptCacheRefreshOutcome.Completed, 1_000L, CacheRefreshOutcomes.Cold)]
    [InlineData(PromptCacheRefreshOutcome.ShorterLifetime, 99_000L, CacheRefreshOutcomes.ShorterLifetime)]
    [InlineData(PromptCacheRefreshOutcome.Failed, null, CacheRefreshOutcomes.Failed)]
    public async Task Anything_but_a_warm_refresh_stops_the_session_until_a_real_request(
        PromptCacheRefreshOutcome outcome, long? cached, string recorded)
    {
        _claude.Add(Start);
        _claude.Answer = () => cached is null ? new(outcome, Error: "no")
            : new(outcome, "claude-opus-5-6", 100_000, cached, 100_000 - cached, 4, StartupTokens: 0);
        await RunUntil(4 * 60);
        Assert.Single(_claude.Refreshes);
        Assert.Equal(recorded, Assert.Single(_store.Since("claude-code", "s1", Start)).Outcome);
        Assert.Equal(0, _store.ForSession("s1")!.Refreshes);
        Assert.Null(_store.ForSession("s1")!.LastRefreshedAt);

        _claude.Answer = _claude.Warm;
        _claude.Request("s1", Start.AddHours(5));
        await SweepAt(5 * 60 + 57);
        Assert.Equal(2, _claude.Refreshes.Count);
    }

    [Fact]
    public async Task A_usage_limit_pauses_the_whole_provider_until_it_resets_and_no_other()
    {
        _claude.Add(Start);
        _claude.Add(Start.AddMinutes(10), "s2");
        _claude.Add(Start.AddMinutes(130), "s3");
        _codex.Add(Start.AddMinutes(42), "c1");
        _claude.Answer = () => new(PromptCacheRefreshOutcome.UsageLimited, Error: "You've hit your limit", RetryAfter: Start.AddMinutes(180));
        await SweepAt(57);
        _claude.Answer = _claude.Warm;
        await SweepAt(67);
        Assert.Equal(["s1"], _claude.LaunchedIds);
        Assert.Equal(["c1"], _codex.LaunchedIds);
        await SweepAt(187);
        Assert.Equal(["s1", "s3"], _claude.LaunchedIds);
    }

    [Fact]
    public async Task Three_misses_in_a_row_pause_the_provider_for_an_hour()
    {
        for (var i = 0; i < 6; i++) _claude.Add(Start.AddMinutes(i), $"s{i}");
        _claude.Add(Start.AddMinutes(65), "later");
        _claude.Answer = () => new(PromptCacheRefreshOutcome.Failed, Error: "broken");
        await RunUntil(70, from: 57);
        Assert.Equal(["s0", "s1", "s2"], _claude.LaunchedIds);
        _claude.Answer = _claude.Warm;
        await SweepAt(122);
        Assert.Equal("later", _claude.LaunchedIds[^1]);
    }

    [Fact]
    public void A_refresh_is_measured_against_the_conversation_not_its_own_words()
    {
        // Measured on Codex: the read-only sandbox adds 2,573 tokens to a conversation of 15,420.
        var small = new PromptCacheRefresh(PromptCacheRefreshOutcome.Completed, "gpt-6.2-sol", 17_990, 15_417, 2_573, 5, StartupTokens: 11_520);
        Assert.Equal(CacheRefreshOutcomes.Refreshed, CacheKeepWarmCoordinator.Outcome(small, 15_420));
        // Only the start that every session shares was still there.
        var cold = small with { InputTokens = 200_000, CachedTokens = 11_520, WrittenTokens = 188_480 };
        Assert.Equal(CacheRefreshOutcomes.Cold, CacheKeepWarmCoordinator.Outcome(cold, 197_000));
        Assert.Equal(CacheRefreshOutcomes.Cold, CacheKeepWarmCoordinator.Outcome(cold, null));
    }

    // --- money ---

    [Fact]
    public async Task A_refresh_is_a_job_of_its_own_with_its_cost_and_one_log_line()
    {
        var parent = _jobs.CreateJob(new("ai-session", "Claude Code", "{}", KeepWarmFakes.Sessions.Default.Provenance));
        _claude.Set(_claude.Add(Start) with { JobId = parent.Id });
        await SweepAt(57);

        var (id, submission) = _jobs.Created[^1];
        Assert.Equal(parent.Id.ToString(), submission.Provenance.Trace.ParentJobId);
        Assert.Contains("cache-keep-warm", submission.InputJson);
        Assert.Equal("Claude Code", submission.ProviderName);
        Assert.Equal(JobCauses.App, submission.Provenance.Cause);
        Assert.False(submission.Confidential);
        Assert.Equal(ClaudeRefreshUsd, _jobs.Costs[id]!.Value, 9);
        Assert.False(_jobs.Costs.ContainsKey(parent.Id));
        Assert.Contains("session s1: refreshed, cached tokens read 99400, tokens written 600, cost $0.0248", Assert.Single(_log));
        Assert.Equal(["claude-code/s1"], _changed);
    }

    [Fact]
    public async Task An_avoided_rewrite_saves_the_write_less_the_read_beyond_the_shared_start()
    {
        _claude.Add(Start);
        await SweepAt(57);
        _claude.Request("s1", Start.AddMinutes(100), cached: 120_000);

        var keepWarm = _store.ForSession("s1")!;
        // Capped at what the refresh read (99,400), less the start every session shares (20,000).
        Assert.Equal(79_400, keepWarm.TokensSaved);
        Assert.Equal(1, keepWarm.RewritesAvoided);
        Assert.Equal(79_400 * (4 * 2 - 0.2) / 1e6, keepWarm.GrossSavedUsd!.Value, 9);
        Assert.Equal(ClaudeRefreshUsd, keepWarm.RefreshCostUsd!.Value, 9);
        Assert.Equal(keepWarm.GrossSavedUsd - keepWarm.RefreshCostUsd, keepWarm.NetSavedUsd);
        Assert.Equal(Start.AddMinutes(57), keepWarm.LastRefreshedAt);
        Assert.Equal(Start.AddMinutes(117), keepWarm.WarmUntil);

        Boot();
        Assert.Equal(keepWarm, _store.ForSession("s1"));
    }

    [Theory]
    [InlineData(28, 0)] // inside the lifetime: nothing was saved
    [InlineData(40, 0.34)]
    [InlineData(55, 0.60)]
    [InlineData(75, 0.62)]
    [InlineData(100, 0.75)]
    public async Task Codex_money_counts_only_the_chance_that_the_cache_would_have_been_lost(double minutes, double chance)
    {
        _codex.Add(Start);
        await SweepAt(25);
        _codex.Request("s1", Start.AddMinutes(minutes), cached: 99_000);

        var keepWarm = _store.ForSession("s1")!;
        Assert.Equal(chance == 0 ? 0 : 1, keepWarm.RewritesAvoided);
        Assert.Equal(chance == 0 ? 0 : 79_000, keepWarm.TokensSaved);
        Assert.Equal(79_000 * (2 * 1.25 - 0.1) / 1e6 * chance, keepWarm.GrossSavedUsd!.Value, 9);
        // 99,400 read, 600 written at 1.25 times the input price, 4 out.
        Assert.Equal((99_400 * 0.1 + 600 * 2 * 1.25 + 4 * 10) / 1e6, keepWarm.RefreshCostUsd!.Value, 9);
    }

    [Fact]
    public async Task Nothing_is_saved_when_the_request_read_only_the_shared_start_or_no_refresh_kept_the_cache()
    {
        _claude.Add(Start);
        await SweepAt(57);
        _claude.Request("s1", Start.AddMinutes(100), cached: 20_000);
        Assert.Equal(0, _store.ForSession("s1")!.RewritesAvoided);

        _claude.Add(Start, "s2");
        _claude.Request("s2", Start.AddMinutes(100), cached: 90_000);
        Assert.Null(_store.ForSession("s2"));
    }

    [Fact]
    public async Task A_number_that_cannot_be_known_is_null_and_the_tokens_stay()
    {
        _prices.Clear();
        _codex.Add(Start);
        await SweepAt(25);
        _codex.Request("s1", Start.AddMinutes(40), cached: 99_000);

        var keepWarm = _store.ForSession("s1")!;
        Assert.Equal((1, 1, 79_000L), (keepWarm.Refreshes, keepWarm.RewritesAvoided, keepWarm.TokensSaved));
        Assert.Null(keepWarm.RefreshCostUsd);
        Assert.Null(keepWarm.GrossSavedUsd);
        Assert.Null(keepWarm.NetSavedUsd);
        Assert.Null(_coordinator.Usage("codex")!.NetSavedUsd);
        Assert.Contains("cost unknown", Assert.Single(_log));
    }

    [Fact]
    public async Task A_cost_booked_with_the_sessions_earlier_spend_is_corrected_once_prices_are_known()
    {
        _claude.Add(Start);
        // 153,301 read, 121 written, 4 out: three cents, booked as the CLI's $2.47.
        _claude.Answer = () => new(PromptCacheRefreshOutcome.Completed, "claude-opus-5-6", 153_422, 153_301, 121, 4, 2.4683722, StartupTokens: 0);
        _codex.Add(Start, "c1");
        _codex.Answer = () => _codex.Warm() with { CostUsd = 0.5 };
        var prices = _prices.ToArray();
        void PricesLoad() { foreach (var (model, price) in prices) _prices[model] = price; }
        _prices.Clear();
        await SweepAt(25);
        await SweepAt(57);
        Assert.Equal(2.4683722, _store.ForSession("s1")!.RefreshCostUsd);
        var codex = _store.ForSession("c1");
        Assert.Equal(0.5, codex!.RefreshCostUsd);
        PricesLoad();
        _claude.Request("s1", Start.AddMinutes(100), cached: 153_000);

        _prices.Clear();
        Boot();
        await SweepAt(101);
        Assert.Equal(2.4683722, _store.ForSession("s1")!.RefreshCostUsd);

        PricesLoad();
        await SweepAt(101.25);
        var corrected = _store.ForSession("s1")!;
        Assert.Equal(0.0317, corrected.RefreshCostUsd!.Value, 4);
        Assert.Equal(corrected.GrossSavedUsd - corrected.RefreshCostUsd, corrected.NetSavedUsd);
        Assert.Equal((1, 1), (corrected.Refreshes, corrected.RewritesAvoided));
        Assert.Equal(0.0317, _coordinator.Usage("claude-code")!.RefreshCostUsd!.Value, 4);
        Assert.Equal(codex, _store.ForSession("c1"));
        Assert.Equal(1, _log.Count(line => line.Contains("Corrected the cost of 1 earlier refresh")));

        await SweepAt(101.5);
        Boot();
        Assert.Equal(corrected, _store.ForSession("s1"));
        Assert.Equal(1, _log.Count(line => line.Contains("Corrected")));
    }

    [Fact]
    public async Task Cold_refreshes_count_in_the_cost()
    {
        _claude.Add(Start);
        _claude.Answer = () => new(PromptCacheRefreshOutcome.Completed, "claude-opus-5-6", 100_000, 0, 100_000, 4, StartupTokens: 0);
        await SweepAt(57);
        var keepWarm = _store.ForSession("s1")!;
        Assert.Equal(0, keepWarm.Refreshes);
        Assert.Equal((100_000 * 4 * 2 + 4 * 20) / 1e6, keepWarm.RefreshCostUsd!.Value, 9);
        Assert.Equal(-keepWarm.RefreshCostUsd, keepWarm.NetSavedUsd);
    }

    [Fact]
    public async Task Provider_usage_covers_the_last_seven_days_of_that_provider()
    {
        _claude.Add(Start);
        await SweepAt(57);
        _codex.Add(Start.AddDays(6), "c1");
        await SweepAt(6 * 24 * 60 + 25);

        var usage = _coordinator.Usage("claude-code")!;
        Assert.Equal((true, 7, 1), (usage.Enabled, usage.Days, usage.Refreshes));
        Assert.Equal(ClaudeRefreshUsd, usage.RefreshCostUsd!.Value, 9);
        Assert.Equal(1, _coordinator.Usage("codex")!.Refreshes);
        Assert.Null(_coordinator.Usage("antigravity"));

        _claude.KeepConversationsWarm = false;
        _now = Start.AddDays(8);
        usage = _coordinator.Usage("claude-code")!;
        Assert.Equal((false, 0, 0d, 0d), (usage.Enabled, usage.Refreshes, usage.RefreshCostUsd, usage.NetSavedUsd));
        // The session keeps its whole history.
        Assert.Equal(1, _store.ForSession("s1")!.Refreshes);
    }

    // --- the next refresh ---

    /// <summary>What a client reads, or null when it reads no keep-warm at all.</summary>
    private PromptCacheKeepWarm? Read(string id = "s1", SessionStatus status = SessionStatus.Idle, KeepWarmFakes.Provider? of = null)
    {
        var provider = of ?? _claude;
        return _coordinator.Apply(Session(id, status, provider.ProviderId, provider.GetKeepWarmCandidate(id)!.LastRequestAt)).PromptCache!.KeepWarm;
    }

    private static UnifiedSessionInfo Session(string id, SessionStatus status, string provider, DateTimeOffset requestAt) => new()
    {
        Id = id, Provider = provider, ProjectName = "p", ProjectPath = ".", Status = status,
        PromptCache = new(new(10, 5), LastRequestAt: requestAt, TtlSeconds: 3600),
    };

    [Fact]
    public async Task A_planned_refresh_shows_before_the_first_one_with_zero_counts_and_moves_with_each()
    {
        _claude.Add(Start);
        Assert.Equal(new PromptCacheKeepWarm(null, null, Start.AddMinutes(57), 0, 0, 0, 0, 0, 0), Read());
        await SweepAt(57);
        Assert.Equal(Start.AddMinutes(114), Read()!.NextRefreshAt);
        await SweepAt(114);
        await SweepAt(171);
        // The limit: three hours after the last real request.
        Assert.Equal((3, (DateTimeOffset?)null, Start.AddMinutes(231)), (Read()!.Refreshes, Read()!.NextRefreshAt, Read()!.WarmUntil));

        _codex.Add(_now, "c1");
        Assert.Equal(_now.AddMinutes(25), Read("c1", of: _codex)!.NextRefreshAt);
    }

    [Fact]
    public async Task No_refresh_is_planned_while_none_will_come()
    {
        var session = _claude.Add(Start);
        _claude.KeepConversationsWarm = false;
        Assert.Null(Read());
        _claude.KeepConversationsWarm = true;
        _claude.Set(session with { Status = SessionStatus.Active });
        Assert.Null(Read(status: SessionStatus.Active));
        _claude.Set(session with { UserTurns = 1 });
        Assert.Null(Read());
        _claude.Set(session);
        _now = Start.AddMinutes(59.75); // Too late for this one.
        Assert.Null(Read());

        _claude.Add(_now, "cold");
        _claude.Answer = () => new(PromptCacheRefreshOutcome.Completed, "claude-opus-5-6", 100_000, 0, 100_000, 4, StartupTokens: 0);
        await SweepAt(59.75 + 57);
        Assert.Null(Read("cold")!.NextRefreshAt);
    }

    [Fact]
    public async Task A_paused_provider_plans_only_what_comes_after_the_pause()
    {
        _claude.Add(Start);
        _claude.Add(Start.AddMinutes(10), "during");
        _claude.Add(Start.AddMinutes(41), "end");
        _claude.Add(Start.AddMinutes(50), "after");
        _claude.Answer = () => new(PromptCacheRefreshOutcome.UsageLimited, Error: "limit", RetryAfter: Start.AddMinutes(100));
        await SweepAt(57);
        Assert.Null(Read("during"));
        Assert.Equal(Start.AddMinutes(100), Read("end")!.NextRefreshAt);
        Assert.Equal(Start.AddMinutes(107), Read("after")!.NextRefreshAt);
    }

    [Fact]
    public async Task Clients_hear_after_every_refresh_and_when_a_plan_appears_or_goes()
    {
        async Task<int> Heard(Func<Task> what)
        {
            var before = _changed.Count;
            await what();
            return _changed.Count - before;
        }

        _claude.Add(Start);
        Assert.Equal(0, await Heard(() => SweepAt(1)));
        Assert.Equal(0, await Heard(() => SweepAt(2)));

        _claude.KeepConversationsWarm = false;
        Assert.Equal(1, await Heard(() => SweepAt(3)));
        Assert.Equal(0, await Heard(() => SweepAt(4)));
        _claude.KeepConversationsWarm = true;
        Assert.Equal(1, await Heard(() => SweepAt(5)));

        Assert.Equal(1, await Heard(() => SweepAt(57)));
        Assert.Equal(1, await Heard(() => SweepAt(114)));
        // The last one inside the limit: one event says both that it ran and that no other will come.
        Assert.Equal(1, await Heard(() => SweepAt(171)));

        // Archived: it is no candidate any more.
        _claude.Request("s1", Start.AddMinutes(172));
        Assert.Equal(1, await Heard(() => SweepAt(173)));
        _claude.Remove("s1");
        Assert.Equal(1, await Heard(() => SweepAt(174)));
        Assert.Equal(0, await Heard(() => SweepAt(175)));
    }

    [Fact]
    public async Task An_event_that_already_told_clients_is_not_sent_twice()
    {
        var session = _claude.Add(Start);
        await SweepAt(1);
        // The provider's own event at the start of a turn, and at its end.
        _claude.Set(session with { Status = SessionStatus.Active });
        _coordinator.Apply(Session("s1", SessionStatus.Active, "claude-code", Start), announced: true);
        await SweepAt(1.25);
        _claude.Set(session);
        _coordinator.Apply(Session("s1", SessionStatus.Idle, "claude-code", Start), announced: true);
        await SweepAt(1.5);
        Assert.Empty(_changed);
    }

    // --- contract ---

    [Fact]
    public async Task A_session_and_its_provider_carry_the_contract_and_the_last_real_request_does_not_move()
    {
        var session = _claude.Add(Start);
        _claude.Set(session with { UserTurns = 1 });
        var untouched = Json(_coordinator.Apply(Session("s1", SessionStatus.Idle, "claude-code", Start)).PromptCache);
        Assert.Equal(JsonValueKind.Null, untouched.GetProperty("keepWarm").ValueKind);
        Assert.Equal(JsonValueKind.Null, untouched.GetProperty("guaranteedSeconds").ValueKind);

        _claude.Set(session);
        await SweepAt(57);
        var cache = Json(_coordinator.Apply(Session("s1", SessionStatus.Idle, "claude-code", Start)).PromptCache);
        Assert.Equal(Start, cache.GetProperty("lastRequestAt").GetDateTimeOffset());
        Assert.Equal(["lastRefreshedAt", "warmUntil", "nextRefreshAt", "refreshes", "refreshCostUsd", "rewritesAvoided", "tokensSaved", "grossSavedUsd", "netSavedUsd"],
            Names(cache.GetProperty("keepWarm")));
        Assert.Equal(Start.AddMinutes(117), cache.GetProperty("keepWarm").GetProperty("warmUntil").GetDateTimeOffset());

        var usage = Json(new ProviderUsageSnapshot("claude-code", "Claude", null, Start, []) { KeepWarm = _coordinator.Usage("claude-code") });
        Assert.Equal(["enabled", "days", "refreshes", "refreshCostUsd", "rewritesAvoided", "tokensSaved", "grossSavedUsd", "netSavedUsd"],
            Names(usage.GetProperty("keepWarm")));
        Assert.Equal(JsonValueKind.Null, Json(new ProviderUsageSnapshot("x", "X", null, Start, [])).GetProperty("keepWarm").ValueKind);
    }

    private static IEnumerable<string> Names(JsonElement value) => value.EnumerateObject().Select(member => member.Name);

    private static JsonElement Json(object? value)
        => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            // As the HTTP API writes: nulls are left out unless the contract keeps them.
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
