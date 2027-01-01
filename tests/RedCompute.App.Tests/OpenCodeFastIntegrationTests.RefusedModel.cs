using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.OpenCode;
using RedCompute.PluginSdk;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.App.Tests;

// A provider that stops offering an OpenCode session's model. The errors are the ones OpenCode 1.19.6
// answered on 2027-01-01 over an Ollama that did not have the model; the same run showed that it keeps the
// refused message in the conversation.
public sealed partial class OpenCodeFastIntegrationTests
{
    private const string Missing = "Internal error: model 'old' not found";

    [WindowsFact("Uses the OpenCode stand-in process and Windows session containment")]
    public async Task A_refused_model_is_replaced_by_its_tiers_model_and_the_message_is_answered_once()
    {
        using var probe = new ProbeHarness("opencode-refused");
        var (service, store) = RefusedService(probe, Error(-32603, Missing));
        var info = await StartRefused(probe, service);
        try
        {
            Assert.True(await service.SendInput(info.Id, [SessionInputPart.TextPart("PINEAPPLE")], messageUid: "user-1"));
            await Settled(service, info.Id);

            var after = service.GetSessionInfo(info.Id)!;
            Assert.Equal(SessionTurnOutcomes.Completed, after.LastTurnOutcome);
            Assert.Null(after.LastTurnError);
            Assert.Equal(("local/new", "deep"), (after.Model, after.QualityTier));
            Assert.Equal(("local/new", "deep"), (store.FindSession(info.Id)!.Model, store.FindSession(info.Id)!.QualityTier));
            // A reopened session keeps the replacement.
            Assert.True(store.FindSession(info.Id)!.InferenceSettingsPinned);

            var prompts = Calls(probe, "session/prompt").Select(call => call["params"]!["prompt"]![0]!["text"]!.GetValue<string>());
            Assert.Equal(["PINEAPPLE", RefusedModels.Continuation], prompts);

            var messages = store.GetMessages(info.Id);
            Assert.Equal("PINEAPPLE", Assert.Single(messages, m => m.Role == "user").Content);
            Assert.Equal("42", Assert.Single(messages, m => m is { Role: "assistant", EventType: "text" }).Content);
            Assert.DoesNotContain(messages, m => m.EventType == "error");
            var use = Assert.Single(messages, m => m is { EventType: "tool_use", ToolName: RefusedModels.ChangeTool });
            Assert.Contains("local/old", use.ToolInput);
            Assert.Contains("local/new", Assert.Single(messages,
                m => m.EventType == "tool_result" && m.MessageId == use.MessageId).ToolResult);
        }
        finally { await service.StopSession(info.Id); }
    }

    [WindowsTheory("Uses the OpenCode stand-in process and Windows session containment")]
    [InlineData("Internal error: rate limit exceeded", "new", null)]
    [InlineData("Internal error: model 'other' not found", "new", null)]
    [InlineData("Internal error: fetch failed", "new", null)]
    [InlineData(Missing, null, "has no other model")]
    [InlineData(Missing, "old", "has no other model")]
    public async Task Any_other_failure_or_no_other_model_ends_the_turn_as_failed(string error, string? tierModel, string? reason)
    {
        using var probe = new ProbeHarness("opencode-not-refused");
        var (service, _) = RefusedService(probe, Error(-32603, error), tierModel);
        var info = await StartRefused(probe, service);
        try
        {
            Assert.True(await service.SendInput(info.Id, [SessionInputPart.TextPart("hello")], messageUid: "user-1"));
            await Settled(service, info.Id);

            var after = service.GetSessionInfo(info.Id)!;
            Assert.Equal(SessionTurnOutcomes.Failed, after.LastTurnOutcome);
            Assert.Contains(error, after.LastTurnError);
            if (reason is not null) Assert.Contains(reason, after.LastTurnError);
            Assert.Equal("local/old", after.Model);
            Assert.Single(Calls(probe, "session/prompt"));
        }
        finally { await service.StopSession(info.Id); }
    }

    [WindowsFact("Uses the OpenCode stand-in process and Windows session containment")]
    public async Task A_session_reopens_on_its_tiers_model_when_its_Provider_dropped_the_old_one()
    {
        using var probe = new ProbeHarness("opencode-withdrawn");
        var declared = new[] { "old", "new" };
        var (service, store) = RefusedService(probe, null, declared: () => declared);
        var info = await StartRefused(probe, service, "local-entity");
        try
        {
            Assert.True(await service.TryParkIdleSessionAsync(info.Id, SessionStopReasons.IdleTimeout));
            declared = ["new"];
            // The reopened process: its first choice of a model is already the replacement.
            var script = Path.Combine(probe.CliDirectory, "opencode.probe.json");
            var reopened = JsonNode.Parse(File.ReadAllText(script))!;
            reopened["rpc"]!["replies"] = new JsonObject();
            File.WriteAllText(script, reopened.ToJsonString());
            OpenCodeSessionInfo? resumed = null;
            await probe.RunAsync(async () => resumed = await service.ResumeSession(info.Id, Provenance()));

            Assert.True(resumed is not null, service.LastStartError);
            Assert.Equal((info.Id, "native-id"), (resumed!.Id, resumed.OpenCodeSessionId));
            Assert.Equal(("local/new", "deep"), (resumed.Model, resumed.QualityTier));
            Assert.Equal(2, store.GetMessages(info.Id).Count(m => m.ToolName == RefusedModels.ChangeTool));
        }
        finally { await service.StopSession(info.Id); }
    }

