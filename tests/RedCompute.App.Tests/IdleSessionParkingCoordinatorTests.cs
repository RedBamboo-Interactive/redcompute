using System.Reflection;
using Microsoft.Data.Sqlite;
using RedBamboo.AppHost.WebSockets;
using RedCompute.App.Services;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class IdleSessionParkingCoordinatorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "redcompute-idle-parking", Guid.NewGuid().ToString("N"));
    private readonly RedComputeConfig _config = new();
    private readonly InputAttachmentStore _attachments;
    private readonly SessionInputQueueStore _store;
    private readonly SessionInputQueueService _queue;
    private readonly ParkingProvider _runtime;
    private readonly CapabilityRegistry _registry;
    private readonly IdleSessionParkingCoordinator _coordinator;
    private DateTimeOffset _now;
    private Func<bool> _keepResident = () => false;
    private static readonly Guid DelegateJob = Guid.Parse("6d0c4e1b-5f43-4d8e-9b8a-0b2a7c6f1d11");
    private Func<IReadOnlyCollection<Guid>> _supervisedJobs = () => [];

    public IdleSessionParkingCoordinatorTests()
    {
        Directory.CreateDirectory(_root);
        _attachments = new(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db"));
        _store = new(_config, _attachments);
        var provider = DispatchProxy.Create<ITestProvider, ParkingProvider>();
        _runtime = (ParkingProvider)(object)provider;
        var registry = _registry = new CapabilityRegistry();
        registry.Register("ai-session",
            new CapabilityDefinition { Slug = "ai-session", DisplayName = "Test" },
            new CapabilityConfig(),
            new Dictionary<string, IBackendProvider> { ["test"] = provider }, "test");
        _queue = new(_store, _attachments, registry, null!, new WebSocketBroadcaster(), (_, _) => { });
        _coordinator = new(registry, _queue, TimeSpan.FromHours(1), (_, _) => { }, utcNow: () => _now,
            keepResident: _ => _keepResident(),
            supervisedJobs: id => id == "session" ? _supervisedJobs() : []);
    }

    [Fact]
    public async Task Parks_only_after_one_continuous_eligible_hour()
    {
        var start = DateTimeOffset.Parse("2026-10-23T17:00:00Z");
        await _coordinator.SweepAsync(start);
        await _coordinator.SweepAsync(start.AddMinutes(59));
        Assert.Equal(0, _runtime.Parks);

        await _coordinator.SweepAsync(start.AddHours(1));
        Assert.Equal(1, _runtime.Parks);
        Assert.Equal(SessionStatus.Stopped, _runtime.Info.Status);
        Assert.Equal(SessionStopReasons.IdleTimeout, _runtime.Info.StopReason);
    }

    [Fact]
    public async Task Settled_fires_once_per_eligible_period_after_the_settle_window()
    {
        var settled = new List<string>();
        _coordinator.Settled += (_, id) => settled.Add(id);
        var start = DateTimeOffset.Parse("2026-10-24T13:00:00Z");
        _now = start;
        _runtime.Emit("session.updated");

        await _coordinator.SweepAsync(start.AddSeconds(9));
        Assert.Empty(settled);
        await _coordinator.SweepAsync(start.AddSeconds(10));
        await _coordinator.SweepAsync(start.AddSeconds(70));
        Assert.Equal(["session"], settled);

        // Working again ends the period; the next quiet period settles again, once.
        _runtime.Info.Status = SessionStatus.Active; _runtime.Emit("session.updated");
        _runtime.Info.Status = SessionStatus.Idle; _now = start.AddSeconds(100); _runtime.Emit("session.updated");
        await _coordinator.SweepAsync(start.AddSeconds(105));
        Assert.Single(settled);
        await _coordinator.SweepAsync(start.AddSeconds(111));
        Assert.Equal(["session", "session"], settled);
        Assert.Equal(0, _runtime.Parks);
    }

    // 2026-12-19: a background `gpu_lock.py --wait` behind a dead holder never ended, so the session
    // never settled and nobody heard anything for 90 minutes.
    [Fact]
    public async Task Background_work_silent_for_twenty_minutes_is_reported_stalled_once_per_stretch()
    {
        DateTimeOffset? activity = null;
        var (coordinator, stalled) = StallCoordinator(() => activity);
        var start = DateTimeOffset.Parse("2026-12-19T15:17:00Z");
        _now = start;
        _runtime.Info.BackgroundTasks = [Running("b1")];
        _runtime.Emit("session.updated");

        await coordinator.SweepAsync(start.AddMinutes(19).AddSeconds(59));
        Assert.Empty(stalled);
        await coordinator.SweepAsync(start.AddMinutes(20));
        Assert.Equal([("session", start)], stalled);
        // Not twice in one stretch, however long it lasts.
        await coordinator.SweepAsync(start.AddMinutes(21));
        await coordinator.SweepAsync(start.AddMinutes(90));
        Assert.Single(stalled);
        Assert.Equal(0, _runtime.Parks);
        Assert.Equal(SessionStatus.Idle, _runtime.Info.Status);

        // A turn runs (Laurent typed) and ends with the wait still running: a new stretch, reported in turn.
        _now = start.AddMinutes(93);
        _runtime.Info.Status = SessionStatus.Active; _runtime.Emit("session.updated");
        _runtime.Info.Status = SessionStatus.Idle; _runtime.Emit("session.updated");
        await coordinator.SweepAsync(start.AddMinutes(94));
        await coordinator.SweepAsync(start.AddMinutes(112));
        Assert.Single(stalled);
        await coordinator.SweepAsync(start.AddMinutes(113));
        Assert.Equal(2, stalled.Count);
        Assert.Equal(start.AddMinutes(93), stalled[1].QuietSince);
    }

    [Fact]
    public async Task Background_work_that_keeps_producing_output_is_never_reported_stalled()
    {
        DateTimeOffset? activity = null;
        var (coordinator, stalled) = StallCoordinator(() => activity);
        var start = DateTimeOffset.Parse("2026-12-19T15:17:00Z");
        _now = start;
        _runtime.Info.BackgroundTasks = [Running("b1")];
        _runtime.Emit("session.updated");

        // A subagent or a monitored log moves the transcript every ten minutes for two hours.
        for (var minute = 10; minute <= 120; minute += 10)
        {
            activity = start.AddMinutes(minute);
            await coordinator.SweepAsync(start.AddMinutes(minute + 9));
        }
        Assert.Empty(stalled);
        // It falls silent: twenty minutes after its last output, and only then, it is reported.
        await coordinator.SweepAsync(start.AddMinutes(139));
        Assert.Empty(stalled);
        await coordinator.SweepAsync(start.AddMinutes(140));
        Assert.Equal([("session", start.AddMinutes(120))], stalled);
    }

    [Fact]
    public async Task Only_an_idle_session_with_live_background_work_can_stall()
    {
        var (coordinator, stalled) = StallCoordinator(() => null);
        var start = DateTimeOffset.Parse("2026-12-19T15:17:00Z");
        _now = start;
        // Every task ended: that is the settled signal's case, never a stall.
        _runtime.Info.BackgroundTasks = [new BackgroundTaskInfo { TaskId = "b1", Kind = "shell", Status = "completed" }];
        _runtime.Emit("session.updated");
        await coordinator.SweepAsync(start.AddHours(2));
        // A long turn with the work running is working, not stalled.
        _runtime.Info.BackgroundTasks = [Running("b1")];
        _runtime.Info.Status = SessionStatus.Active; _runtime.Emit("session.updated");
        await coordinator.SweepAsync(start.AddHours(3));
        await coordinator.SweepAsync(start.AddHours(4));
        Assert.Empty(stalled);
    }

    private (IdleSessionParkingCoordinator, List<(string SessionId, DateTimeOffset QuietSince)>) StallCoordinator(
        Func<DateTimeOffset?> activity)
    {
        var coordinator = new IdleSessionParkingCoordinator(_registry, _queue, TimeSpan.FromHours(10), (_, _) => { },
            utcNow: () => _now, lastActivity: id => id == "session" ? activity() : null);
        var stalled = new List<(string, DateTimeOffset)>();
        coordinator.BackgroundStalled += (_, id, since) => stalled.Add((id, since));
        return (coordinator, stalled);
    }

    private static BackgroundTaskInfo Running(string id) => new() { TaskId = id, Kind = "shell", Status = "running" };

    [Fact]
    public async Task Running_background_work_or_queued_input_keeps_a_session_unsettled()
    {
        var settled = new List<string>();
        _coordinator.Settled += (_, id) => settled.Add(id);
        var start = DateTimeOffset.Parse("2026-10-24T13:00:00Z");
        _now = start;
        _runtime.Info.BackgroundTasks = [new BackgroundTaskInfo { TaskId = "b1", Kind = "shell", Status = "running" }];
        _runtime.Emit("session.updated");
        await _coordinator.SweepAsync(start.AddMinutes(5));
        Assert.Empty(settled);

        _runtime.Info.BackgroundTasks = [new BackgroundTaskInfo { TaskId = "b1", Kind = "shell", Status = "completed" }];
        await _store.EnqueueAsync(Submission());
        await _coordinator.SweepAsync(start.AddMinutes(6));
        await _coordinator.SweepAsync(start.AddMinutes(7));
        Assert.Empty(settled);
    }

    [Fact]
    public async Task Parking_disabled_still_signals_settled_and_never_parks()
    {
        var registry = new CapabilityRegistry();
        registry.Register("ai-session", new CapabilityDefinition { Slug = "ai-session", DisplayName = "Test" },
            new CapabilityConfig(), new Dictionary<string, IBackendProvider> { ["test"] = (IBackendProvider)(object)_runtime }, "test");
        var coordinator = new IdleSessionParkingCoordinator(registry, _queue, Timeout.InfiniteTimeSpan, (_, _) => { }, utcNow: () => _now);
        var settled = 0;
        coordinator.Settled += (_, _) => settled++;
        var start = DateTimeOffset.Parse("2026-10-24T13:00:00Z");
        await coordinator.SweepAsync(start);
        await coordinator.SweepAsync(start.AddHours(5));
        Assert.Equal(1, settled);
        Assert.Equal(0, _runtime.Parks);
    }

    [Fact]
    public async Task Queue_and_background_work_each_reset_the_eligibility_clock()
    {
        var start = DateTimeOffset.Parse("2026-10-23T17:00:00Z");
        await _coordinator.SweepAsync(start);
        var queued = (await _store.EnqueueAsync(Submission())).Item;
        await _coordinator.SweepAsync(start.AddHours(2));
        Assert.Equal(0, _runtime.Parks);

        await _store.CancelAsync("session", queued.Id, "owner");
        await _coordinator.SweepAsync(start.AddHours(2).AddMinutes(1));
        _runtime.Info.BackgroundTasks = [new BackgroundTaskInfo
        {
            TaskId = "task", Kind = BackgroundTaskKinds.Agent,
            Status = BackgroundTaskStatuses.Running, StartedAt = start,
        }];
        await _coordinator.SweepAsync(start.AddHours(4));
        Assert.Equal(0, _runtime.Parks);

        _runtime.Info.BackgroundTasks = [];
        await _coordinator.SweepAsync(start.AddHours(4).AddMinutes(1));
        await _coordinator.SweepAsync(start.AddHours(5));
        Assert.Equal(0, _runtime.Parks);
        await _coordinator.SweepAsync(start.AddHours(5).AddMinutes(1));
        Assert.Equal(1, _runtime.Parks);
    }

    [Fact]
    public async Task Leaving_idle_resets_the_clock_instead_of_using_historical_last_activity()
    {
        var start = DateTimeOffset.Parse("2026-10-23T17:00:00Z");
        await _coordinator.SweepAsync(start);
        _runtime.Info.Status = SessionStatus.Active;
        await _coordinator.SweepAsync(start.AddHours(2));
        _runtime.Info.Status = SessionStatus.Idle;
        await _coordinator.SweepAsync(start.AddHours(2).AddMinutes(1));
        await _coordinator.SweepAsync(start.AddHours(3));
        Assert.Equal(0, _runtime.Parks);
        await _coordinator.SweepAsync(start.AddHours(3).AddMinutes(1));
        Assert.Equal(1, _runtime.Parks);
    }

    [Fact]
    public async Task Active_and_idle_events_between_sweeps_reset_the_clock()
    {
        var start = DateTimeOffset.Parse("2026-10-23T17:00:00Z");
        await _coordinator.SweepAsync(start);
        _now = start.AddMinutes(30);
        _runtime.Info.Status = SessionStatus.Active;
        _runtime.Emit("session.updated");
        _now = start.AddMinutes(31);
        _runtime.Info.Status = SessionStatus.Idle;
        _runtime.Emit("session.updated");

        await _coordinator.SweepAsync(start.AddMinutes(90));
        Assert.Equal(0, _runtime.Parks);
        await _coordinator.SweepAsync(start.AddMinutes(91));
        Assert.Equal(1, _runtime.Parks);
    }

    [Fact]
    public async Task Resident_sessions_are_never_parked_and_rejoin_the_policy_when_unmarked()
    {
        var start = DateTimeOffset.Parse("2026-10-24T09:00:00Z");
        _keepResident = () => true;
        await _coordinator.SweepAsync(start);
        await _coordinator.SweepAsync(start.AddHours(1));
        await _coordinator.SweepAsync(start.AddHours(6));
        Assert.Equal(0, _runtime.Parks);
        Assert.Equal(SessionStatus.Idle, _runtime.Info.Status);

        // Unmarking does not forgive real idle time: the session has been continuously eligible.
        _keepResident = () => false;
        await _coordinator.SweepAsync(start.AddHours(6).AddMinutes(1));
        Assert.Equal(1, _runtime.Parks);
        Assert.Equal(SessionStopReasons.IdleTimeout, _runtime.Info.StopReason);
    }

    [Fact]
    public async Task A_mark_that_lands_before_the_locked_recheck_still_prevents_parking()
    {
        var start = DateTimeOffset.Parse("2026-10-24T09:00:00Z");
        await _coordinator.SweepAsync(start);
        var reads = 0;
        _keepResident = () => ++reads > 1;

        await _coordinator.SweepAsync(start.AddHours(1));

        Assert.Equal(2, reads);
        Assert.Equal(0, _runtime.Parks);
        Assert.Equal(SessionStatus.Idle, _runtime.Info.Status);
    }

    [Fact]
    public async Task A_supervisor_stays_resident_while_its_delegate_works_and_then_gets_a_full_timeout()
    {
        var start = DateTimeOffset.Parse("2026-10-25T09:00:00Z");
        _supervisedJobs = () => [DelegateJob];
        _runtime.Delegate = Delegate(SessionStatus.Active);
        await _coordinator.SweepAsync(start);
        await _coordinator.SweepAsync(start.AddHours(1));
        await _coordinator.SweepAsync(start.AddHours(5));
        Assert.Equal(0, _runtime.Parks);
        Assert.Equal(SessionStatus.Idle, _runtime.Info.Status);

        // Waiting was not idle time: the delegate's completion callback gets a full timeout.
        _runtime.Delegate.Status = SessionStatus.Idle;
        await _coordinator.SweepAsync(start.AddHours(5).AddMinutes(59));
        Assert.Equal(0, _runtime.Parks);
        await _coordinator.SweepAsync(start.AddHours(6));
        Assert.Equal(1, _runtime.Parks);
        Assert.Equal(SessionStopReasons.IdleTimeout, _runtime.Info.StopReason);
    }

    [Fact]
    public async Task Background_work_on_an_idle_delegate_holds_its_supervisor()
    {
        var start = DateTimeOffset.Parse("2026-10-25T09:00:00Z");
        _supervisedJobs = () => [DelegateJob];
        _runtime.Delegate = Delegate(SessionStatus.Idle);
        _runtime.Delegate.BackgroundTasks = [new BackgroundTaskInfo
        {
            TaskId = "build", Kind = BackgroundTaskKinds.Agent,
            Status = BackgroundTaskStatuses.Running, StartedAt = start,
        }];
        await _coordinator.SweepAsync(start);
        await _coordinator.SweepAsync(start.AddHours(1));
        Assert.Equal(0, _runtime.Parks);

        _runtime.Delegate.BackgroundTasks = [];
        await _coordinator.SweepAsync(start.AddHours(2));
        Assert.Equal(1, _runtime.Parks);
    }

    [Theory]
    [InlineData(SessionStatus.Stopped)]
    [InlineData(SessionStatus.Error)]
    [InlineData(SessionStatus.Idle)]
    public async Task A_delegate_that_is_not_working_does_not_hold_its_supervisor(SessionStatus status)
    {
        var start = DateTimeOffset.Parse("2026-10-25T09:00:00Z");
        _supervisedJobs = () => [DelegateJob];
        _runtime.Delegate = Delegate(status);
        await _coordinator.SweepAsync(start);
        await _coordinator.SweepAsync(start.AddHours(1));
        Assert.Equal(1, _runtime.Parks);
    }

    [Fact]
    public async Task A_working_session_that_is_not_bound_to_the_supervisor_does_not_hold_it()
    {
        var start = DateTimeOffset.Parse("2026-10-25T09:00:00Z");
        _runtime.Delegate = Delegate(SessionStatus.Active);
        await _coordinator.SweepAsync(start);
        await _coordinator.SweepAsync(start.AddHours(1));
        Assert.Equal(1, _runtime.Parks);
    }

    [Fact]
    public async Task A_delegation_that_lands_before_the_locked_recheck_still_prevents_parking()
    {
        var start = DateTimeOffset.Parse("2026-10-25T09:00:00Z");
        _runtime.Delegate = Delegate(SessionStatus.Active);
        await _coordinator.SweepAsync(start);
        var reads = 0;
        _supervisedJobs = () => ++reads > 1 ? [DelegateJob] : [];

        await _coordinator.SweepAsync(start.AddHours(1));

        Assert.Equal(2, reads);
        Assert.Equal(0, _runtime.Parks);
    }

    private static UnifiedSessionInfo Delegate(SessionStatus status) => new()
    {
        Id = "delegate", Provider = "test", ProjectName = "Test", ProjectPath = ".",
        UserId = "owner", Status = status, BackgroundTasks = [], JobId = DelegateJob,
    };

    private static SessionInputQueueSubmission Submission() => new(
        "session", "owner", [new("text", "queued")], "queued", null,
        RedCompute.Core.Jobs.JobProvenance.DirectRedCompute(
            "POST", "/ai-session/sessions/session/message",
            new RedCompute.Core.Jobs.JobBeneficiary("user", "owner"), "request", null),
        SessionInputDeliveryPolicy.AfterCurrent, "message", [], "key");

    public void Dispose()
    {
        ScratchDirectory.Delete(_root);
    }

    public interface ITestProvider : ISessionProvider, IIdleSessionParkingProvider, IBackendProvider, IPluginEventSource { }

    public class ParkingProvider : DispatchProxy
    {
        internal UnifiedSessionInfo Info = new()
        {
            Id = "session", Provider = "test", ProjectName = "Test", ProjectPath = ".",
            UserId = "owner", Status = SessionStatus.Idle, BackgroundTasks = [],
        };
        internal UnifiedSessionInfo? Delegate;
        internal int Parks;
        private Action<string, object>? _pluginEvent;

        private IEnumerable<UnifiedSessionInfo> Sessions()
            => Delegate is null ? [Info] : [Info, Delegate];

        internal void Emit(string type) => _pluginEvent?.Invoke(type, Info);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => SessionProviderProxy.Route(method, args, InvokeProvider);

        private object? InvokeProvider(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_ProviderId": return "test";
                case "add_PluginEvent": _pluginEvent += (Action<string, object>)args![0]!; return null;
                case "remove_PluginEvent": _pluginEvent -= (Action<string, object>)args![0]!; return null;
                case nameof(IIdleSessionParkingProvider.GetResidentIdleSessions):
                    return (IReadOnlyList<UnifiedSessionInfo>)Sessions()
                        .Where(session => session.Status == SessionStatus.Idle).ToArray();
                case nameof(IIdleSessionParkingProvider.TryParkIdleSessionAsync):
                    var target = Sessions().Single(session => session.Id == (string)args![0]!);
                    if (target.Status != SessionStatus.Idle) return Task.FromResult(false);
                    // Parks counts the supervisor under test; a parked delegate only changes state.
                    if (target == Info) Parks++;
                    target.Status = SessionStatus.Stopped;
                    target.StopReason = (string)args![1]!;
                    return Task.FromResult(true);
                case nameof(ISessionProvider.GetSessionStatusesByJobIds):
                    var wanted = ((IEnumerable<Guid>)args![0]!).ToHashSet();
                    return Sessions().Where(session => session.JobId is { } jobId && wanted.Contains(jobId))
                        .ToDictionary(session => session.JobId!.Value, session => session.Status);
                default: throw new NotSupportedException(method.Name);
            }
        }
    }
}
