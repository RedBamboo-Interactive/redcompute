using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Sessions;
using Xunit;
using Xunit.Abstractions;

namespace RedCompute.App.Tests;

public sealed partial class TranscriptPagingTests(ITestOutputHelper output)
{
    private const string PosterUid = "synthetic-poster-turn";
    private const string FinalText = "Synthetic poster work finished.";
    private const int FragmentChars = 192_068;
    private const string Provider = "opencode";
    private const string History = "transcript-page";
    private const string CompactHistory = "transcript-page/compact";
    private static string Epoch => TranscriptOrdering.Epoch(Provider, SessionId);

    [Theory]
    [InlineData(1, "before", 100)]
    [InlineData(1, "after", 100)]
    [InlineData(500, "before", 100)]
    [InlineData(500, "after", 100)]
    [InlineData(500, "newest", 0)]
    public async Task CompactPosterReplayPreservesAllAssociationsAndLegacyControls(int limit, string direction, int padding)
    {
        var rows = PosterRows(FragmentChars, padding);
        var poster = rows.Where(row => row.MessageUid == PosterUid).ToArray();
        Assert.Equal(411, poster.Length);
        Assert.Equal(38_808_361, poster.Sum(row => Encoding.UTF8.GetByteCount(row.ToolInput ?? "")));
        long? before = direction == "before"
            ? limit == 1 ? rows.First(row => row.MessageUid == "later-turn").Id : rows[^1].Id
            : null;
        long? after = direction == "after"
            ? limit == 1 ? rows.Last(row => row.MessageUid == "earlier-turn").Id : rows[0].Id
            : null;

        using var handler = new PagingHandler(rows) { CompactBatchLimit = 13 };
        var reader = CreateReader(handler);
        var page = await ReadCompactAsync(reader, limit, before, after);
        var mapped = page.Messages.Where(message => message.MessageUid == PosterUid).ToArray();
        Assert.Equal(poster.Select(record => record.Id), mapped.Select(record => record.Id));
        Assert.Equal(FinalText, mapped[^1].Content);
        for (var index = 0; index < 410; index += 2)
        {
            var call = mapped[index];
            var result = mapped[index + 1];
            Assert.Equal("tool_use", call.EventType);
            Assert.Equal("tool_result", result.EventType);
            Assert.Equal(call.MessageId, result.MessageId);
            Assert.Equal(new TranscriptFieldRef(call.Id, "arguments", "available"), call.ToolInputRef);
            Assert.Equal(new TranscriptFieldRef(result.Id, "result", "available"), result.ToolResultRef);
            Assert.Null(call.ToolInput);
            Assert.Null(result.ToolResult);
        }

        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(reader, recovery);
        var compact = await InvokeAsync(app, CompactHistory, PageQuery(limit, before, after, compact: true));
        Assert.Equal(200, compact.Status);
        Assert.InRange(compact.Bytes.Length, 1, 512 * 1024);
        Assert.DoesNotContain(new string('A', 32), Encoding.UTF8.GetString(compact.Bytes));
        var metadata = compact.Json.GetProperty("page");
        Assert.Equal("compact-v1", metadata.GetProperty("projection").GetString());
        Assert.Equal(direction, metadata.GetProperty("direction").GetString());
        Assert.True(metadata.GetProperty("boundaryComplete").GetBoolean());
        Assert.Equal(page.HasEarlier, metadata.GetProperty("hasEarlier").GetBoolean());
        Assert.Equal(page.HasLater, metadata.GetProperty("hasLater").GetBoolean());
        Assert.Equal(page.Messages[0].Sequence, metadata.GetProperty("fromSequence").GetInt64());
        Assert.Equal(page.Messages[^1].Sequence, metadata.GetProperty("throughSequence").GetInt64());
        Assert.Equal(page.Messages.Select(message => message.Id),
            compact.Json.GetProperty("messages").EnumerateArray().Select(message => message.GetProperty("id").GetInt64()));
        Assert.Equal(0, handler.RawRequests);
        Assert.True(handler.CompactRequests > 30);
        Assert.InRange(handler.LargestCompactBatchBytes, 1, 24 * 1024);
        output.WriteLine($"{direction} limit={limit} compactResponseBytes={compact.Bytes.Length} " +
            $"maxRedLeafBatchBytes={handler.LargestCompactBatchBytes}, batches={handler.CompactRequests}");

        if (direction != "newest")
        {
            var rejected = await Assert.ThrowsAsync<TranscriptPageTooLargeException>(() =>
                reader.GetTranscriptPageAsync(EntityId, SessionId, limit, before, after));
            Assert.True(rejected.InlineBytes > RedLeafSessionReader.MaxTranscriptBoundaryBytes);
            var legacy = await InvokeAsync(app, History, PageQuery(limit, before, after, compact: false));
            Assert.Equal(413, legacy.Status);
            Assert.Equal("transcript_message_too_large", legacy.Json.GetProperty("error").GetString());
            Assert.False(legacy.Json.TryGetProperty("messages", out _));
        }
        else
        {
            var legacy = await reader.GetTranscriptPageAsync(EntityId, SessionId, limit, null, null);
            Assert.Equal(rows.Count, legacy.Messages.Count);
            Assert.Equal(38_808_361, legacy.Messages.Sum(message => Encoding.UTF8.GetByteCount(message.ToolInput ?? "")));
            Assert.Equal(FinalText, legacy.Messages[^2].Content);
            var raw = await InvokeAsync(app, History, PageQuery(limit, null, null, compact: false));
            Assert.Equal(200, raw.Status);
            Assert.False(raw.Json.GetProperty("page").TryGetProperty("projection", out _));
            Assert.True(raw.Bytes.Length > RedLeafSessionReader.MaxTranscriptBoundaryBytes);
        }
    }

