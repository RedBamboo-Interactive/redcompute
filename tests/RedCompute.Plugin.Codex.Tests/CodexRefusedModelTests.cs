using System.Diagnostics;
using System.Text.Json;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Codex;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.Plugin.Codex.Tests;

// A provider that stops offering a session's model. Shapes and order come from the real 0.180.0 app-server
// on 2027-01-01, driven on a throwaway thread with gpt-5.6-sol: the refusal arrives in turn/completed as
// codexErrorInfo modelNotFound, after the userMessage item, and for a compaction after its item/started.
public sealed class CodexRefusedModelTests : IDisposable
{
    private const string Refused = "The 'model-old' model is not supported when using Codex with a ChatGPT account.";
    private const string NotFound = "'modelNotFound'";

    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "redcompute-codex-refused-model", Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = [];

    public CodexRefusedModelTests() => Directory.CreateDirectory(_root);

    [WindowsTheory("the fake codex app-server is a PowerShell script")]
    [InlineData("ordinary")]
    [InlineData("compaction")]
    [InlineData("early")] // The refusal overtakes the reply to turn/start.
    public async Task A_refused_model_is_replaced_by_its_tiers_model_and_the_same_message_is_answered(string shape)
    {
        await using var f = await Fixture.Start(this, shape: shape);

        await f.TurnAsync("hello", "u1");

        Assert.Equal(SessionTurnOutcomes.Completed, f.Session.LastTurnOutcome);
        Assert.Null(f.Session.LastTurnError);
        Assert.Equal(("model-new", "high", "deep"), (f.Session.Model, f.Session.Effort, f.Session.QualityTier));
        var saved = f.Store.FindSession(f.Id)!;
        Assert.Equal(("model-new", "high", "deep", "thread-1"), (saved.Model, saved.Effort, saved.QualityTier, saved.ThreadId));

        // The same native thread and input, without the refused attempt in the model's history.
        var turns = f.Sent("turn/start");
        Assert.Equal(["model-old", "model-new"], turns.Select(t => t.GetProperty("model").GetString()));
        Assert.All(turns, t => Assert.Equal("thread-1", t.GetProperty("threadId").GetString()));
        Assert.All(turns, t => Assert.Equal("hello", t.GetProperty("input")[0].GetProperty("text").GetString()));
        Assert.Equal("turn-1", Assert.Single(f.Sent("thread/revert")).GetProperty("beforeTurnId").GetString());

        // One message, one answer, no error, and the change on record between them.
        var messages = f.Store.GetMessages(f.Id);
        Assert.Single(messages, m => m.Role == "user");
        Assert.Equal("turn-2", f.Store.GetUserTurnId(f.Id, "u1"));
        Assert.DoesNotContain(messages, m => m.EventType == "error");
        Assert.Equal("ok", Assert.Single(messages, m => m.EventType == "text" && m.Role == "assistant").Content);
        var change = Assert.Single(messages, m => m.ToolName == CodexInteractiveService.ModelChangeTool);
        Assert.Contains("model-old", change.ToolInput);
        Assert.Contains("model-new", change.ToolInput);
        Assert.Contains("model-new", Assert.Single(messages, m => m.EventType == "tool_result" && m.MessageId == change.MessageId).Content);

        // An open compaction would read as "compacting" for as long as the transcript lives.
        foreach (var use in messages.Where(m => m.EventType == "tool_use"))
            Assert.Single(messages, m => m.EventType == "tool_result" && m.MessageId == use.MessageId);

        // The next message simply runs on the new model.
        await f.TurnAsync("again", "u2");
        Assert.Equal("model-new", f.Sent("turn/start")[^1].GetProperty("model").GetString());
        Assert.Equal(3, f.Sent("turn/start").Count);
    }

    [WindowsFact("the fake codex app-server is a PowerShell script")]
    public async Task A_thread_that_cannot_rewind_still_gets_its_answer()
    {
        await using var f = await Fixture.Start(this, historyMode: "legacy");

        await f.TurnAsync("hello", "u1");

        Assert.Equal(SessionTurnOutcomes.Completed, f.Session.LastTurnOutcome);
        Assert.Empty(f.Sent("thread/revert"));
        Assert.Equal(2, f.Sent("turn/start").Count);
    }

