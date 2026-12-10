using System.Text.Json;
using RedCompute.App.Services;
using RedCompute.Core.Configuration;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed partial class TranscriptPagingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompactLiveAndHistoryOverlapKeepTheDurableIdentityAndOriginalWrites(bool completedPrefix)
    {
        await using var storage = await TranscriptMirrorOrderTests.FakeRedLeaf.Start();
        using var socket = new TranscriptMirrorOrderTests.FrameSocket();
        var pipeline = new SessionTranscriptPipeline(storage.StreamClient, socket.Broadcaster, (_, _) => { },
            null, new LiveSequences(), compactLive: true);
        var input = JsonSerializer.Serialize(new { file_path = "fixture.txt", content = new string('a', 220_000) });
        const string resultInput = """{"distinct":true}""";
        const string exactTurn = "voice:vs_dune:deleg_1:user";
        var resultText = "Error " + new string('b', 180_000);
        var call = new UnifiedStreamEvent
        {
            Type = "tool_use", ToolName = "Write", ToolInput = input, MessageId = "tool-write",
            MessageUid = "turn", Phase = "commentary", ParentToolUseId = "parent",
            OriginProvider = "codex", TurnOrigin = new TurnOrigin { Kind = "background-task", TaskId = "task-1" },
        };
        pipeline.HandleLiveEvent(Provider, SessionId, call);
        var volatileCall = Assert.Single(socket.Of("tool_use"));
        Assert.Equal("compact-v1", volatileCall.GetProperty("projection").GetString());
        Assert.False(volatileCall.TryGetProperty("toolInput", out _));
        Assert.False(volatileCall.TryGetProperty("toolInputRef", out _));
        Assert.False(volatileCall.TryGetProperty("id", out _));
        Assert.Equal("commentary", volatileCall.GetProperty("phase").GetString());
        Assert.Equal("task-1", volatileCall.GetProperty("turnOrigin").GetProperty("taskId").GetString());
        Assert.Equal("parent", volatileCall.GetProperty("parentToolUseId").GetString());
        Assert.Equal("codex", volatileCall.GetProperty("originProvider").GetString());
        Assert.Equal(input, call.ToolInput);
        Assert.Empty(storage.Data);

        var invoke = Snapshot("tool_use", input);
        var result = Snapshot("tool_result", resultInput);
        var final = Snapshot("text");
        if (completedPrefix)
        {
            // This path publishes a durable result only after the complete native prefix.
            pipeline.MirrorCompletedMessages([invoke, result, final]);
            pipeline.MirrorCompletedMessages([invoke, result, final]);
        }
        else
        {
            pipeline.MirrorMessages([invoke]);
            pipeline.HandleLiveEvent(Provider, SessionId, new UnifiedStreamEvent
            {
                Type = "tool_result", ToolInput = resultInput, ToolResult = resultText, Content = resultText,
                MessageId = call.MessageId, MessageUid = call.MessageUid, ParentToolUseId = call.ParentToolUseId,
                TurnId = exactTurn,
                Phase = call.Phase, OriginProvider = call.OriginProvider,
            });
            pipeline.MirrorMessages([result, final]);
        }

        var liveResult = Assert.Single(socket.Of("tool_result"));
        Assert.Equal("compact-v1", liveResult.GetProperty("projection").GetString());
        Assert.False(liveResult.TryGetProperty("toolResult", out _));
        Assert.False(liveResult.TryGetProperty("toolInput", out _));
        Assert.False(liveResult.TryGetProperty("content", out _));
        Assert.Equal("failed", liveResult.GetProperty("toolActivity").GetProperty("outcome").GetString());
        Assert.Equal(42, liveResult.GetProperty("toolResultRef").GetProperty("recordId").GetInt64());
        Assert.Equal(resultText.Length, liveResult.GetProperty("toolResultRef").GetProperty("length").GetInt64());
        Assert.Equal(42, liveResult.GetProperty("toolInputRef").GetProperty("recordId").GetInt64());
        Assert.Equal(42, liveResult.GetProperty("payloadRef").GetProperty("recordId").GetInt64());
        Assert.Equal(["tool_use:2", "tool_result:3", "text:4"], storage.Arrivals);
        var durable = storage.Data.ToArray();
        Assert.Equal(input, durable[0].GetProperty("tool_input").GetString());
        Assert.Equal(resultInput, durable[1].GetProperty("tool_input").GetString());
        Assert.Equal("tool-output", durable[1].GetProperty("payload_kind").GetString());
        Assert.Equal(exactTurn, durable[1].GetProperty("turn_id").GetString());
        Assert.Equal(resultText, Assert.Single(storage.PayloadBodies));

        using var handler = new PagingHandler(durable.Select((row, index) => new TestRecord(
            41 + index, Read(row, "message_uid"), Read(row, "content"), EventType: Read(row, "event_type")!,
            MessageId: Read(row, "message_id"), Epoch: Read(row, "epoch"), Sequence: row.GetProperty("sequence").GetInt64(),
            HasPayload: Read(row, "payload_kind") == "tool-output", ToolName: Read(row, "tool_name"),
            ToolInput: Read(row, "tool_input"), Phase: Read(row, "phase"), Provider: Read(row, "provider"))));
        var history = await ReadCompactAsync(CreateReader(handler), 1);
        Assert.Equal(3, history.Messages.Count);
        var historyCall = Assert.Single(history.Messages.Where(message => message.EventType == "tool_use"));
        Assert.Equal(volatileCall.GetProperty("messageId").GetString(), historyCall.MessageId);
        Assert.Equal(volatileCall.GetProperty("messageUid").GetString(), historyCall.MessageUid);
        Assert.Equal(41, historyCall.ToolInputRef!.RecordId);
        var historyResult = Assert.Single(history.Messages.Where(message => message.EventType == "tool_result"));
        Assert.Equal(liveResult.GetProperty("messageId").GetString(), historyResult.MessageId);
        Assert.Equal(liveResult.GetProperty("messageUid").GetString(), historyResult.MessageUid);
        Assert.Equal(liveResult.GetProperty("epoch").GetString(), historyResult.Epoch);
        Assert.Equal(liveResult.GetProperty("sequence").GetInt64(), historyResult.Sequence);
        Assert.Equal(42, historyResult.ToolResultRef!.RecordId);
        Assert.Equal(42, historyResult.ToolInputRef!.RecordId);
        Assert.Equal("final reply", history.Messages[^1].Content);

        AiMessageSnapshot Snapshot(string type, string? toolInput = null) => new()
        {
            Provider = Provider, OriginProvider = call.OriginProvider, SessionId = SessionId, Role = "assistant",
            EventType = type, MessageUid = call.MessageUid, ProviderPartId = type, Timestamp = DateTimeOffset.UnixEpoch,
            TurnId = exactTurn,
            MessageId = type == "text" ? "text-final" : call.MessageId,
            ParentToolUseId = call.ParentToolUseId, ToolInput = toolInput,
            ToolName = type == "tool_use" ? call.ToolName : null,
            ToolResult = type == "tool_result" ? resultText : null,
            Content = type == "text" ? "final reply" : null,
        };

        static string? Read(JsonElement element, string field) =>
            element.TryGetProperty(field, out var value) ? value.GetString() : null;
    }

    [Fact]
    public async Task CompactLiveGatePreservesControlAndOpaqueConfidentialEvents()
    {
        await using var storage = await TranscriptMirrorOrderTests.FakeRedLeaf.Start();
        using var legacy = new TranscriptMirrorOrderTests.FrameSocket();
        using var compact = new TranscriptMirrorOrderTests.FrameSocket();
        using var confidential = new TranscriptMirrorOrderTests.FrameSocket();
        Assert.False(new RedComputeConfig().CompactTranscriptLiveEnabled);
        var legacyPipe = new SessionTranscriptPipeline(storage.StreamClient, legacy.Broadcaster, (_, _) => { }, null, new LiveSequences());
        var compactPipe = new SessionTranscriptPipeline(storage.StreamClient, compact.Broadcaster, (_, _) => { }, null, new LiveSequences(), compactLive: true);
        var confidentialPipe = new SessionTranscriptPipeline(storage.StreamClient, confidential.Broadcaster, (_, _) => { },
            (_, _) => true, new LiveSequences(), compactLive: true);
        var ordinary = new UnifiedStreamEvent
        {
            Type = "tool_use", ToolName = "Read", ToolInput = """{"file_path":"fixture.txt","offset":7}""",
            MessageId = "read", MessageUid = "turn",
        };
        legacyPipe.HandleLiveEvent(Provider, SessionId, ordinary);
        var old = Assert.Single(legacy.Of("tool_use"));
        Assert.Equal(ordinary.ToolInput, old.GetProperty("toolInput").GetString());
        Assert.False(old.TryGetProperty("projection", out _));
        compactPipe.HandleLiveEvent(Provider, SessionId, ordinary);
        var file = Assert.Single(compact.Of("tool_use")).GetProperty("toolActivity").GetProperty("target");
        Assert.Equal("fixture.txt", file.GetProperty("path").GetString());
        Assert.Equal(7, file.GetProperty("line").GetInt32());

        confidentialPipe.HandleLiveEvent(Provider, SessionId, ordinary);
        Assert.Empty(confidential.Of("tool_use"));
        var invalidation = Assert.Single(confidential.Invalidations);
        Assert.Equal(SessionId, invalidation.GetProperty("sessionId").GetString());
        Assert.True(invalidation.GetProperty("confidential").GetBoolean());
        Assert.Equal(4, invalidation.EnumerateObject().Count());

        compactPipe.HandleLiveEvent(Provider, SessionId, new UnifiedStreamEvent
        {
            Type = "tool_use", ToolName = "AskUserQuestion", ToolInput = "{\"options\":[\"Pixel\"]}",
            MessageId = "ask", MessageUid = "turn",
        });
        compactPipe.HandleLiveEvent(Provider, SessionId, new UnifiedStreamEvent
        {
            Type = "question", RequestId = "ask-request", ToolName = "AskUserQuestion",
            ToolInput = "question-control-data", MessageId = "ask", MessageUid = "turn",
        });
        compactPipe.HandleLiveEvent(Provider, SessionId, new UnifiedStreamEvent
        {
            Type = "question", RequestId = "approval-request", Kind = "permission", ToolName = "Read",
            ToolInput = "approval-control-data", MessageId = "read", MessageUid = "turn",
        });
        compactPipe.HandleLiveEvent(Provider, SessionId, new UnifiedStreamEvent
        {
            Type = "tool_result", Content = "Selected Pixel", MessageId = "ask", MessageUid = "turn",
        });
        compactPipe.HandleLiveEvent(Provider, SessionId, new UnifiedStreamEvent
        {
            Type = "tool_result", Content = "Context compacted", MessageId = "compaction-fixture", MessageUid = "turn",
        });
        var ask = compact.Of("tool_use")[1];
        Assert.Equal("{\"options\":[\"Pixel\"]}", ask.GetProperty("toolInput").GetString());
        Assert.False(ask.TryGetProperty("projection", out _));
        var questions = compact.Of("question");
        Assert.Equal("question-control-data", questions[0].GetProperty("toolInput").GetString());
        Assert.Equal("approval-control-data", questions[1].GetProperty("toolInput").GetString());
        Assert.Equal("approval-request", questions[1].GetProperty("requestId").GetString());
        var results = compact.Of("tool_result");
        Assert.Equal(2, results.Count);
        Assert.All(results, frame =>
        {
            Assert.True(frame.TryGetProperty("payloadRef", out _));
            Assert.False(frame.TryGetProperty("toolResultRef", out _));
            Assert.False(frame.TryGetProperty("projection", out _));
        });
    }

    private sealed class LiveSequences : ITranscriptSequenceStore
    {
        private long _sequence;
        public TranscriptStamp Next(string provider, string sessionId) => new(Epoch, ++_sequence);
    }
}
