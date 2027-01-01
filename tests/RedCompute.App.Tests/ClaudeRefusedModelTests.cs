using System.Diagnostics;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.PluginSdk;
using Xunit;
using ClaudeSessionStatus = RedCompute.Plugin.ClaudeCode.SessionStatus;

namespace RedCompute.App.Tests;

/// <summary>
/// A provider that stops offering a Claude session's model. The records are the ones Claude Code 2.1.332
/// wrote on 2027-01-01 for a model that does not exist. The same run showed that it keeps the refused
/// message: sent again after the change, the model read it twice.
/// </summary>
public sealed class ClaudeRefusedModelTests : IDisposable
{
    private const string Sentence =
        "There's an issue with the selected model (claude-old). It may not exist or you may not have access to it. Run --model to pick a different model.";

    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "redcompute-claude-refused-model", Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = [];
    private readonly List<JsonElement> _sent = [];
    private readonly ClaudeBackgroundWorkTests.RecordingStore _store = new();
    private ClaudeSessionService _service = null!;
    private string _id = "";
    /// <summary>What the CLI answers to a settings change; null for an acknowledgement.</summary>
    private string? _settingsError;
    private Action? _beforeAcknowledgement;

    public ClaudeRefusedModelTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task A_refused_model_is_replaced_by_its_tiers_model_and_the_message_is_answered_once()
    {
        await StartAsync();
        Refuse();
        await WaitFor(() => Sent("user").Count == 2);

        // The same process and conversation, now on the tier's model. Nobody sees the turn end.
        Assert.Equal(ClaudeSessionStatus.Active, Info.Status);
        Assert.Null(Info.LastTurnOutcome);
        Assert.Equal(("claude-new", "high", "deep"), (Info.Model, Info.Effort, Info.QualityTier));
        var saved = _store.FindSession(_id)!;
        Assert.Equal(("claude-new", "high", "deep"), (saved.Model, saved.Effort, saved.QualityTier));
        var change = Assert.Single(Settings()).GetProperty("settings");
        Assert.Equal("claude-new", change.GetProperty("model").GetString());
        Assert.Single(_processes);

        // The refused message is still in the CLI's conversation: it is never written a second time.
        var continuation = Sent("user")[1];
        Assert.Equal(RefusedModels.Continuation, continuation.GetProperty("message").GetProperty("content").GetString());
        Assert.True(continuation.GetProperty("isSynthetic").GetBoolean());
        Assert.DoesNotContain(Sent("user").Skip(1), line => line.GetRawText().Contains("PINEAPPLE"));

        Answer("42");
        Assert.Equal((ClaudeSessionStatus.Idle, SessionTurnOutcomes.Completed), (Info.Status, Info.LastTurnOutcome));
        Assert.Null(Info.LastTurnError);
        Assert.Equal("PINEAPPLE", Assert.Single(_store.Messages, m => m.Role == "user").Content);
        Assert.Equal("42", Assert.Single(_store.Messages, m => m is { Role: "assistant", EventType: "text" }).Content);
        Assert.DoesNotContain(_store.Messages, m => m.EventType == "error");
        var use = Assert.Single(_store.Messages, m => m.ToolName == RefusedModels.ChangeTool);
        Assert.Contains("claude-old", use.ToolInput);
        Assert.Contains("claude-new", use.ToolInput);
        Assert.Contains("claude-new", Assert.Single(_store.Messages,
            m => m.EventType == "tool_result" && m.MessageId == use.MessageId).Content);
    }

