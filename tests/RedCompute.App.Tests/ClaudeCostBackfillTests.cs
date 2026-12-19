using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using System.Reflection;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

// Before 810f238 every CLI restart replaced a Claude session's cost with the new process's total. The
// CLI's own transcript keeps every reply's usage, so the backfill prices it (cache writes included)
// and raises the stored cost, never lowering it.
public sealed class ClaudeCostBackfillTests : IDisposable
{
    private const string Project = @"C:\work\proj";
    private const string CliId = "6f1b0c1e-3f55-4e0e-9a51-2a3c1f0d9b7e";

    // Opus at 4 / 0.2 / 20 per million, Haiku at 0.1 / 0.01 / 0.5.
    // Reply A (streamed: its first line is superseded): 100 in, 1,000 reads, 2,000 5-minute writes, 500 out
    //   = 400 + 200 + 2,000 x 4 x 1.25 + 10,000 = 20,600 micro-dollars.
    // Reply B: 10 in, 3,000 1-hour writes, 200 out = 40 + 3,000 x 4 x 2 + 4,000 = 28,040.
    // Subagent reply C (Haiku): 1,000 in, 1,000 out = 100 + 500 = 600.
    private const double Expected = 0.04924;

    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "redcompute-claude-cost-backfill", Guid.NewGuid().ToString("N"));

    public ClaudeCostBackfillTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void The_transcript_prices_the_last_usage_of_each_reply_with_both_cache_writes()
    {
        WriteTranscript();
        var (service, store) = CreateService();
        store.SaveSession(Session("s1", cost: null));

        var result = service.BackfillCostsFromTranscripts();

        Assert.Equal(1, result!.Raised);
        Assert.Equal(Expected, store.FindSession("s1")!.CostUsd!.Value, precision: 10);
    }

    [Fact]
    public void A_higher_cost_is_persisted_and_a_lower_one_is_left_untouched()
    {
        WriteTranscript();
        var (service, store) = CreateService();
        store.SaveSession(Session("low", cost: 0.01));
        store.SaveSession(Session("high", cost: 0.5));

        var result = service.BackfillCostsFromTranscripts();

        Assert.Equal(1, result!.Raised);
        Assert.Equal(Expected - 0.01, result.AddedUsd, precision: 10);
        Assert.Equal(Expected, store.FindSession("low")!.CostUsd!.Value, precision: 10);
        Assert.Equal(0.5, store.FindSession("high")!.CostUsd);
    }

    [Fact]
    public void A_session_without_a_transcript_or_without_pricing_is_skipped()
    {
        var (service, store) = CreateService();
        store.SaveSession(Session("missing", cost: 0.2));
        store.SaveSession(Session("unpriced", cost: 0.2, model: "claude-opus-4-6[1m]"));

        var result = service.BackfillCostsFromTranscripts();

        Assert.Equal(new ClaudeSessionService.CostBackfillResult(0, 1, 1, 1, 0), result);
        Assert.Equal(0.2, store.FindSession("missing")!.CostUsd);
        Assert.Equal(0.2, store.FindSession("unpriced")!.CostUsd);
    }

    [Fact]
    public void The_backfill_is_idempotent_and_its_marker_stops_a_second_run()
    {
        WriteTranscript();
        var (service, store) = CreateService();
        store.SaveSession(Session("s1", cost: 0.01));

        Assert.Equal(1, service.BackfillCostsFromTranscripts()!.Raised);
        Assert.Equal(0, service.BackfillCostsFromTranscripts()!.Raised);
        Assert.Equal(Expected, store.FindSession("s1")!.CostUsd!.Value, precision: 10);

        var marker = Path.Combine(_root, "cost-backfill-v1.done");
        Assert.NotNull(service.BackfillCostsFromTranscripts(marker));
        Assert.True(File.Exists(marker));
        Assert.Null(service.BackfillCostsFromTranscripts(marker));
    }

    [Fact]
    public void No_marker_is_written_while_no_session_could_be_priced()
    {
        WriteTranscript();
        var (service, store) = CreateService(new Pricing(priced: false));
        store.SaveSession(Session("s1", cost: 0.01));
        var marker = Path.Combine(_root, "cost-backfill-v1.done");

        Assert.Equal(0, service.BackfillCostsFromTranscripts(marker)!.Raised);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void The_transcripts_and_the_marker_are_read_and_written_through_the_session_host()
    {
        WriteTranscript();
        var local = new LocalExecutionHost("node_test");
        var recorder = RecordingFiles.Wrap(local.Files, out var files);
        var (service, store) = CreateService(host: new FilesHost(local, files));
        store.SaveSession(Session("s1", cost: 0.01));
        var marker = Path.Combine(_root, "cost-backfill-v1.done");

        Assert.Equal(1, service.BackfillCostsFromTranscripts(marker)!.Raised);

        Assert.Contains("FileExists", recorder.Calls);
        Assert.Contains("ReadLines", recorder.Calls);
        Assert.Contains("EnumerateFiles", recorder.Calls);
        Assert.Contains("ReplaceAtomically", recorder.Calls);
        Assert.Null(service.BackfillCostsFromTranscripts(marker));
    }

    [Fact]
    public void A_host_without_files_makes_the_backfill_a_logged_no_op()
    {
        var refusing = DispatchProxy.Create<IHostFileSystem, Refusing>();
        var logs = new List<string>();
        var (service, store) = CreateService(host: new FilesHost(new LocalExecutionHost("node_test"), refusing), log: logs.Add);
        store.SaveSession(Session("s1", cost: 0.01));

        Assert.Null(service.BackfillCostsFromTranscripts(Path.Combine(_root, "cost-backfill-v1.done")));

        Assert.Equal(0.01, store.FindSession("s1")!.CostUsd);
        Assert.Contains(logs, l => l.Contains("Cost backfill skipped"));
    }

    private class Refusing : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => throw new RemoteOperationNotAllowedException("node_remote", "IHostFileSystem." + method!.Name);
    }

    private class RecordingFiles : DispatchProxy
    {
        private IHostFileSystem _inner = null!;
        public List<string> Calls { get; } = [];

        public static RecordingFiles Wrap(IHostFileSystem inner, out IHostFileSystem proxy)
        {
            proxy = Create<IHostFileSystem, RecordingFiles>();
            var self = (RecordingFiles)(object)proxy;
            self._inner = inner;
            return self;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            lock (Calls) Calls.Add(method!.Name);
            try { return method.Invoke(_inner, args); }
            catch (TargetInvocationException ex) { throw ex.InnerException!; }
        }
    }

    private sealed class FilesHost(IExecutionHost inner, IHostFileSystem files) : IExecutionHost
    {
        public string NodeId => inner.NodeId;
        public HostPath Path(string value) => inner.Path(value);
        public IHostPathRules PathRules => inner.PathRules;
        public IHostProcesses Processes => inner.Processes;
        public IHostContainment Containment => inner.Containment;
        public IHostFileSystem Files => files;
        public IHostNetwork Network => inner.Network;
        public IHostPlatform Platform => inner.Platform;
        public IHostHardware Hardware => inner.Hardware;
        public IHostQueries Queries => inner.Queries;
        public IHostRuntimes Runtimes => inner.Runtimes;
    }

    private ClaudeSessionRecord Session(string id, double? cost, string model = "claude-opus-5-5") => new()
    {
        Id = id, ProjectName = "proj", ProjectPath = Project, ClaudeSessionId = CliId, Model = model,
        Status = "Stopped", StartedAt = DateTimeOffset.UtcNow, CostUsd = cost,
    };

    private void WriteTranscript()
    {
        var folder = Path.Combine(_root, "projects", ClaudeTranscriptPaths.ProjectSlug(Project));
        Directory.CreateDirectory(Path.Combine(folder, CliId, "subagents"));
        File.WriteAllLines(Path.Combine(folder, CliId + ".jsonl"),
        [
            """{"type":"user","message":{"role":"user","content":"say \"assistant\""}}""",
            Reply("msg_A", "claude-opus-5-5", """{"input_tokens":100,"cache_read_input_tokens":1000,"cache_creation_input_tokens":2000,"cache_creation":{"ephemeral_5m_input_tokens":2000,"ephemeral_1h_input_tokens":0},"output_tokens":10}"""),
            Reply("msg_A", "claude-opus-5-5", """{"input_tokens":100,"cache_read_input_tokens":1000,"cache_creation_input_tokens":2000,"cache_creation":{"ephemeral_5m_input_tokens":2000,"ephemeral_1h_input_tokens":0},"output_tokens":500}"""),
            Reply("msg_B", "claude-opus-5-5", """{"input_tokens":10,"cache_read_input_tokens":0,"cache_creation_input_tokens":3000,"cache_creation":{"ephemeral_5m_input_tokens":0,"ephemeral_1h_input_tokens":3000},"output_tokens":200}"""),
            "not json",
        ]);
        File.WriteAllLines(Path.Combine(folder, CliId, "subagents", "agent-a1.jsonl"),
        [
            Reply("msg_C", "claude-haiku-5-5", """{"input_tokens":1000,"cache_read_input_tokens":0,"output_tokens":1000}"""),
        ]);
    }

    private static string Reply(string id, string model, string usage)
        => $$"""{"type":"assistant","message":{"model":"{{model}}","id":"{{id}}","type":"message","role":"assistant","content":[],"usage":""" + usage + "}}";

    private (ClaudeSessionService Service, ClaudeBackgroundWorkTests.RecordingStore Store) CreateService(Pricing? pricing = null, IExecutionHost? host = null, Action<string>? log = null)
    {
        var claudePath = Path.Combine(_root, "claude.exe");
        if (!File.Exists(claudePath)) File.WriteAllText(claudePath, "");
        var store = new ClaudeBackgroundWorkTests.RecordingStore();
        var service = new ClaudeSessionService(new ClaudeConfig { ClaudePath = claudePath },
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), store, pricing ?? new Pricing(priced: true),
            () => null, (m, _) => log?.Invoke(m), action => action(), host)
        {
            ProjectsRootOverride = Path.Combine(_root, "projects"),
        };
        return (service, store);
    }

    private sealed class Pricing(bool priced) : IProviderQualityModeResolver
    {
        public bool TryResolveRequested(string qualityTier, string? preferredProvider, out ProviderQualityMode? resolved)
        {
            resolved = null;
            return false;
        }

        public ModelTokenPricing? GetModelPricing(string model) => !priced ? null : model switch
        {
            "claude-opus-5-5" => new(4, 0.2, 20),
            "claude-haiku-5-5" => new(0.1, 0.01, 0.5),
            _ => null,
        };
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
