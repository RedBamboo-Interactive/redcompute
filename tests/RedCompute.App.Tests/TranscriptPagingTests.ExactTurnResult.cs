using Microsoft.AspNetCore.Builder;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.Core.Sessions;
using Xunit;

namespace RedCompute.App.Tests;

public sealed partial class TranscriptPagingTests
{
    [Fact]
    public async Task ExactReceiptReadsOnlyTheBoundCanonicalFinalDespiteLaterTurnsAndInterleavedRecords()
    {
        const string uid = "assistant-from-exact-turn";
        var handler = new PagingHandler([
            new(1, uid, "I will look.", Phase: "commentary", Sequence: 2),
            new(2, uid, "Second sentence.", Phase: "final_answer", Sequence: 7),
            new(3, "voice:direct:user", "Hello there.", Role: "user", Sequence: 4),
            new(4, "voice:direct:assistant", "Good to hear you.", Sequence: 5),
            new(5, "typed-input", "The next typed question", Role: "user", Sequence: 8),
            new(6, "typed-answer", $"This is a different answer mentioning {uid}.", Sequence: 9),
            new(7, uid, "First sentence. ", Phase: "final_answer", Sequence: 6),
            new(8, uid, "Tool log", EventType: "tool_result", Sequence: 3),
        ]);
        using var recovery = new SessionRecoveryTests.Fixture("completed");
        var item = await DeliverAsync(recovery, "voice-task");
        recovery.Store.CloseTurn(SessionId, new("Idle", "completed", SessionTurnOutcomes.Completed, DateTimeOffset.UtcNow, 0,
            Transcript: new(item.MessageUid, uid, new(2, SessionTurnTextProof.Hash("First sentence. Second sentence.")))));
        var later = await DeliverAsync(recovery, "later");
        recovery.Store.CloseTurn(SessionId, new("Idle", "completed", SessionTurnOutcomes.Completed, DateTimeOffset.UtcNow, 0,
            Transcript: new(later.MessageUid, "typed-answer", new(1, SessionTurnTextProof.Hash($"This is a different answer mentioning {uid}.")))));
        await using var app = MapQueueApp(handler, recovery);

        var ordinary = await InvokeAsync(app, "input-queue/{itemId}", "", queueItemId: item.Id);
        Assert.Equal(200, ordinary.Status);
        Assert.False(ordinary.Json.TryGetProperty("turnResult", out _));
        Assert.Equal(0, handler.RawRequests);

        var denied = await InvokeAsync(app, "input-queue/{itemId}", "?includeTurnResult=true",
            subject: "someone-else", queueItemId: item.Id);
        Assert.Equal(403, denied.Status);
        Assert.Equal(0, handler.RawRequests);

        var receipt = await InvokeAsync(app, "input-queue/{itemId}", "?includeTurnResult=true", queueItemId: item.Id);
        Assert.Equal(200, receipt.Status);
        var result = receipt.Json.GetProperty("turnResult");
        Assert.Equal(item.MessageUid, result.GetProperty("turnId").GetString());
        Assert.Equal("completed", result.GetProperty("state").GetString());
        Assert.Equal("First sentence. Second sentence.", result.GetProperty("content").GetString());
        Assert.Equal(uid, Assert.Single(result.GetProperty("messageUids").EnumerateArray()).GetString());
        Assert.Equal(1, handler.RawRequests);
        Assert.Equal(uid, Assert.Single(handler.RecordSearches));
    }

    [Fact]
    public async Task ExactReceiptChecksCanonicalSessionAccessBeforeReadingText()
    {
        const string uid = "confidential-answer";
        const string text = "Confidential fixture reply.";
        var handler = new PagingHandler([new(1, uid, text, Phase: "final_answer")])
        {
            Confidential = true,
            OwnerAgentId = "different-agent",
        };
        using var recovery = new SessionRecoveryTests.Fixture("completed");
        var item = await DeliverAsync(recovery, "voice-task");
        recovery.Store.CloseTurn(SessionId, new("Idle", "completed", SessionTurnOutcomes.Completed, DateTimeOffset.UtcNow, 0,
            Transcript: new(item.MessageUid, uid, new(1, SessionTurnTextProof.Hash(text)))));
        await using var app = MapQueueApp(handler, recovery);

        var receipt = await InvokeAsync(app, "input-queue/{itemId}", "?includeTurnResult=true", caller: "agent", queueItemId: item.Id);
        Assert.Equal(200, receipt.Status);
        var result = receipt.Json.GetProperty("turnResult");
        Assert.Equal("unavailable", result.GetProperty("state").GetString());
        Assert.Null(result.GetProperty("content").GetString());
        Assert.Empty(result.GetProperty("messageUids").EnumerateArray());
        Assert.Equal(0, handler.RawRequests);
    }