    [WindowsFact("the fake codex app-server is a PowerShell script")]
    public async Task A_turn_that_had_started_work_moves_the_session_and_is_never_run_twice()
    {
        await using var f = await Fixture.Start(this, shape: "work");

        await f.TurnAsync("hello", "u1");

        Assert.Equal(SessionTurnOutcomes.Failed, f.Session.LastTurnOutcome);
        Assert.Contains("not repeated", f.Session.LastTurnError);
        Assert.Equal(("model-new", "deep"), (f.Session.Model, f.Session.QualityTier));
        Assert.Single(f.Sent("turn/start"));
        Assert.Empty(f.Sent("thread/revert"));

        await f.TurnAsync("continue", "u2");
        Assert.Equal(SessionTurnOutcomes.Completed, f.Session.LastTurnOutcome);
    }

    [WindowsTheory("the fake codex app-server is a PowerShell script")]
    [InlineData(null, "model-new", "no recorded quality tier")]
    [InlineData("deep", null, "has no other model")]
    [InlineData("deep", "model-old", "has no other model")]
    public async Task Without_another_model_the_turn_fails_and_says_why(string? tier, string? tierModel, string reason)
    {
        await using var f = await Fixture.Start(this, tier: tier, tierModel: tierModel);

        await f.TurnAsync("hello", "u1");

        Assert.Equal(SessionTurnOutcomes.Failed, f.Session.LastTurnOutcome);
        Assert.StartsWith(Refused, f.Session.LastTurnError);
        Assert.Contains(reason, f.Session.LastTurnError);
        Assert.Equal(SessionTurnErrors.OtherKind, SessionTurnErrors.Kind(f.Session.LastTurnError));
        Assert.Contains(f.Store.GetMessages(f.Id), m => m.EventType == "error" && m.Content!.Contains(reason));
        Assert.Equal(("model-old", tier), (f.Session.Model, f.Session.QualityTier));
        Assert.Single(f.Sent("turn/start"));
    }

    [WindowsFact("the fake codex app-server is a PowerShell script")]
    public async Task A_tier_whose_model_is_refused_too_ends_the_turn_after_one_repeat()
    {
        await using var f = await Fixture.Start(this, tierModel: "model-old-2");

        await f.TurnAsync("hello", "u1");

        Assert.Equal(SessionTurnOutcomes.Failed, f.Session.LastTurnOutcome);
        Assert.Equal(["model-old", "model-old-2"], f.Sent("turn/start").Select(t => t.GetProperty("model").GetString()));
    }

    // None of these says the model is gone, whatever the text looks like.
    [WindowsTheory("the fake codex app-server is a PowerShell script")]
    [InlineData("'rateLimitExceeded'", "Rate limit reached for model-old")]
    [InlineData("'usageLimitExceeded'", "You've hit your usage limit.")]
    [InlineData("'unauthorized'", "Your access token could not be refreshed. Please sign in again.")]
    [InlineData("'serverOverloaded'", "Selected model is at capacity. Please try a different model.")]
    [InlineData("'badRequest'", Refused)]
    [InlineData("@{ responseStreamDisconnected = @{ httpStatusCode = $null } }", "stream disconnected before completion")]
    [InlineData("$null", Refused)]
    public async Task Any_other_failure_leaves_the_model_alone(string info, string message)
    {
        await using var f = await Fixture.Start(this, info: info, message: message);

        await f.TurnAsync("hello", "u1");

        Assert.Equal(SessionTurnOutcomes.Failed, f.Session.LastTurnOutcome);
        Assert.Equal(("model-old", "deep"), (f.Session.Model, f.Session.QualityTier));
        Assert.Single(f.Sent("turn/start"));
        Assert.DoesNotContain(f.Store.GetMessages(f.Id), m => m.ToolName == CodexInteractiveService.ModelChangeTool);
    }