    [Fact]
    public async Task Work_already_done_is_continued_not_repeated()
    {
        await StartAsync();
        Feed("""{"type":"assistant","message":{"id":"m1","role":"assistant","content":[{"type":"tool_use","id":"toolu_1","name":"Write","input":{}}]},"parent_tool_use_id":null}""");
        Feed("""{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"written"}]},"parent_tool_use_id":null}""");
        Refuse();
        await WaitFor(() => Sent("user").Count == 2);

        Assert.Equal(RefusedModels.Continuation, Sent("user")[1].GetProperty("message").GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(null, "claude-new", "no recorded quality tier")]
    [InlineData("deep", null, "has no other model")]
    [InlineData("deep", "claude-old", "has no other model")]
    public async Task Without_another_model_the_turn_fails_and_says_what_to_do(string? tier, string? tierModel, string reason)
    {
        await StartAsync(tier, tierModel);
        Refuse();

        Assert.Equal((ClaudeSessionStatus.Idle, SessionTurnOutcomes.Failed), (Info.Status, Info.LastTurnOutcome));
        Assert.Contains(Sentence, Info.LastTurnError);
        Assert.Contains(reason, Info.LastTurnError);
        Assert.Equal(("claude-old", tier), (Info.Model, Info.QualityTier));
        Assert.Empty(Settings());
        Assert.Single(Sent("user"));
    }

    [Theory]
    [InlineData("rate_limit", 429, "API Error: 429 rate limit")]
    [InlineData("authentication_failed", 401, "Failed to authenticate. API Error: 401")]
    [InlineData("server_error", 529, "API Error: 529 Overloaded")]
    [InlineData("invalid_request", 404, "There's an issue with the selected model (claude-old).")]
    [InlineData(null, 404, Sentence)]
    public async Task No_other_failure_moves_a_model(string? error, int status, string text)
    {
        await StartAsync();
        Refuse(error, status, text);

        Assert.Equal(SessionTurnOutcomes.Failed, Info.LastTurnOutcome);
        Assert.Equal(("claude-old", "deep"), (Info.Model, Info.QualityTier));
        Assert.Empty(Settings());
    }

    [Fact]
    public async Task A_subagents_missing_model_is_not_the_sessions()
    {
        await StartAsync();
        Feed(Refusal("model_not_found", 404, Sentence, parent: "toolu_agent"));
        Feed(Result(404, "API Error: 500"));

        Assert.Equal(SessionTurnOutcomes.Failed, Info.LastTurnOutcome);
        Assert.Equal("claude-old", Info.Model);
        Assert.Empty(Settings());
    }

    [Fact]
    public async Task A_change_the_CLI_rejects_ends_the_turn_as_failed()
    {
        await StartAsync();
        _settingsError = "unknown model";
        Refuse();
        await WaitFor(() => Info.LastTurnOutcome is not null);

        Assert.Equal((ClaudeSessionStatus.Idle, SessionTurnOutcomes.Failed), (Info.Status, Info.LastTurnOutcome));
        Assert.Contains("could not change to claude-new", Info.LastTurnError);
        Assert.Equal(("claude-old", "deep"), (Info.Model, Info.QualityTier));
        Assert.Single(Sent("user"));
        Assert.Single(_store.Messages, m => m.EventType == "error");
    }

    [Fact]
    public async Task A_stop_while_the_model_changes_is_honoured()
    {
        await StartAsync();
        _beforeAcknowledgement = () => Assert.Equal(ClaudeSessionService.InterruptResult.Interrupted, _service.InterruptSession(_id));
        Refuse();
        await WaitFor(() => Info.LastTurnOutcome is not null);

        Assert.Equal((ClaudeSessionStatus.Idle, SessionTurnOutcomes.Interrupted), (Info.Status, Info.LastTurnOutcome));
        Assert.Single(Sent("user"));
    }

    [Fact]
    public async Task A_tiers_model_that_is_refused_too_ends_the_turn()
    {
        await StartAsync();
        Refuse();
        await WaitFor(() => Sent("user").Count == 2);
        Refuse(text: Sentence.Replace("claude-old", "claude-new"));

        Assert.Equal(SessionTurnOutcomes.Failed, Info.LastTurnOutcome);
        Assert.Contains("has no other model", Info.LastTurnError);
        Assert.Single(Settings());
        Assert.Equal(2, Sent("user").Count);
    }

    [Fact]
    public async Task A_message_steered_in_while_the_model_changes_starts_no_second_answer()
    {
        await StartAsync();
        Task<SessionInputDeliveryResult>? steer = null;
        _beforeAcknowledgement = () => steer ??= _service.TrySteerInputAsync(_id, [SessionInputPart.TextPart("BANANA")]);
        Refuse();
        await WaitFor(() => Sent("user").Any(line => line.GetRawText().Contains("no longer available")));

        // It stays queued for after this turn. Written now, it would be refused too and start a second continuation.
        Assert.DoesNotContain(Sent("user"), line => line.GetRawText().Contains("BANANA"));
        Assert.Equal(SessionInputDeliveryStatus.NotSteerable, (await steer!).Status);
        Assert.Equal(2, Sent("user").Count);
    }

    [Fact]
    public async Task A_background_report_refused_while_the_model_changes_starts_no_second_answer()
    {
        await StartAsync();
        var reported = false;
        _beforeAcknowledgement = () =>
        {
            if (reported) return;
            reported = true;
            RefuseBackgroundReport();
        };
        Refuse();
        await WaitFor(() => Sent("user").Count >= 2);
        // And one the CLI had already started on the old model when the change was confirmed.
        RefuseBackgroundReport();
        await Task.Delay(300);

        Assert.Equal((ClaudeSessionStatus.Active, null), (Info.Status, Info.LastTurnOutcome));
        Assert.Equal(2, Sent("user").Count);
        Answer("42");
        Assert.Equal((ClaudeSessionStatus.Idle, SessionTurnOutcomes.Completed), (Info.Status, Info.LastTurnOutcome));
        Assert.Single(_store.Messages, m => m.ToolName == RefusedModels.ChangeTool);
    }

    [Fact]
    public async Task A_background_report_refused_before_the_message_was_read_leaves_the_message_to_its_own_turn()
    {
        await StartAsync(read: false);
        RefuseBackgroundReport();

        Assert.Equal((ClaudeSessionStatus.Active, null), (Info.Status, Info.LastTurnOutcome));
        Assert.Empty(Settings());

        Read();
        Refuse();
        await WaitFor(() => Sent("user").Count == 2);
        Answer("42");
        Assert.Equal(SessionTurnOutcomes.Completed, Info.LastTurnOutcome);
        Assert.Equal("claude-new", Info.Model);
    }

    [Fact]
    public async Task A_refusal_of_another_model_is_not_the_sessions()
    {
        await StartAsync();
        // A command can name a model of its own for its turn.
        Refuse(text: Sentence.Replace("claude-old", "claude-command"));

        Assert.Equal(SessionTurnOutcomes.Failed, Info.LastTurnOutcome);
        Assert.Contains("claude-command", Info.LastTurnError);
        Assert.Equal(("claude-old", "deep"), (Info.Model, Info.QualityTier));
        Assert.Empty(Settings());
    }

    // --- harness ---

    private ClaudeSessionInfo Info => _service.GetSession(_id).Info!;

    private async Task StartAsync(string? tier = "deep", string? tierModel = "claude-new", bool read = true)
    {
        var claudePath = Path.Combine(_root, "claude.exe");
        File.WriteAllText(claudePath, "");
        _service = new ClaudeSessionService(new ClaudeConfig { ClaudePath = claudePath },
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), _store, new Tier(tierModel), () => null, (_, _) => { }, action => action())
        {
            ControlLineWritten = OnWritten,
        };
        _service.LaunchSessionProcess = HostSeams.From(_ =>
        {
            var start = TestProcesses.WriteStdinTo(Path.Combine(_root, $"stdin-{Guid.NewGuid():N}.txt"));
            start.CreateNoWindow = true;
            start.UseShellExecute = false;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            var process = Process.Start(start)!;
            _processes.Add(process);
            return process;
        });
        var info = _service.StartSession(_root, "claude-old", "owner", null, null, "high", tier, null, null,
            JobProvenance.DirectRedCompute("POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "request-1", null));
        Assert.NotNull(info);
        _id = info!.Id;
        Assert.True(await _service.SendInput(_id, [SessionInputPart.TextPart("PINEAPPLE")], messageUid: "user-1"));
        if (read) Read();
    }

    /// <summary>The CLI takes the message into a turn.</summary>
    private void Read()
        => Feed("""{"type":"user","message":{"role":"user","content":[{"type":"text","text":"PINEAPPLE"}]},"parent_tool_use_id":null,"isReplay":true}""");

    /// <summary>A turn the CLI started by itself after a background task, on the old model.</summary>
    private void RefuseBackgroundReport()
    {
        Feed(Refusal("model_not_found", 404, Sentence));
        Feed(Result(404, Sentence, new { kind = "task-notification" }));
    }

    /// <summary>The CLI's side: every control request is answered, as the real one does, on its output.</summary>
    private void OnWritten(string id, string json)
    {
        var line = JsonDocument.Parse(json).RootElement.Clone();
        lock (_sent) _sent.Add(line);
        if (line.GetProperty("type").GetString() != "control_request"
            || line.GetProperty("request").GetProperty("subtype").GetString() == "interrupt") return;
        var requestId = line.GetProperty("request_id").GetString();
        _ = Task.Run(() =>
        {
            _beforeAcknowledgement?.Invoke();
            _service.ProcessOutputLine(id, JsonSerializer.Serialize(new
            {
                type = "control_response",
                response = _settingsError is { } error
                    ? (object)new { subtype = "error", request_id = requestId, error }
                    : new { subtype = "success", request_id = requestId },
            }));
        });
    }

    private List<JsonElement> Sent(string type)
    {
        lock (_sent) return _sent.Where(line => line.GetProperty("type").GetString() == type).ToList();
    }

    private List<JsonElement> Settings() => Sent("control_request").Select(line => line.GetProperty("request"))
        .Where(request => request.GetProperty("subtype").GetString() == "apply_flag_settings").ToList();

    private void Feed(string line) => Assert.True(_service.ProcessOutputLine(_id, line));

    private void Refuse(string? error = "model_not_found", int status = 404, string text = Sentence)
    {
        Feed(Refusal(error, status, text));
        Feed(Result(status, text));
    }

    private static string Refusal(string? error, int status, string text, string? parent = null) => JsonSerializer.Serialize(new
    {
        type = "assistant",
        message = new
        {
            id = Guid.NewGuid().ToString(), model = "<synthetic>", role = "assistant", stop_reason = "stop_sequence",
            content = new[] { new { type = "text", text } },
        },
        parent_tool_use_id = parent, error, is_api_error_message = true, api_error_status = status,
    });

    private static string Result(int status, string text, object? origin = null) => JsonSerializer.Serialize(new
    {
        origin,
        type = "result", subtype = "success", is_error = true, terminal_reason = "api_error",
        api_error_status = status, result = text, total_cost_usd = 0, num_turns = 1,
    });

    private void Answer(string text)
    {
        Feed("""{"type":"stream_event","event":{"type":"message_start","message":{"id":"m9","model":"claude-new","usage":{}}},"parent_tool_use_id":null}""");
        Feed(JsonSerializer.Serialize(new { type = "stream_event", parent_tool_use_id = (string?)null, @event = new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } } }));
        Feed(JsonSerializer.Serialize(new { type = "assistant", parent_tool_use_id = (string?)null, message = new { id = "m9", role = "assistant", content = new[] { new { type = "text", text } } } }));
        Feed(JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result = text, total_cost_usd = 0.01 }));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the session did not get there in 30 s");
            await Task.Delay(10);
        }
    }

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            try { process.Kill(entireProcessTree: true); process.WaitForExit(5_000); } catch { }
            process.Dispose();
        }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class Tier(string? model) : IProviderQualityModeResolver
    {
        public bool TryResolveRequested(string qualityTier, string? preferredProvider, out ProviderQualityMode? resolved)
        {
            resolved = model is null || qualityTier != "deep" ? null : new("claude-code", model, "high", null, "deep");
            return resolved is not null;
        }
    }
}