    [WindowsFact("Uses the OpenCode stand-in process and Windows session containment")]
    public async Task Work_done_before_the_refusal_is_carried_on_and_recorded_once()
    {
        using var probe = new ProbeHarness("opencode-refused-late");
        var (service, store) = RefusedService(probe, Error(-32603, Missing), before:
            [new("part-0", "message-0", "text", "First half.", null, null, null, null, null, false, DateTimeOffset.UtcNow)]);
        var info = await StartRefused(probe, service);
        try
        {
            Assert.True(await service.SendInput(info.Id, [SessionInputPart.TextPart("PINEAPPLE")], messageUid: "user-1"));
            await Settled(service, info.Id);

            Assert.Equal(SessionTurnOutcomes.Completed, service.GetSessionInfo(info.Id)!.LastTurnOutcome);
            Assert.Equal(["PINEAPPLE", RefusedModels.Continuation],
                Calls(probe, "session/prompt").Select(call => call["params"]!["prompt"]![0]!["text"]!.GetValue<string>()));
            Assert.Equal(["First half.", "42"], store.GetMessages(info.Id)
                .Where(m => m is { Role: "assistant", EventType: "text" }).Select(m => m.Content));
        }
        finally { await service.StopSession(info.Id); }
    }

    [WindowsFact("Uses the OpenCode stand-in process and Windows session containment")]
    public async Task Without_a_tier_the_turn_fails_and_says_what_to_do()
    {
        using var probe = new ProbeHarness("opencode-no-tier");
        var (service, _) = RefusedService(probe, Error(-32603, Missing));
        var info = await StartRefused(probe, service, tier: null);
        try
        {
            Assert.True(await service.SendInput(info.Id, [SessionInputPart.TextPart("hello")], messageUid: "user-1"));
            await Settled(service, info.Id);

            var after = service.GetSessionInfo(info.Id)!;
            Assert.Equal((SessionTurnOutcomes.Failed, "local/old"), (after.LastTurnOutcome, after.Model));
            Assert.Contains("no recorded quality tier", after.LastTurnError);
            Assert.Single(Calls(probe, "session/prompt"));
        }
        finally { await service.StopSession(info.Id); }
    }

    [WindowsFact("Uses the OpenCode stand-in process and Windows session containment")]
    public async Task A_stop_while_the_model_changes_is_honoured()
    {
        using var probe = new ProbeHarness("opencode-refused-stop");
        OpenCodeSessionService service = null!;
        string id = "";
        (service, _) = RefusedService(probe, Error(-32603, Missing), resolving: () => service.InterruptSession(id));
        var info = await StartRefused(probe, service);
        id = info.Id;
        try
        {
            Assert.True(await service.SendInput(id, [SessionInputPart.TextPart("hello")], messageUid: "user-1"));
            await Settled(service, id);

            Assert.Equal(SessionTurnOutcomes.Interrupted, service.GetSessionInfo(id)!.LastTurnOutcome);
            Assert.Single(Calls(probe, "session/prompt"));

            // The stop was that turn's: the next message is answered.
            Assert.True(await service.SendInput(id, [SessionInputPart.TextPart("again")], messageUid: "user-2"));
            await Settled(service, id, SessionTurnOutcomes.Completed);
        }
        finally { await service.StopSession(id); }
    }

    [WindowsTheory("Uses the OpenCode stand-in process and Windows session containment")]
    [InlineData(null, "no recorded quality tier")]
    [InlineData("other", "quality tier 'other' has no model it declares")]
    public async Task A_dropped_model_without_a_replacement_keeps_the_session_closed_and_says_why(string? tier, string reason)
    {
        using var probe = new ProbeHarness("opencode-withdrawn-no-tier");
        var declared = new[] { "old", "new" };
        var (service, store) = RefusedService(probe, null, declared: () => declared);
        var info = await StartRefused(probe, service, "local-entity", tier);
        try
        {
            Assert.True(await service.TryParkIdleSessionAsync(info.Id, SessionStopReasons.IdleTimeout));
            declared = ["new"];
            // No process is launched, so the stand-in has nothing to wait for.
            Assert.Null(await service.ResumeSession(info.Id, Provenance()));
            Assert.Contains("local/old", service.LastStartError);
            Assert.Contains(reason, service.LastStartError);
            Assert.Equal("local/old", store.FindSession(info.Id)!.Model);
            Assert.DoesNotContain(store.GetMessages(info.Id), m => m.ToolName == RefusedModels.ChangeTool);
        }
        finally { await service.StopSession(info.Id); }
    }

    private static JsonObject Error(int code, string message) => new()
    {
        ["error"] = new JsonObject
        {
            ["code"] = code, ["message"] = message,
            ["data"] = new JsonObject { ["service"] = "session", ["errorName"] = "APIError" },
        },
    };