    [Theory]
    [InlineData("awaiting_checkpoint", "pending")]
    [InlineData("wrong_text", "unavailable")]
    [InlineData("no_proof", "unavailable")]
    [InlineData(SessionTurnOutcomes.Interrupted, "interrupted")]
    [InlineData(SessionTurnOutcomes.Failed, "failed")]
    public async Task OnlyACompleteVerifiedExactResultCanRevealText(string fixture, string expected)
    {
        const string uid = "exact-answer";
        var handler = new PagingHandler([new(1, uid, "Only one canonical part.", Phase: "final_answer")]);
        using var recovery = new SessionRecoveryTests.Fixture("completed");
        var item = await DeliverAsync(recovery, "voice-task");
        var outcome = fixture is SessionTurnOutcomes.Interrupted or SessionTurnOutcomes.Failed
            ? fixture : SessionTurnOutcomes.Completed;
        var proof = fixture == "no_proof" ? null
            : new SessionTurnTextProof(fixture == "awaiting_checkpoint" ? 2 : 1, SessionTurnTextProof.Hash("Different text."));
        recovery.Store.CloseTurn(SessionId, new("Idle", null, outcome, DateTimeOffset.UtcNow, 0,
            Transcript: new(item.MessageUid, uid, proof)));
        await using var app = MapQueueApp(handler, recovery);

        var receipt = await InvokeAsync(app, "input-queue/{itemId}", "?includeTurnResult=true", queueItemId: item.Id);
        var result = receipt.Json.GetProperty("turnResult");
        Assert.Equal(expected, result.GetProperty("state").GetString());
        Assert.Null(result.GetProperty("content").GetString());
        Assert.Equal(uid, Assert.Single(result.GetProperty("messageUids").EnumerateArray()).GetString());
        Assert.Equal(fixture is "awaiting_checkpoint" or "wrong_text" ? 1 : 0, handler.RawRequests);
    }

    [Fact]
    public async Task Draft_requires_an_opted_in_receipt_for_the_owned_active_voice_turn()
    {
        const string promptUid = "voice:call:delegation:user";
        using var recovery = new SessionRecoveryTests.Fixture("completed");
        var item = await DeliverAsync(recovery, promptUid);
        var drafts = new VoiceAnswerDrafts();
        drafts.Observe(SessionId, new UnifiedStreamEvent
        {
            Type = "text", TurnId = promptUid, MessageId = "answer", IsPartial = true,
            Content = "This paragraph is complete.\n\nThe unfinished part", Phase = "final_answer",
            Epoch = "epoch", Sequence = 1,
        });
        await using var app = MapQueueApp(new PagingHandler([]), recovery, drafts);

        const string query = "?includeTurnResult=true&includeVoiceDraft=true";
        var ordinary = await InvokeAsync(app, "input-queue/{itemId}", "?includeTurnResult=true", queueItemId: item.Id);
        Assert.False(ordinary.Json.TryGetProperty("voiceDraft", out _));
        var owned = await InvokeAsync(app, "input-queue/{itemId}", query, queueItemId: item.Id);
        Assert.Equal("This paragraph is complete.", owned.Json.GetProperty("voiceDraft").GetString());
        Assert.Null(owned.Json.GetProperty("turnResult").GetProperty("content").GetString());
        var denied = await InvokeAsync(app, "input-queue/{itemId}", query, subject: "someone-else", queueItemId: item.Id);
        Assert.Equal(403, denied.Status);
        Assert.False(denied.Json.TryGetProperty("voiceDraft", out _));
    }

    private static async Task<SessionInputQueueItem> DeliverAsync(SessionRecoveryTests.Fixture recovery, string uid)
    {
        var item = (await recovery.Store.EnqueueAsync(recovery.Submission(uid) with { SessionId = SessionId })).Item;
        var lease = await recovery.Store.ClaimBatchAsync(SessionId, "lease", TimeSpan.FromSeconds(20));
        await recovery.Store.MarkDeliveredAsync(lease, item.MessageUid);
        recovery.Store.MarkTurnActive(SessionId);
        return item;
    }

    private static WebApplication MapQueueApp(PagingHandler handler, SessionRecoveryTests.Fixture recovery,
        VoiceAnswerDrafts? drafts = null)
    {
        recovery.Runtime.Info = new()
        {
            Id = SessionId, Provider = "test", ProjectName = "Test", ProjectPath = ".", UserId = "owner",
            Status = SessionStatus.Idle,
        };
        var app = WebApplication.CreateSlimBuilder().Build();
        UnifiedSessionEndpoints.Map(new EndpointRegistry(app), recovery.Registry, null!, (_, _) => { },
            recovery.Config, redLeafReader: CreateReader(handler), attachmentStore: recovery.Attachments,
            inputQueue: recovery.Service(), voiceDrafts: drafts);
        return app;
    }
}
