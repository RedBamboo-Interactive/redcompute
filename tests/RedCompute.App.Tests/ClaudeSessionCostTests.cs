using System.Diagnostics;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using Xunit;
using ClaudeSessionStatus = RedCompute.Plugin.ClaudeCode.SessionStatus;

namespace RedCompute.App.Tests;

// The Claude CLI's result.total_cost_usd is the running total of its own process: it grows result
// by result and starts again at zero in a new process (Fixtures/claude-background/run4, processes
// A and B of one session). A session's cost is the sum over its processes, and growth inside one
// process is counted once.
public sealed class ClaudeSessionCostTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "redcompute-claude-cost", Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = [];

    public ClaudeSessionCostTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Growth_inside_one_process_is_counted_once()
    {
        double? cost = null;
        var seen = 0d;
        foreach (var total in new[] { 0.5, 0.8, 0.8, 1.25 })
            (cost, seen) = ClaudeSessionCost.Accumulate(cost, seen, total);

        Assert.Equal(1.25, cost!.Value, precision: 10);
        Assert.Equal(1.25, seen);
    }

    [Fact]
    public void A_new_process_adds_its_whole_total_to_the_cost_so_far()
    {
        var (cost, seen) = ClaudeSessionCost.Accumulate(2.0, processSeen: 0, processTotal: 0.3);
        Assert.Equal(2.3, cost!.Value, precision: 10);
        (cost, seen) = ClaudeSessionCost.Accumulate(cost, seen, 0.5);
        Assert.Equal(2.5, cost!.Value, precision: 10);
    }

    [Fact]
    public void A_total_that_drops_inside_a_process_started_again_and_never_lowers_the_cost()
    {
        var (cost, seen) = ClaudeSessionCost.Accumulate(null, 0, 0.9);
        (cost, seen) = ClaudeSessionCost.Accumulate(cost, seen, 0.1);
        Assert.Equal(1.0, cost!.Value, precision: 10);
        Assert.Equal(0.1, seen);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(-1)]
    [InlineData(double.PositiveInfinity)]
    public void A_total_that_is_no_cost_changes_nothing(double total)
    {
        var (cost, seen) = ClaudeSessionCost.Accumulate(1.5, 0.5, total);
        Assert.Equal(1.5, cost);
        Assert.Equal(0.5, seen);
    }

    [Fact]
    public async Task The_cost_accumulates_across_resumes_and_a_RedCompute_restart_without_double_counting()
    {
        var store = new ClaudeBackgroundWorkTests.RecordingStore();
        var (service, current) = CreateService(store);
        var info = service.StartSession(_root, "haiku", "owner", null, null, "high", null, null, null, Provenance());
        Assert.NotNull(info);
        var id = info!.Id;

        // Process 1: two turns, the second total includes the first.
        await Turn(service, id, "user-1", 0.5);
        Assert.Equal(0.5, Cost(service, id), precision: 10);
        await Turn(service, id, "user-2", 0.8);
        Assert.Equal(0.8, Cost(service, id), precision: 10);
        Assert.Equal(0.8, store.FindSession(id)!.CostUsd!.Value, precision: 10);

        // Process 2: the CLI dies and the session resumes; the new process counts from zero.
        current().Kill(entireProcessTree: true);
        await WaitUntil(() => store.FindSession(id)!.Status == "Stopped");
        Assert.True(service.ResumeSession(id, Provenance()) is not null, service.LastStartError);
        await Turn(service, id, "user-3", 0.3);
        Assert.Equal(1.1, Cost(service, id), precision: 10);
        await Turn(service, id, "user-4", 0.45);
        Assert.Equal(1.25, Cost(service, id), precision: 10);
        current().Kill(entireProcessTree: true);
        await WaitUntil(() => store.FindSession(id)!.Status == "Stopped");

        // Process 3, after a RedCompute restart: only the persisted record carries the cost over.
        Assert.Equal(1.25, store.FindSession(id)!.CostUsd!.Value, precision: 10);
        var (restarted, _) = CreateService(store);
        Assert.True(restarted.ResumeSession(id, Provenance()) is not null, restarted.LastStartError);
        Assert.Equal(1.25, Cost(restarted, id), precision: 10);
        await Turn(restarted, id, "user-5", 0.2);
        Assert.Equal(1.45, Cost(restarted, id), precision: 10);
        Assert.Equal(1.45, store.FindSession(id)!.CostUsd!.Value, precision: 10);
    }

    [Fact]
    public async Task Interrupted_and_failed_results_add_only_their_growth()
    {
        var store = new ClaudeBackgroundWorkTests.RecordingStore();
        var (service, _) = CreateService(store);
        var id = service.StartSession(_root, "haiku", "owner", null, null, "high", null, null, null, Provenance())!.Id;

        await Turn(service, id, "user-1", 0.4);
        Assert.True(await service.SendInput(id, [SessionInputPart.TextPart("work")], messageUid: "user-2"));
        Assert.Equal(ClaudeSessionService.InterruptResult.Interrupted, service.InterruptSession(id));
        Feed(service, id, """{"type":"result","subtype":"error_during_execution","is_error":true,"error":"Request was aborted.","total_cost_usd":0.55}""");
        Assert.Equal(0.55, Cost(service, id), precision: 10);

        Assert.True(await service.SendInput(id, [SessionInputPart.TextPart("again")], messageUid: "user-3"));
        Feed(service, id, """{"type":"result","subtype":"error","error":"provider unavailable","total_cost_usd":0.6}""");
        Assert.Equal(0.6, Cost(service, id), precision: 10);
        Assert.Equal(0.6, store.FindSession(id)!.CostUsd!.Value, precision: 10);
    }

    private static async Task Turn(ClaudeSessionService service, string id, string uid, double processTotal)
    {
        Assert.True(await service.SendInput(id, [SessionInputPart.TextPart("work")], messageUid: uid));
        Init(service, id);
        Feed(service, id, $$"""{"type":"result","subtype":"success","is_error":false,"result":"Done.","total_cost_usd":{{processTotal.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""");
        Assert.Equal(ClaudeSessionStatus.Idle, service.GetSession(id).Info!.Status);
    }

    // What the CLI writes when it takes a message (run1 has one per turn): the native session id a
    // resume continues.
    private static void Init(ClaudeSessionService service, string id)
        => Feed(service, id, $$"""{"type":"system","subtype":"init","session_id":"{{NativeId}}","model":"claude-haiku-5-5","permissionMode":"bypassPermissions"}""");

    private const string NativeId = "6f1b0c1e-3f55-4e0e-9a51-2a3c1f0d9b7e";

    private static void Feed(ClaudeSessionService service, string id, string line)
        => Assert.True(service.ProcessOutputLine(id, line));

    private static double Cost(ClaudeSessionService service, string id) => service.GetSession(id).Info!.CostUsd!.Value;

    private static JobProvenance Provenance() =>
        JobProvenance.DirectRedCompute("POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "request-1", null);

    private (ClaudeSessionService Service, Func<Process> Current) CreateService(ClaudeBackgroundWorkTests.RecordingStore store)
    {
        var claudePath = Path.Combine(_root, "claude.exe");
        if (!File.Exists(claudePath)) File.WriteAllText(claudePath, "");
        var service = new ClaudeSessionService(new ClaudeConfig { ClaudePath = claudePath },
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), store, new ClaudeBackgroundWorkTests.NullQualityModes(),
            () => null, (_, _) => { }, action => action());
        Process? current = null;
        service.LaunchSessionProcess = HostSeams.From(_ =>
        {
            var start = new ProcessStartInfo
            {
                FileName = TestProcesses.StdinSink,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            current = Process.Start(start)!;
            lock (_processes) _processes.Add(current);
            return current;
        });
        return (service, () => current!);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not reached");
            await Task.Delay(25);
        }
    }

    public void Dispose()
    {
        lock (_processes)
        {
            foreach (var process in _processes)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                process.Dispose();
            }
        }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