    private static JsonNode RefusedConfiguration(string model) => JsonNode.Parse($$"""
        {"sessionId":"native-id","configOptions":[
          {"id":"model","currentValue":"local/{{model}}","options":[{"value":"local/old"},{"value":"local/new"}]}
        ]}
        """)!;

    private static (OpenCodeSessionService, MemoryStore) RefusedService(ProbeHarness probe, JsonObject? firstPrompt,
        string? tierModel = "new", Func<string[]>? declared = null,
        IReadOnlyList<OpenCodeNativePart>? before = null, Action? resolving = null)
    {
        var path = probe.Install("opencode", new JsonObject
        {
            ["rpc"] = new JsonObject
            {
                ["log"] = true,
                ["replies"] = new JsonObject
                {
                    // Starting selects the session's own model first; every later choice is the replacement.
                    ["session/set_config_option"] = new JsonArray(new JsonObject { ["result"] = RefusedConfiguration("old") }),
                    ["session/prompt"] = firstPrompt is null ? new JsonArray() : new JsonArray(firstPrompt),
                },
                ["results"] = new JsonObject
                {
                    ["session/new"] = RefusedConfiguration("old"),
                    ["session/load"] = RefusedConfiguration("old"),
                    ["session/set_config_option"] = RefusedConfiguration("new"),
                    ["session/prompt"] = new JsonObject { ["stopReason"] = "end_turn" },
                },
            },
        });
        var store = new MemoryStore();
        return (new OpenCodeSessionService(new OpenCodeConfig { OpenCodePath = path },
            new MemoryJobTracker(), store, (_, _) => { }, new AnswerAfterContinuation(probe, before ?? []),
            resolveSharedProfile: reference => declared is null || reference != "local-entity" ? null : new ProviderConfig
            {
                Type = "OpenCode", Endpoint = "https://provider.example/v1", Model = "local/new",
                KeyBinding = new ProviderKeyBinding("synthetic-key", "https://provider.example:443"),
                Extra = new Dictionary<string, object?>
                {
                    ["opencode"] = new JsonObject
                    {
                        ["id"] = "local", ["npm"] = "@ai-sdk/openai-compatible",
                        ["models"] = new JsonObject(declared().Select(model =>
                            KeyValuePair.Create(model, (JsonNode?)new JsonObject { ["name"] = model }))),
                    }.ToJsonString(),
                },
            })
        {
            ReadEnabledMcpServers = _ => Task.FromResult(Array.Empty<string>()),
            QualityModes = new RefusedTier(tierModel, resolving),
        }, store);
    }

    private static async Task<OpenCodeSessionInfo> StartRefused(ProbeHarness probe, OpenCodeSessionService service, string? entity = null, string? tier = "deep")
    {
        OpenCodeSessionInfo? started = null;
        await probe.RunAsync(async () => started = await service.StartSession(probe.Root, "local/old", null, null, null,
            null, null, null, null, tier, entity, null, Provenance()));
        Assert.True(started is not null, service.LastStartError);
        Assert.Equal(("local/old", tier), (started!.Model, started.QualityTier));
        return started;
    }

    private static async Task Settled(OpenCodeSessionService service, string id, string? outcome = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (service.GetSessionInfo(id) is not { Status: "Idle", LastTurnOutcome: { } ended } || (outcome ?? ended) != ended)
        {
            Assert.True(DateTime.UtcNow < deadline, "the turn did not end in 60 s");
            await Task.Delay(20);
        }
    }

    private static List<JsonObject> Calls(ProbeHarness probe, string method)
        => Directory.EnumerateFiles(Path.Combine(probe.CliDirectory, "captures"), "*.rpc")
            .SelectMany(file =>
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return new StreamReader(stream).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            })
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .Where(call => call["method"]?.GetValue<string>() == method).ToList();

    /// <summary>OpenCode's own history: the answer exists once the conversation was carried on.</summary>
    private sealed class AnswerAfterContinuation(ProbeHarness probe, IReadOnlyList<OpenCodeNativePart> before) : IOpenCodeNativeSessionReader
    {
        public OpenCodeNativeMessageVisibility GetMessageVisibility(string sessionId, string messageId)
            => OpenCodeNativeMessageVisibility.Visible;
        public IReadOnlyList<OpenCodeNativePart> GetCompletedAssistantParts(string sessionId)
            => Calls(probe, "session/prompt").Count < 2 ? before :
            [.. before, new("part-1", "message-1", "text", "42", null, null, null, null, null, false, DateTimeOffset.UtcNow, IsTerminalMessage: true)];
        public PromptCacheUsage? ReadPromptCache(string sessionId) => null;
    }

    private sealed class RefusedTier(string? model, Action? resolving = null) : IProviderQualityModeResolver
    {
        public bool TryResolveRequested(string qualityTier, string? preferredProvider, out ProviderQualityMode? resolved)
        {
            resolving?.Invoke();
            resolved = model is null || qualityTier != "deep" ? null : new("opencode", model, null, null, "deep");
            return resolved is not null;
        }
    }
}