    [WindowsFact("the fake codex app-server is a PowerShell script")]
    public async Task A_model_that_still_works_stays_even_when_the_tier_has_a_newer_one()
    {
        await using var f = await Fixture.Start(this, model: "model-fine");

        await f.TurnAsync("hello", "u1");

        Assert.Equal(SessionTurnOutcomes.Completed, f.Session.LastTurnOutcome);
        Assert.Equal(("model-fine", "deep"), (f.Session.Model, f.Session.QualityTier));
        Assert.Single(f.Sent("turn/start"));
    }

    [Fact]
    public void A_model_a_person_picked_has_no_tier_and_none_is_filled_in()
    {
        var harness = new CodexProviderRetryTests.Harness();
        harness.Info.QualityTier = "deep";

        Assert.True(harness.SetInference("gpt-other", "high"));
        Assert.Null(harness.Read().QualityTier);

        Assert.False(harness.RecordMissingTier("deep"));
        Assert.Null(harness.Read().QualityTier);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_missing_tier_is_filled_in_once_and_a_recorded_one_is_never_overwritten(bool live)
    {
        var harness = new CodexProviderRetryTests.Harness();
        harness.Info.Effort = "high";
        harness.Info.ThreadId = "thread-1";
        // Saves the row with no tier, as an old session has it.
        harness.Start("turn-1");
        if (!live) harness.Park();
        Assert.Null(harness.Store.FindSession("session-1")!.QualityTier);

        Assert.True(harness.RecordMissingTier("deep"));
        Assert.False(harness.RecordMissingTier("standard"));

        var saved = harness.Store.FindSession("session-1")!;
        Assert.Equal(("deep", "gpt-test", "high", "thread-1"), (saved.QualityTier, saved.Model, saved.Effort, saved.ThreadId));
        if (live) Assert.Equal("deep", harness.Read().QualityTier);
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
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class Tier(string? model) : IProviderQualityModeResolver
    {
        public bool TryResolveRequested(string qualityTier, string? preferredProvider, out ProviderQualityMode? resolved)
        {
            resolved = model is null || qualityTier != "deep" || preferredProvider != "codex-default"
                ? null : new("codex-default", model, "high", null, "deep");
            return resolved is not null;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private string _logPath = "";
        public required CodexInteractiveService Service { get; init; }
        public required CodexRollbackTests.RollbackStore Store { get; init; }
        public required CodexSessionInfo Session { get; init; }
        public string Id => Session.Id;

        public static async Task<Fixture> Start(CodexRefusedModelTests owner, string shape = "ordinary",
            string info = NotFound, string message = Refused, string model = "model-old", string? tier = "deep",
            string? tierModel = "model-new", string historyMode = "paginated")
        {
            var codexPath = Path.Combine(owner._root, "codex.exe");
            File.WriteAllText(codexPath, "test seam only");
            var logPath = Path.Combine(owner._root, $"requests-{Guid.NewGuid():N}.log");
            var store = new CodexRollbackTests.RollbackStore();
            var config = new CodexConfig { CodexPath = codexPath };
            var jobs = new CodexRollbackTests.OneJob();
            var service = new CodexInteractiveService(
                config, store, new CodexModelCatalog(config, (_, _) => { }),
                new CodexSessionService(config, jobs, store, (_, _) => { }), jobs,
                new CodexAccountUsageService(config, (_, _) => { }), new Tier(tierModel),
                () => null, (_, _) => { });
            service.LaunchAppServerProcess = HostSeams.From(_ => owner.StartServer(logPath, historyMode, shape, info, message));
            var session = await service.StartSessionAsync(
                owner._root, model, "owner", null, null, "medium", tier, "codex-default", null,
                CodexRollbackTests.Provenance());
            Assert.NotNull(session);
            return new Fixture { Service = service, Store = store, Session = session!, _logPath = logPath };
        }

        public async Task TurnAsync(string text, string uid)
        {
            var before = Session.LastTurnEndedAt;
            await Service.SendInputAsync(Id, [SessionInputPart.TextPart(text)], messageUid: uid);
            var patience = Stopwatch.StartNew();
            while (Session.LastTurnEndedAt == before || Session.Status != "Idle")
            {
                Assert.True(patience.Elapsed < TimeSpan.FromSeconds(30), $"Turn never settled: {Session.Status}");
                await Task.Delay(20);
            }
        }

        public List<JsonElement> Sent(string method)
        {
            using var stream = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var sent = new List<JsonElement>();
            foreach (var line in reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.GetProperty("method").GetString() == method)
                    sent.Add(document.RootElement.GetProperty("params").Clone());
            }
            return sent;
        }

        public ValueTask DisposeAsync() => Service.DisposeAsync();
    }

    private Process StartServer(string logPath, string historyMode, string shape, string info, string message)
    {
        var script = $$"""
            $turn = 0
            function Send($value) { [Console]::Out.WriteLine(($value | ConvertTo-Json -Compress -Depth 8)); [Console]::Out.Flush() }
            function Item($method, $item) { Send @{ jsonrpc = '2.0'; method = $method; params = @{ threadId = 'thread-1'; turnId = "turn-$turn"; item = $item } } }
            while ($null -ne ($line = [Console]::In.ReadLine())) {
              try { $request = $line | ConvertFrom-Json } catch { continue }
              if ($null -eq $request.id) { continue }
              [System.IO.File]::AppendAllText('{{logPath}}', ($line + "`n"))
              if ($request.method -eq 'config/read') { $result = @{ config = @{} } }
              elseif ($request.method -eq 'mcpServerStatus/list') { $result = @{ data = @() } }
              elseif ($request.method -eq 'thread/start') { $result = @{ thread = @{ id = 'thread-1'; historyMode = '{{historyMode}}' } } }
              elseif ($request.method -eq 'turn/start') { $turn++; $result = @{ turn = @{ id = "turn-$turn" } } }
              else { $result = @{} }
              $reply = @{ jsonrpc = '2.0'; id = $request.id; result = $result }
              $late = '{{shape}}' -eq 'early' -and $request.method -eq 'turn/start' -and $request.params.model -like 'model-old*'
              if (-not $late) { Send $reply }
              if ($request.method -ne 'turn/start') { continue }
              Send @{ jsonrpc = '2.0'; method = 'turn/started'; params = @{ threadId = 'thread-1'; turn = @{ id = "turn-$turn" } } }
              $user = @{ type = 'userMessage'; id = "user-$turn" }
              if ($request.params.model -like 'model-old*') {
                if ('{{shape}}' -eq 'compaction') { Item 'item/started' @{ type = 'contextCompaction'; id = "compact-$turn" } }
                Item 'item/started' $user
                Item 'item/completed' $user
                if ('{{shape}}' -eq 'work') {
                  Item 'item/started' @{ type = 'commandExecution'; id = "cmd-$turn"; command = 'deploy' }
                  Item 'item/completed' @{ type = 'commandExecution'; id = "cmd-$turn"; command = 'deploy'; aggregatedOutput = 'done'; exitCode = 0 }
                }
                $failure = @{ message = '{{message.Replace("'", "''")}}'; codexErrorInfo = {{info}} }
                Send @{ jsonrpc = '2.0'; method = 'error'; params = @{ error = $failure; willRetry = $false; threadId = 'thread-1'; turnId = "turn-$turn" } }
                Send @{ jsonrpc = '2.0'; method = 'turn/completed'; params = @{ threadId = 'thread-1'; turn = @{ id = "turn-$turn"; status = 'failed'; error = $failure } } }
                if ($late) { Send $reply }
              } else {
                Item 'item/started' $user
                Send @{ jsonrpc = '2.0'; method = 'turn/completed'; params = @{ threadId = 'thread-1'; turn = @{ id = "turn-$turn"; status = 'completed'; items = @(@{ type = 'agentMessage'; id = "answer-$turn"; phase = 'final_answer'; text = 'ok' }) } } }
              }
            }
            """;
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe", CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);
        var process = Process.Start(startInfo)!;
        lock (_processes) _processes.Add(process);
        return process;
    }
}
