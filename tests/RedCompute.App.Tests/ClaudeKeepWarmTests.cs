using System.Diagnostics;
using System.Text.Json;
using RedCompute.App.Services.CacheKeepWarm;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.PluginSdk;
using Xunit;
using Reading = RedCompute.Plugin.ClaudeCode.ClaudeSessionService.ClaudeKeepWarmReading;

namespace RedCompute.App.Tests;

/// <summary>The throwaway Claude fork that keeps a session's prompt cache: how it is launched and what its output means.</summary>
public sealed class ClaudeKeepWarmTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "claude-keep-warm", Guid.NewGuid().ToString("N"))).FullName;
    private readonly List<Process> _processes = [];
    private readonly ClaudeBackgroundWorkTests.RecordingStore _store = new();

    // --- the launch ---

    [Fact]
    public async Task The_fork_is_the_sessions_own_resume_that_is_not_saved_and_may_not_use_a_tool()
    {
        var service = Service();
        Save("s");
        List<string>? resume = null, fork = null;
        IDictionary<string, string?>? resumeEnvironment = null, forkEnvironment = null;
        service.LaunchSessionProcess = HostSeams.From(start =>
        {
            (resume, resumeEnvironment) = ([.. start.ArgumentList], start.Environment);
            return Quiet();
        });
        service.LaunchKeepWarmProcess = HostSeams.From(start =>
        {
            (fork, forkEnvironment) = ([.. start.ArgumentList], start.Environment);
            Assert.Equal(_root, start.WorkingDirectory);
            return Says(Result(0));
        });
        using var token = SessionScratch.PushExecutionToken("session-token");
        await service.RefreshPromptCacheAsync(Request("s"), CancellationToken.None);
        Assert.NotNull(await service.ResumeSessionAsync("s", Provenance()));

        Assert.Equal("-p", fork![0]);
        Assert.Equal(["--fork-session", "--no-session-persistence", "--max-turns", "1"],
            fork.Skip(fork.IndexOf("--fork-session")).Take(4));
        using var settings = JsonDocument.Parse(fork[fork.IndexOf("--settings") + 1]);
        Assert.True(settings.RootElement.GetProperty("disableAllHooks").GetBoolean());
        Assert.Equal("*", Assert.Single(settings.RootElement.GetProperty("permissions").GetProperty("ask").EnumerateArray()).GetString());
        // Naming a tool here would take it out of the request, and the cache with it.
        Assert.DoesNotContain("--permission-prompts", fork);
        Assert.Equal(resume!.Contains("--disallowedTools"), fork.Contains("--disallowedTools"));

        var expected = new List<string>(resume!);
        ClaudeSessionService.AsKeepWarmFork(expected);
        Assert.Equal(expected, fork);
        Assert.Equal(resumeEnvironment!.OrderBy(pair => pair.Key), forkEnvironment!.OrderBy(pair => pair.Key));
        Assert.Equal("session-token", forkEnvironment!["REDLEAF_EXECUTION_TOKEN"]);
        Assert.DoesNotContain(fork, argument => argument.Contains("session-token"));
        await service.StopAllAsync();
    }

    [Fact]
    public void Settings_a_launch_already_carries_are_kept()
    {
        var arguments = new List<string> { "--resume", "id", "--settings", """{"hooks":{"Stop":[]},"permissions":{"allow":["Read"]}}""" };
        ClaudeSessionService.AsKeepWarmFork(arguments);
        Assert.Equal(1, arguments.Count(argument => argument == "--settings"));
        Assert.Equal("""{"hooks":{"Stop":[]},"permissions":{"ask":["*"]},"disableAllHooks":true}""",
            arguments[arguments.IndexOf("--settings") + 1]);
    }

    [Fact]
    public async Task A_refresh_leaves_no_trace_in_the_session()
    {
        var service = Service();
        Save("s");
        var events = 0;
        service.SessionCreated += _ => events++;
        service.SessionUpdated += _ => events++;
        service.StreamEvent += (_, _) => events++;
        service.PromptCacheRequestObserved += _ => events++;
        service.LaunchKeepWarmProcess = HostSeams.From(_ => Says(MessageStart(99_000, 600, fiveMinutes: 0), Result(0.05)));
        var before = JsonSerializer.Serialize(_store.FindSession("s"));

        var refresh = await service.RefreshPromptCacheAsync(Request("s"), CancellationToken.None);

        Assert.Equal(PromptCacheRefreshOutcome.Completed, refresh.Outcome);
        Assert.Equal((99_603L, 99_000L), (refresh.InputTokens, refresh.CachedTokens));
        Assert.Equal(before, JsonSerializer.Serialize(_store.FindSession("s")));
        Assert.Empty(_store.Messages);
        Assert.Equal(0, events);
        Assert.DoesNotContain(service.GetResidentIdleSessions(), session => session.Id == "s");
        Assert.True(_processes.All(process => process.HasExited));
    }

    [Fact]
    public async Task Nothing_starts_when_the_launch_is_no_longer_wanted_or_the_cache_cannot_be_kept()
    {
        var service = Service();
        Save("s");
        Save("short", ttl: 300);
        var launched = 0;
        service.LaunchKeepWarmProcess = _ => { launched++; return null; };
        var refused = await service.RefreshPromptCacheAsync(Request("s") with { ConfirmLaunch = () => Task.FromResult(false) }, CancellationToken.None);
        Assert.Equal(PromptCacheRefreshOutcome.NotLaunched, refused.Outcome);
        Assert.Equal(PromptCacheRefreshOutcome.NotLaunched, (await service.RefreshPromptCacheAsync(Request("short"), CancellationToken.None)).Outcome);
        Assert.Equal(0, launched);
        Assert.Equal(PromptCacheRefreshOutcome.Failed, (await service.RefreshPromptCacheAsync(Request("s"), CancellationToken.None)).Outcome);
    }

    // --- its output ---

    [Fact]
    public void The_sessions_earlier_spend_in_the_CLIs_total_is_not_the_refreshs_cost()
    {
        // As it happened: the resumed session had spent $2.4367, and the CLI's total starts from there.
        var refresh = Read(MessageStart(153_301, 118, fiveMinutes: 0), Result(2.4683722)).Result();
        Assert.Null(refresh.CostUsd);
        Assert.Equal(0.0317, CacheKeepWarmCoordinator.Cost(refresh, new ModelTokenPricing(4, 0.2, 20),
            ClaudeSessionService.KeepWarmPolicy.WriteMultiplier)!.Value, 4);
    }

    [Fact]
    public void A_five_minute_write_is_told_apart()
        => Assert.Equal(PromptCacheRefreshOutcome.ShorterLifetime,
            Read(MessageStart(99_000, 600, fiveMinutes: 600), Result(0.05)).Result().Outcome);

    [Theory]
    [InlineData("""{"type":"stream_event","event":{"type":"content_block_start","content_block":{"type":"tool_use","name":"Bash"}}}""")]
    [InlineData("""{"type":"stream_event","event":{"type":"content_block_start","content_block":{"type":"server_tool_use","name":"web_search"}}}""")]
    [InlineData("""{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Bash","input":{}}]}}""")]
    [InlineData("""{"type":"control_request","request_id":"r","request":{"subtype":"can_use_tool","tool_name":"Bash"}}""")]
    public void The_fork_ends_at_a_tool_call_and_its_read_still_counts(string call)
    {
        var reading = Read(MessageStart(99_000, 600, fiveMinutes: 0));
        Assert.False(reading.Finished);
        reading.Read(call);
        Assert.True(reading.Finished);
        Assert.Equal(PromptCacheRefreshOutcome.Completed, reading.Result().Outcome);
        Assert.Equal(PromptCacheRefreshOutcome.Failed, Read(call).Result().Outcome);
    }

    [Theory]
    [InlineData("""{"type":"system","subtype":"status","status":"compacting"}""")]
    [InlineData("""{"type":"system","subtype":"compact_boundary"}""")]
    public void A_fork_that_starts_to_compact_is_stopped(string line)
    {
        var reading = Read(line);
        Assert.True(reading.Finished);
        Assert.Equal(PromptCacheRefreshOutcome.Failed, reading.Result().Outcome);
    }

    [Fact]
    public void A_usage_limit_carries_its_reset_and_a_warning_is_no_limit()
    {
        const string limit = """{"type":"rate_limit_event","rate_limit_info":{"status":"STATUS","resetsAt":1798833600}}""";
        const string error = """{"type":"result","subtype":"success","is_error":true,"result":"Refused","total_cost_usd":0}""";
        var limited = Read(limit.Replace("STATUS", "rejected"), error).Result();
        Assert.Equal(PromptCacheRefreshOutcome.UsageLimited, limited.Outcome);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1798833600), limited.RetryAfter);

        Assert.Equal(PromptCacheRefreshOutcome.Failed, Read(limit.Replace("STATUS", "allowed_warning"), error).Result().Outcome);
        Assert.Equal(PromptCacheRefreshOutcome.Completed,
            Read(limit.Replace("STATUS", "allowed_warning"), MessageStart(99_000, 600, 0), Result(0.05)).Result().Outcome);
    }

    [Fact]
    public void The_shared_start_is_what_the_conversations_first_request_read_from_cache()
    {
        Assert.Null(ClaudeSessionService.ReadStartupTokens("""{"type":"user","message":{"content":"cache_read_input_tokens"}}"""));
        Assert.Null(ClaudeSessionService.ReadStartupTokens(
            """{"type":"assistant","isSidechain":true,"message":{"usage":{"input_tokens":3,"cache_read_input_tokens":7,"cache_creation_input_tokens":9}}}"""));
        Assert.Equal(18_000, ClaudeSessionService.ReadStartupTokens(
            """{"type":"assistant","message":{"usage":{"input_tokens":3,"cache_read_input_tokens":18000,"cache_creation_input_tokens":9000}}}"""));
    }

    // --- harness ---

    private static Reading Read(params string[] lines)
    {
        var reading = new Reading();
        foreach (var line in lines) reading.Read(line);
        return reading;
    }

    private static string MessageStart(long read, long written, long fiveMinutes) => JsonSerializer.Serialize(new
    {
        type = "stream_event",
        @event = new
        {
            type = "message_start",
            message = new
            {
                model = "claude-opus-5-6",
                usage = new
                {
                    input_tokens = 3, cache_read_input_tokens = read, cache_creation_input_tokens = written, output_tokens = 1,
                    cache_creation = new { ephemeral_5m_input_tokens = fiveMinutes, ephemeral_1h_input_tokens = written - fiveMinutes },
                },
            },
        },
    });

    private static string Result(double cost) => JsonSerializer.Serialize(new
    {
        type = "result", subtype = "success", is_error = false, result = "ok", total_cost_usd = cost, usage = new { output_tokens = 4 },
    });

    private ClaudeSessionService Service()
    {
        var claudePath = Path.Combine(_root, "claude.exe");
        File.WriteAllText(claudePath, "");
        return new ClaudeSessionService(new ClaudeConfig { ClaudePath = claudePath }, new ClaudeBackgroundWorkTests.MemoryJobTracker(),
            _store, new ClaudeBackgroundWorkTests.NullQualityModes(), () => null, (_, _) => { }, action => action())
        {
            ProjectsRootOverride = Path.Combine(_root, "projects"),
        };
    }

    private void Save(string id, int ttl = 3600) => _store.SaveSession(new ClaudeSessionRecord
    {
        Id = id, ProjectName = "T", ProjectPath = _root, Status = "Stopped", StopReason = SessionStopReasons.IdleTimeout,
        ClaudeSessionId = "11111111-2222-3333-4444-555555555555", MessageCount = 4, StartedAt = DateTimeOffset.UtcNow.AddHours(-2),
        LastActivity = DateTimeOffset.UtcNow.AddMinutes(-55), Model = "claude-opus-5-6", AccessLevel = SessionAccessLevels.Full,
        PromptCache = new(new(1_000, 900), LastRequestAt: DateTimeOffset.UtcNow.AddMinutes(-55), TtlSeconds: ttl),
    });

    private Process Quiet() => Run(TestProcesses.WriteStdinTo(Path.Combine(_root, $"stdin-{Guid.NewGuid():N}.txt")));

    /// <summary>A CLI that answers with these lines, whatever it is asked.</summary>
    private Process Says(params string[] lines)
    {
        var file = Path.Combine(_root, $"answer-{Guid.NewGuid():N}.txt");
        File.WriteAllLines(file, lines);
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe") : new ProcessStartInfo("/bin/cat");
        if (OperatingSystem.IsWindows()) { start.ArgumentList.Add("/c"); start.ArgumentList.Add("type"); }
        start.ArgumentList.Add(file);
        return Run(start);
    }

    private Process Run(ProcessStartInfo start)
    {
        start.CreateNoWindow = true;
        start.UseShellExecute = false;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        var process = Process.Start(start)!;
        _processes.Add(Process.GetProcessById(process.Id));
        return process;
    }

    private static PromptCacheRefreshRequest Request(string id) => new(id, Provenance(), () => Task.FromResult(true));

    private static JobProvenance Provenance() => JobProvenance.DirectRedCompute(
        "POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "request-1", null);

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