    [Fact]
    public async Task CompactCoalescesCinderwakeShapeBeforeCountingAndKeepsRawCursorEdges()
    {
        const int legacyThinkingRows = 13_489;
        const int pairs = 2_236;
        const int turns = 273;
        var rows = new List<TestRecord>();
        for (var run = 0; run < turns; run++)
        {
            for (var i = run; i < legacyThinkingRows; i += turns)
                rows.Add(Thinking(rows.Count + 1, "cinderwake", "t", epoch: Epoch));
            for (var i = run; i < pairs; i += turns)
            {
                rows.Add(new(rows.Count + 1, "cinderwake", null, EventType: "tool_use", MessageId: $"tool-{i}", Epoch: Epoch));
                rows.Add(new(rows.Count + 1, "cinderwake", "ok", EventType: "tool_result", MessageId: $"tool-{i}", Epoch: Epoch));
            }
        }
        while (rows.Count < 18_038)
            rows.Add(new(rows.Count + 1, "cinderwake", "text", Epoch: Epoch));
        using var handler = new PagingHandler(rows) { CompactBatchLimit = 37 };
        var page = await ReadCompactAsync(CreateReader(handler), 1);
        Assert.Equal(4_822, page.Messages.Count);
        Assert.Equal(legacyThinkingRows, page.Messages.Where(message => message.EventType == "thinking").Sum(message => message.Content!.Length));
        Assert.Equal((1L, 18_038L), (page.OldestRecordId, page.NewestRecordId));
        Assert.False(page.HasEarlier);
        Assert.False(page.HasLater);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompactByteStopDefersCompleteGroupAndCursorReachesIt(bool ascending)
    {
        using var handler = new PagingHandler([
            new(1, "anchor", "anchor", Epoch: Epoch),
            new(2, "first", new string('x', 400), Epoch: Epoch),
            new(3, "first", new string('x', 400), Epoch: Epoch),
            new(4, "second", new string('y', 400), Epoch: Epoch),
            new(5, "second", new string('y', 400), Epoch: Epoch),
        ]) { CompactBatchLimit = 1 };
        var reader = CreateReader(handler);
        var first = await ReadCompactAsync(reader, 500, after: ascending ? 1 : null, budget: 1500);
        Assert.Equal(ascending ? new long[] { 2, 3 } : [4, 5], first.Messages.Select(message => message.Id));
        Assert.True(ascending ? first.HasLater : first.HasEarlier);
        var next = await ReadCompactAsync(reader, 500, before: ascending ? null : first.OldestRecordId,
            after: ascending ? first.NewestRecordId : null, budget: 1500);
        Assert.Equal(ascending ? new long[] { 4, 5 } : [2, 3], next.Messages.Select(message => message.Id));
        if (ascending)
        {
            Assert.False(next.HasLater);
        }
        else
        {
            Assert.True(next.HasEarlier);
            var oldest = await ReadCompactAsync(reader, 500, before: next.OldestRecordId, budget: 1500);
            Assert.Equal(1, Assert.Single(oldest.Messages).Id);
            Assert.False(oldest.HasEarlier);
        }
    }

    [Theory]
    [InlineData(false, "text")]
    [InlineData(true, "text")]
    [InlineData(false, "thinking")]
    [InlineData(true, "thinking")]
    public async Task CompactDefersOversizedGroupUntilItStartsThePage(bool ascending, string eventType)
    {
        var large = new string('x', 9 * 1024 * 1024);
        using var handler = new PagingHandler([
            new(1, "oldest", "oldest", Epoch: Epoch),
            new(2, "older-1", "older-1", Epoch: Epoch),
            new(3, "older-2", "older-2", Epoch: Epoch),
            new(4, "oversized", large, EventType: eventType, Epoch: Epoch),
            new(5, "oversized", large, EventType: eventType, Epoch: Epoch),
            new(6, "newer-1", "newer-1", Epoch: Epoch),
            new(7, "newer-2", "newer-2", Epoch: Epoch),
            new(8, "newest", "newest", Epoch: Epoch),
        ]) { CompactBatchLimit = 1 };
        var reader = CreateReader(handler);
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(reader, recovery);
        var first = await InvokeAsync(app, CompactHistory,
            PageQuery(500, before: ascending ? null : 8, after: ascending ? 1 : null, compact: true));
        Assert.Equal(200, first.Status);
        var expectedIds = ascending ? new long[] { 2, 3 } : [6, 7];
        Assert.Equal(expectedIds, first.Json.GetProperty("messages").EnumerateArray()
            .Select(message => message.GetProperty("id").GetInt64()));
        var page = first.Json.GetProperty("page");
        Assert.True(page.GetProperty("boundaryComplete").GetBoolean());
        Assert.True(page.GetProperty("hasEarlier").GetBoolean());
        Assert.True(page.GetProperty("hasLater").GetBoolean());
        Assert.Equal(expectedIds[0], page.GetProperty("fromSequence").GetInt64());
        Assert.Equal(expectedIds[^1], page.GetProperty("throughSequence").GetInt64());

        var cursor = page.GetProperty(ascending ? "newestCursor" : "oldestCursor").GetString()!;
        var edge = ascending ? TranscriptPageCursorEdge.Newest : TranscriptPageCursorEdge.Oldest;
        Assert.Equal(ascending ? expectedIds[^1] : expectedIds[0],
            TranscriptPageCursorCodec.Decode(cursor, SessionId, Epoch, edge, compact: true).RecordId);
        var continuation = await InvokeAsync(app, CompactHistory, $"?limit=500&{(ascending ? "after" : "before")}={cursor}");
        Assert.Equal(413, continuation.Status);
        Assert.Equal("transcript_message_too_large", continuation.Json.GetProperty("error").GetString());
        Assert.False(continuation.Json.TryGetProperty("messages", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompactAcceptsOneWideProjectedRecordAndUsesExplicitContinuation(bool ascending)
    {
        var wide = new string('t', 2 * 1024 * 1024);
        using var handler = new PagingHandler([
            new(1, "older", "older", Epoch: Epoch),
            new(2, "wide", wide, Epoch: Epoch),
            new(3, "newer", "newer", Epoch: Epoch),
        ]) { CompactBatchLimit = 1 };
        var page = await ReadCompactAsync(CreateReader(handler), 500, before: ascending ? null : 3, after: ascending ? 1 : null);
        Assert.Equal(ascending ? new long[] { 2, 3 } : [1, 2], page.Messages.Select(message => message.Id));
        Assert.Equal(wide, page.Messages.Single(message => message.Id == 2).Content);
        Assert.True(handler.LargestCompactBatchBytes > 2 * 1024 * 1024);
    }

    [Theory]
    [InlineData("""{"items":[],"count":0,"hasMore":false}""")]
    [InlineData("""{"projectionVersion":2,"items":[],"count":0,"hasMore":false}""")]
    [InlineData("""{"projectionVersion":1,"items":[],"count":0}""")]
    [InlineData("""{"projectionVersion":1,"items":[],"count":0,"hasMore":"false"}""")]
    [InlineData("""{"projectionVersion":1,"items":[],"count":0,"hasMore":true}""")]
    [InlineData("""{"projectionVersion":1,"items":[],"count":1,"hasMore":false}""")]
    public async Task CompactRejectsMissingProfileOrContradictoryContinuation(string body)
    {
        using var handler = new PagingHandler([])
        {
            CompactResponse = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            },
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadCompactAsync(CreateReader(handler), 500));
        Assert.Equal(0, handler.RawRequests);
    }

    [Fact]
    public async Task CompactRejectsStorageOverTheCeilingOrWideMultiRecordBatches()
    {
        using var overCeiling = new PagingHandler([])
        {
            CompactResponse = () =>
            {
                var response = Bytes([]);
                response.Content.Headers.ContentLength = 16 * 1024 * 1024 + 1;
                return response;
            },
        };
        var ceiling = await Assert.ThrowsAsync<InvalidDataException>(() => ReadCompactAsync(CreateReader(overCeiling), 500));
        Assert.Contains("transport budget", ceiling.Message);

        var wide = new string('t', 600 * 1024);
        using var multi = new PagingHandler([new(1, "older", wide, Epoch: Epoch), new(2, "newer", wide, Epoch: Epoch)]);
        var batch = await Assert.ThrowsAsync<InvalidDataException>(() => ReadCompactAsync(CreateReader(multi), 500));
        Assert.Contains("invalid compact transcript batch", batch.Message);
    }

    [Fact]
    public async Task CompactCursorSignatureProfileSessionAndEpochAreChecked()
    {
        using var handler = new PagingHandler([Record(1, "turn")]);
        var reader = CreateReader(handler);
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(reader, recovery);
        var legacy = PageQuery(1, 1, null, compact: false);
        Assert.Equal(409, (await InvokeAsync(app, CompactHistory, legacy)).Status);
        var good = PageQuery(1, 1, null, compact: true);
        Assert.Equal(409, (await InvokeAsync(app, History, good)).Status);
        var token = good[(good.LastIndexOf('=') + 1)..];
        var signatureStart = token.IndexOf('.') + 1;
        var changed = token[..signatureStart] + (token[signatureStart] == 'A' ? 'B' : 'A') + token[(signatureStart + 1)..];
        Assert.Equal(400, (await InvokeAsync(app, CompactHistory, $"?before={changed}")).Status);
        Assert.Equal(409, (await InvokeAsync(app, CompactHistory, $"?after={token}")).Status);
        var wrongSession = TranscriptPageCursorCodec.Encode(new("other", Epoch, 1, TranscriptPageCursorEdge.Oldest), compact: true);
        Assert.Equal(409, (await InvokeAsync(app, CompactHistory, $"?before={wrongSession}")).Status);
        var badEpoch = TranscriptPageCursorCodec.Encode(new(SessionId, "old", 1, TranscriptPageCursorEdge.Oldest), compact: true);
        Assert.Equal(409, (await InvokeAsync(app, CompactHistory, $"?before={badEpoch}")).Status);
        Assert.Equal(0, handler.CompactRequests);
        Assert.Equal(0, handler.RawRequests);
        var empty = await InvokeAsync(app, CompactHistory, good);
        Assert.Equal(200, empty.Status);
        Assert.Empty(empty.Json.GetProperty("messages").EnumerateArray());
        Assert.True(empty.Json.GetProperty("page").GetProperty("hasLater").GetBoolean());
    }

    [Theory]
    [InlineData(CompactHistory)]
    [InlineData(History)]
    public async Task AroundStartsAtTheMessageAndItsCursorsReadOnBothWays(string route)
    {
        var rows = Enumerable.Range(1, 9)
            .Select(id => new TestRecord(id, $"turn-{(id + 1) / 2}", $"text {id}", Role: id % 2 == 1 ? "user" : "assistant", Epoch: Epoch))
            .ToList();
        using var handler = new PagingHandler(rows);
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(CreateReader(handler), recovery);
        static long[] Ids(Reply reply) => reply.Json.GetProperty("messages").EnumerateArray()
            .Select(message => message.GetProperty("id").GetInt64()).ToArray();

        var opened = await InvokeAsync(app, route, "?limit=2&around=turn-3");
        Assert.Equal(200, opened.Status);
        Assert.Equal([5, 6], Ids(opened));
        var page = opened.Json.GetProperty("page");
        Assert.Equal("around", page.GetProperty("direction").GetString());
        Assert.True(page.GetProperty("hasEarlier").GetBoolean());
        Assert.True(page.GetProperty("hasLater").GetBoolean());

        var later = await InvokeAsync(app, route, $"?limit=2&after={page.GetProperty("newestCursor").GetString()}");
        Assert.Equal([7, 8], Ids(later));
        var earlier = await InvokeAsync(app, route, $"?limit=2&before={page.GetProperty("oldestCursor").GetString()}");
        Assert.Equal([3, 4], Ids(earlier));

        var first = await InvokeAsync(app, route, "?limit=2&around=turn-1");
        Assert.Equal([1, 2], Ids(first));
        Assert.False(first.Json.GetProperty("page").GetProperty("hasEarlier").GetBoolean());

        var unknown = await InvokeAsync(app, route, "?around=elsewhere");
        Assert.Equal(404, unknown.Status);
        Assert.Equal("message_not_found", unknown.Json.GetProperty("error").GetString());
        var both = await InvokeAsync(app, route, $"?around=turn-1&after={page.GetProperty("newestCursor").GetString()}");
        Assert.Equal(400, both.Status);
    }

    [Fact]
    public async Task AroundIsDeniedBeforeTheMessageIsLookedUp()
    {
        using var handler = new PagingHandler([Record(1, "turn")]) { Confidential = true };
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(CreateReader(handler), recovery);
        var denied = await InvokeAsync(app, CompactHistory, "?around=elsewhere", subject: "stranger");
        Assert.Equal("not_found", denied.Json.GetProperty("error").GetString());
        Assert.Equal(0, handler.RawRequests);
    }

    [Fact]
    public async Task CompactDetailServesExactSlicesAndDownloadAndKeepsMediaAndSettledQuestionPayloads()
    {
        var arguments = Encoding.UTF8.GetBytes("""{"input":"héllo \"ƒ\""}""");
        var result = Encoding.UTF8.GetBytes("legacy result");
        var answer = Encoding.UTF8.GetBytes("... \"Choose\"=\"Pixel\". ...");
        var media = new byte[] { 137, 80, 78, 71 };
        var requests = new List<string>();
        using var handler = new PagingHandler([
            new(1, "turn", null, EventType: "tool_use", ToolName: "Write", ToolInput: Encoding.UTF8.GetString(arguments), Epoch: Epoch),
            new(2, "turn", "legacy result", EventType: "tool_result", ToolInput: "", Epoch: Epoch),
            new(3, "turn", null, EventType: "tool_use", ToolName: "AskUserQuestion", ToolInput: """{"questions":[]}""", Epoch: Epoch, MessageId: "ask"),
            new(4, "turn", null, EventType: "tool_result", HasPayload: true, Epoch: Epoch, MessageId: "ask"),
            new(5, "turn", "image marker", EventType: "image", HasPayload: true, Epoch: Epoch),
            new(6, "turn", "", EventType: "tool_result", Epoch: Epoch),
            new(7, "turn", null, EventType: "tool_result", ToolName: "Read", HasPayload: true, Epoch: Epoch,
                Activity: new { target = new { path = "fixture.txt", line = 5 }, outcome = "failed" }),
            new(8, "turn", null, EventType: "tool_result", ToolName: "Read", HasPayload: true, Epoch: Epoch, PayloadAvailable: false),
            new(9, "turn", "", EventType: "tool_result", ToolName: "Read", HasPayload: true, Epoch: Epoch, PayloadAvailable: false),
        ])
        {
            Detail = (request, _) =>
            {
                var uri = request.RequestUri!;
                var suffix = uri.AbsolutePath["/api/streams/session-messages/records/".Length..];
                requests.Add(suffix);
                if (suffix == "4/payload") return Task.FromResult(Bytes(answer));
                if (suffix == "5/payload") return Task.FromResult(Bytes(media));
                var query = ParseQuery(uri);
                Assert.Equal(EntityId, query["entity_id"]);
                return Task.FromResult(suffix switch
                {
                    "1/fields/arguments" when query.ContainsKey("download") => Bytes(arguments),
                    "1/fields/arguments" => Slice(arguments, request),
                    "2/fields/result" => Slice(result, request),
                    "2/fields/arguments" when query.ContainsKey("download") => Bytes([]),
                    "2/fields/arguments" => Unsatisfied(0),
                    "6/fields/result" => new HttpResponseMessage(HttpStatusCode.Gone),
                    "7/fields/result" => Slice(result, request),
                    "8/fields/result" => new HttpResponseMessage(HttpStatusCode.Gone),
                    "9/fields/result" => Unsatisfied(0),
                    _ => throw new InvalidOperationException(suffix),
                });
            },
        };
        var reader = CreateReader(handler);
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(reader, recovery);
        var page = await InvokeAsync(app, CompactHistory, "?limit=1");
        var messages = page.Json.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Empty(requests);
        Assert.Equal("available", messages[1].GetProperty("toolInputRef").GetProperty("state").GetString());
        Assert.Equal("""{"questions":[]}""", messages[2].GetProperty("toolInput").GetString());
        Assert.False(messages[3].TryGetProperty("toolResultRef", out _));
        Assert.Equal(4, messages[3].GetProperty("payloadRef").GetProperty("recordId").GetInt64());
        Assert.Equal("image marker", messages[4].GetProperty("content").GetString());
        Assert.True(messages[5].TryGetProperty("toolResultRef", out _));
        Assert.Equal(7, messages[6].GetProperty("toolResultRef").GetProperty("recordId").GetInt64());
        Assert.Equal(7, messages[6].GetProperty("payloadRef").GetProperty("recordId").GetInt64());
        var facts = messages[6].GetProperty("toolActivity");
        Assert.Equal("fixture.txt", facts.GetProperty("target").GetProperty("path").GetString());
        Assert.Equal(5, facts.GetProperty("target").GetProperty("line").GetInt32());
        Assert.Equal("failed", facts.GetProperty("outcome").GetString());
        Assert.Equal("expired", messages[7].GetProperty("toolResultRef").GetProperty("state").GetString());
        Assert.Equal("available", messages[8].GetProperty("toolResultRef").GetProperty("state").GetString());

        var preview = await InvokeAsync(app, "arguments", $"?epoch={Epoch}", 1, "bytes=4-9");
        Assert.Equal(206, preview.Status);
        Assert.Equal(arguments[4..10], preview.Bytes);
        Assert.Equal($"bytes 4-9/{arguments.Length}", preview.Headers.ContentRange.ToString());
        Assert.Equal("text/plain; charset=utf-8", preview.Headers.ContentType.ToString());
        Assert.Equal("private, no-store", preview.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", preview.Headers.XContentTypeOptions.ToString());

        var download = await InvokeAsync(app, "arguments", $"?epoch={Epoch}&download=true", 1);
        Assert.Equal(200, download.Status);
        Assert.Equal(arguments, download.Bytes);
        Assert.Equal("attachment; filename=\"tool-arguments-1.txt\"", download.Headers.ContentDisposition.ToString());
        var empty = await InvokeAsync(app, "arguments", $"?epoch={Epoch}&download=true", 2);
        Assert.Equal(200, empty.Status);
        Assert.Empty(empty.Bytes);
        Assert.Equal("0", empty.Headers.ContentLength.ToString());
        var emptyPreview = await InvokeAsync(app, "arguments", $"?epoch={Epoch}", 2, "bytes=0-31");
        Assert.Equal(416, emptyPreview.Status);
        Assert.Equal("bytes */0", emptyPreview.Headers.ContentRange.ToString());
        Assert.Equal("transcript_field_empty", emptyPreview.Json.GetProperty("error").GetString());
        var legacyResult = await InvokeAsync(app, "result", $"?epoch={Epoch}", 2, "bytes=0-32767");
        Assert.Equal(206, legacyResult.Status);
        Assert.Equal(result, legacyResult.Bytes);
        var expired = await InvokeAsync(app, "result", $"?epoch={Epoch}", 6, "bytes=0-31");
        Assert.Equal(410, expired.Status);
        Assert.Equal("transcript_field_expired", expired.Json.GetProperty("error").GetString());
        var output = await InvokeAsync(app, "result", $"?epoch={Epoch}", 7, "bytes=0-31");
        Assert.Equal(206, output.Status);
        Assert.Equal(result, output.Bytes);
        Assert.Equal(410, (await InvokeAsync(app, "result", $"?epoch={Epoch}", 8, "bytes=0-31")).Status);
        var inlineWins = await InvokeAsync(app, "result", $"?epoch={Epoch}", 9, "bytes=0-31");
        Assert.Equal(416, inlineWins.Status);
        Assert.Equal("transcript_field_empty", inlineWins.Json.GetProperty("error").GetString());
        Assert.Equal(answer, (await InvokeAsync(app, "output", "", 4)).Bytes);
        Assert.Equal(media, (await InvokeAsync(app, "output", "", 5)).Bytes);
    }

    [Fact]
    public async Task CompactDetailAuthorizesBeforeLookingUpFieldsAndExcludesLateRollbackRecords()
    {
        var view = new TranscriptEpochView("rotated", 9, [(2L, 9L)]);
        var selected = new List<string>();
        using var handler = new PagingHandler([
            new(1, "kept", null, EventType: "tool_use", ToolInput: "retained", Epoch: Epoch, Sequence: 1),
            new(3, "late-rollback", null, EventType: "tool_use", ToolInput: "removed", Epoch: Epoch, Sequence: 3),
        ])
        {
            Confidential = true,
            Detail = (request, _) =>
            {
                selected.Add(request.RequestUri!.AbsolutePath);
                return Task.FromResult(Slice(Encoding.UTF8.GetBytes("retained"), request));
            },
        };
        var reader = CreateReader(handler, sequences: new TestEpochStore(view));
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(reader, recovery);
        var foreign = await InvokeAsync(app, "arguments", "?epoch=wrong", 1, "broken", subject: "foreign");
        Assert.Equal(404, foreign.Status);
        handler.OwnerAgentId = "other-agent";
        var wrongAgent = await InvokeAsync(app, "arguments", "?epoch=wrong", 1, "broken", caller: "agent");
        Assert.Equal(404, wrongAgent.Status);
        Assert.Equal(0, handler.CompactRequests);
        handler.OwnerAgentId = "worker-entity";
        Assert.Equal(409, (await InvokeAsync(app, "arguments", $"?epoch={Epoch}", 1, "bytes=0-31", caller: "agent")).Status);
        Assert.Equal(0, handler.CompactRequests);
        Assert.Equal(404, (await InvokeAsync(app, "arguments", "?epoch=rotated", 3, "bytes=0-31", caller: "agent")).Status);
        Assert.Equal(404, (await InvokeAsync(app, "arguments", "?epoch=rotated", 2, "bytes=0-31", caller: "agent")).Status);
        Assert.Equal(404, (await InvokeAsync(app, "result", "?epoch=rotated", 1, "bytes=0-31", caller: "agent")).Status);
        Assert.Empty(selected);

        var page = await InvokeAsync(app, CompactHistory, "?limit=1", caller: "agent");
        Assert.Equal(200, page.Status);
        var message = Assert.Single(page.Json.GetProperty("messages").EnumerateArray());
        Assert.Equal(1, message.GetProperty("id").GetInt64());
        Assert.Equal("rotated", message.GetProperty("epoch").GetString());
        Assert.False(page.Json.GetProperty("page").GetProperty("hasLater").GetBoolean());
        Assert.Equal(206, (await InvokeAsync(app, "arguments", "?epoch=rotated", 1, "bytes=0-31", caller: "agent")).Status);
        handler.OwnerAgentId = "new-owner";
        Assert.Equal(404, (await InvokeAsync(app, "arguments", "?epoch=rotated", 1, "bytes=0-31", caller: "agent")).Status);
        Assert.Equal("/api/streams/session-messages/records/1/fields/arguments", Assert.Single(selected));
    }

    [Fact]
    public async Task CompactPreviewRejectsInvalidRangesAndUntrustedUpstreamBodies()
    {
        var detailCount = 0;
        using var handler = new PagingHandler([new(1, "turn", null, EventType: "tool_use", ToolInput: "abcde", Epoch: Epoch)])
        {
            Detail = (_, _) => Task.FromResult(++detailCount == 1
                ? Bytes([1, 2, 3])
                : new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new MemoryStream([1, 2])),
                }),
        };
        var reader = CreateReader(handler);
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(reader, recovery);
        foreach (var range in new[] { null, "bytes=0-", "bytes=-9", "bytes=0-32768", "bytes=0-5,7-9" })
            Assert.Equal(416, (await InvokeAsync(app, "arguments", $"?epoch={Epoch}", 1, range)).Status);
        Assert.Equal(0, handler.CompactRequests);
        Assert.Equal(502, (await InvokeAsync(app, "arguments", $"?epoch={Epoch}", 1, "bytes=0-3")).Status);
        Assert.Equal(502, (await InvokeAsync(app, "arguments", $"?epoch={Epoch}", 1, "bytes=0-3")).Status);
        Assert.Equal(2, detailCount);
    }

    [Fact]
    public async Task CompactFieldForwardsRequestCancellationAndIncompleteCheckpointPreventsLookup()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new PagingHandler([new(1, "turn", null, EventType: "tool_use", ToolInput: "abcde", Epoch: Epoch)])
        {
            Detail = async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("Expected cancellation");
            },
        };
        var checkpoints = new TranscriptCheckpointCoordinator();
        var reader = CreateReader(handler, checkpoints);
        Assert.Throws<IOException>(() => checkpoints.Write(SessionId, () => throw new IOException("write failed")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadCompactAsync(reader, 1));
        Assert.Equal(0, handler.CompactRequests);
        checkpoints.Write(SessionId, () => { });
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        await using var app = MapTranscriptApp(reader, recovery);
        using var cancel = new CancellationTokenSource();
        var active = InvokeAsync(app, "arguments", $"?epoch={Epoch}", 1, "bytes=0-3", ct: cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
    }

    private sealed class TestEpochStore(TranscriptEpochView view) : ITranscriptSequenceStore
    {
        public TranscriptStamp Next(string provider, string sessionId) => throw new NotSupportedException();
        public TranscriptEpochView CurrentView(string provider, string sessionId) => view;
    }

    private static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Unsatisfied(long length)
    {
        var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(length);
        return response;
    }

    private static HttpResponseMessage Slice(byte[] bytes, HttpRequestMessage request)
    {
        var range = Assert.Single(request.Headers.Range!.Ranges);
        var start = (int)range.From!.Value;
        var end = Math.Min((int)range.To!.Value, bytes.Length - 1);
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes[start..(end + 1)]),
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
        return response;
    }

    private static Task<TranscriptPageReadResult> ReadCompactAsync(RedLeafSessionReader reader,
        int limit, long? before = null, long? after = null, int budget = RedLeafSessionReader.MaxCompactPageBytes) =>
        reader.GetCompactTranscriptPageAsync(EntityId, SessionId, Provider, Epoch, limit, before, after, budget);

    private static string PageQuery(int limit, long? before, long? after, bool compact)
    {
        if (before is { } old)
            return $"?limit={limit}&before={TranscriptPageCursorCodec.Encode(new(SessionId, Epoch, old, TranscriptPageCursorEdge.Oldest), compact)}";
        if (after is { } recent)
            return $"?limit={limit}&after={TranscriptPageCursorCodec.Encode(new(SessionId, Epoch, recent, TranscriptPageCursorEdge.Newest), compact)}";
        return $"?limit={limit}";
    }

    private static List<TestRecord> PosterRows(int fragmentChars, int padding)
    {
        var rows = new List<TestRecord>();
        for (var index = 0; index < padding; index++)
            rows.Add(new(rows.Count + 1, $"older-{index}", "Small older turn.", Role: "user", Epoch: Epoch));
        rows.Add(new(rows.Count + 1, "earlier-turn", "Earlier synthetic turn.", Role: "user", Epoch: Epoch));
        var fragment = new string('A', fragmentChars);
        for (var index = 0; index < 205; index++)
        {
            var toolId = $"synthetic-write-{index}";
            var content = index < 202 ? fragment : "# Synthetic fixture script";
            var path = index < 202 ? $"poster-fragment-{index}.b64" : $"fixture-script-{index}.ps1";
            var input = JsonSerializer.Serialize(new { file_path = path, content });
            rows.Add(new(rows.Count + 1, PosterUid, null, EventType: "tool_use",
                MessageId: toolId, Epoch: Epoch, ToolName: "Write", ToolInput: input));
            rows.Add(new(rows.Count + 1, PosterUid, null, EventType: "tool_result",
                MessageId: toolId, Epoch: Epoch, ToolName: "Write", ToolResult: "Synthetic write completed."));
        }
        rows.Add(new(rows.Count + 1, PosterUid, FinalText, Epoch: Epoch, Phase: "final"));
        rows.Add(new(rows.Count + 1, "later-turn", "Later synthetic turn.", Role: "user", Epoch: Epoch));
        for (var index = 0; index < padding; index++)
            rows.Add(new(rows.Count + 1, $"newer-{index}", "Small newer turn.", Role: "user", Epoch: Epoch));
        return rows;
    }

    private static WebApplication MapTranscriptApp(RedLeafSessionReader reader, SessionRecoveryTests.Fixture recovery)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        UnifiedSessionEndpoints.Map(new EndpointRegistry(app), new CapabilityRegistry(), null!,
            (_, _) => { }, recovery.Config, redLeafReader: reader, attachmentStore: recovery.Attachments,
            inputQueue: recovery.Service());
        return app;
    }

    private sealed record Reply(int Status, byte[] Bytes, IHeaderDictionary Headers)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Bytes);
    }

    private static async Task<Reply> InvokeAsync(WebApplication app, string route, string query, long? recordId = null,
        string? range = null, string? caller = null, string subject = "owner", CancellationToken ct = default,
        string? queueItemId = null)
    {
        var prefix = "/ai-session/sessions/{id}/";
        if (recordId is not null) prefix += "messages/{recordId:long}/";
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(item => item.RoutePattern.RawText == prefix + route
                && item.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(HttpMethods.Get) == true);
        var context = new DefaultHttpContext
        {
            RequestServices = app.Services,
            RequestAborted = ct,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], "signed")),
        };
        if (caller is not null) SessionRollbackTests.Identify(context, caller, subject);
        context.SetEndpoint(endpoint);
        context.Request.Method = HttpMethods.Get;
        context.Request.QueryString = new QueryString(query);
        context.Request.RouteValues["id"] = SessionId;
        if (recordId is not null) context.Request.RouteValues["recordId"] = recordId.Value.ToString();
        if (queueItemId is not null) context.Request.RouteValues["itemId"] = queueItemId;
        if (range is not null) context.Request.Headers.Range = range;
        using var stream = new MemoryStream();
        context.Response.Body = stream;
        await endpoint.RequestDelegate!(context);
        return new(context.Response.StatusCode, stream.ToArray(), context.Response.Headers);
    }
}
