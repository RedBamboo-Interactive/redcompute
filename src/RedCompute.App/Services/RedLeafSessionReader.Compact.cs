using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using RedCompute.Core.Sessions;

namespace RedCompute.App.Services;

internal enum TranscriptField { Arguments, Result }

internal sealed class TranscriptEpochChangedException()
    : Exception("The transcript epoch has changed; restart from the newest page");

public sealed partial class RedLeafSessionReader
{
    internal const int MaxCompactPageBytes = 16 * 1024 * 1024;
    // Includes both opaque cursors and the fixed page and response properties.
    internal const int CompactEnvelopeReserve = 16 * 1024;
    private const int CompactBatchSize = 64;
    private const int CompactStorageProfile = 1;
    private const int CompactStorageBatchTargetBytes = 1024 * 1024;
    private const int MaxCompactStorageBatchBytes = 16 * 1024 * 1024;

    internal static readonly JsonSerializerOptions CompactJson = new Microsoft.AspNetCore.Http.Json.JsonOptions().SerializerOptions;

    static RedLeafSessionReader()
    {
        CompactJson.Converters.Add(new JsonStringEnumConverter());
        CompactJson.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    }

    internal Task<TranscriptPageReadResult> GetCompactTranscriptPageAsync(
        string entityId, string sessionId, string provider, string epoch, int limit,
        long? beforeRecordId, long? afterRecordId, int messageBudget, CancellationToken ct = default) =>
        ReadCheckpointAsync(sessionId, async () =>
        {
            var view = ReadView(provider, sessionId, epoch);
            var page = await ReadCompactTranscriptPageAsync(entityId, sessionId, view, limit,
                beforeRecordId, afterRecordId, messageBudget, ct);
            ReadView(provider, sessionId, epoch);
            return page;
        }, ct);

    private async Task<TranscriptPageReadResult> ReadCompactTranscriptPageAsync(
        string entityId, string sessionId, TranscriptEpochView? view, int limit,
        long? beforeRecordId, long? afterRecordId, int messageBudget, CancellationToken ct)
    {
        if (beforeRecordId.HasValue && afterRecordId.HasValue)
            throw new ArgumentException("before and after are mutually exclusive");

        var ascending = afterRecordId.HasValue;
        var anchor = beforeRecordId ?? afterRecordId;
        var target = Math.Clamp(limit, 1, MaxTranscriptPageLimit);
        var coalescer = new LegacyThinkingCoalescer(ascending, compact: true);
        var selected = new List<MappedTranscriptRecord>(target);
        var group = new List<MappedTranscriptRecord>();
        var groupBytes = 0;
        var selectedBytes = 0;

        bool CommitGroup()
        {
            if (coalescer.Flush() is { } final && !Stage(final)) return false;
            if (group.Count == 0) return true;
            KeepControlPayloadRoutes(group);
            selected.AddRange(group);
            selectedBytes += groupBytes;
            group.Clear();
            groupBytes = 0;
            return true;
        }

        bool Stage(MappedTranscriptRecord record)
        {
            if (view is not null && record.Message.Epoch is not null)
                record.Message.Epoch = view.Epoch;
            // Include the separator in the record budget. The first record's spare byte
            // also covers the empty-list case without special accounting.
            groupBytes = checked(groupBytes + JsonSerializer.SerializeToUtf8Bytes(record.Message, CompactJson).Length + 1);
            if (group.Count >= MaxTranscriptBoundaryRecords
                || groupBytes > Math.Min(MaxTranscriptBoundaryBytes, messageBudget - selectedBytes))
            {
                if (selected.Count == 0)
                    throw new TranscriptPageTooLargeException(group.Count + 1, groupBytes);
                return false;
            }
            group.Add(record);
            return true;
        }

        bool Push(MappedTranscriptRecord record)
        {
            try
            {
                return coalescer.Push(record).All(Stage);
            }
            catch (TranscriptPageTooLargeException) when (selected.Count != 0)
            {
                // A single coalesced thinking run can exceed the hard limit before it is staged.
                return false;
            }
        }

        var hasMore = false;
        var groupOpen = false;
        string? groupUid = null;
        await foreach (var record in ReadCompactRecordsAsync(entityId, sessionId, ascending, anchor, CompactBatchSize, ct))
        {
            if (view?.IsRemoved(record.Message.Sequence) == true) continue;
            var uid = record.Message.MessageUid;
            if (groupOpen && (string.IsNullOrWhiteSpace(uid) || uid != groupUid)
                && (!CommitGroup() || selected.Count >= target))
            {
                hasMore = true;
                break;
            }
            groupUid = uid;
            groupOpen = true;
            if (!Push(record))
            {
                hasMore = true;
                break;
            }
        }
        if (!hasMore)
            hasMore = !CommitGroup();
        // Only committed raw edges may advance the cursor, including after a staged overflow.
        group.Clear();

        if (!ascending) selected.Reverse();

        var oldest = selected.Count == 0 ? (long?)null : selected[0].FirstRecordId;
        var newest = selected.Count == 0 ? (long?)null : selected[^1].LastRecordId;
        var hasEarlier = ascending
            ? await HasVisibleCompactRecordAsync(entityId, sessionId, view, false, oldest ?? anchor,
                inclusive: oldest is null, ct)
            : hasMore;
        var hasLater = !ascending
            ? await HasVisibleCompactRecordAsync(entityId, sessionId, view, true, newest ?? anchor,
                inclusive: newest is null, ct)
            : hasMore;

        return new TranscriptPageReadResult(
            selected.Select(record => record.Message).ToList(), oldest, newest, hasEarlier, hasLater);
    }

    private async Task<bool> HasVisibleCompactRecordAsync(string entityId, string sessionId,
        TranscriptEpochView? view, bool ascending, long? anchor, bool inclusive, CancellationToken ct)
    {
        if (anchor is null) return false;
        var exclusive = inclusive && !ascending && anchor == long.MaxValue
            ? (long?)null
            : anchor.Value + (inclusive ? ascending ? -1 : 1 : 0);
        await foreach (var record in ReadCompactRecordsAsync(entityId, sessionId, ascending, exclusive,
                           view is null ? 1 : CompactBatchSize, ct))
        {
            if (view?.IsRemoved(record.Message.Sequence) != true) return true;
        }
        return false;
    }

    private async Task<UnifiedMessageRecord?> FindCompactRecordAsync(
        string entityId, string sessionId, long recordId, CancellationToken ct)
    {
        await foreach (var record in ReadCompactRecordsAsync(entityId, sessionId, true, recordId - 1, 1, ct))
            return record.FirstRecordId == recordId ? record.Message : null;
        return null;
    }

    private async IAsyncEnumerable<MappedTranscriptRecord> ReadCompactRecordsAsync(
        string entityId, string sessionId, bool ascending, long? anchor, int limit,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!Guid.TryParse(entityId, out var parentId))
            throw new InvalidDataException("The transcript session has no valid parent entity ID");

        // A synthetic exclusive anchor of zero is the start of the positive record id space.
        if (ascending && anchor == 0) anchor = null;
        while (true)
        {
            var url = RecordBatchUrl(entityId, ascending, limit,
                ascending ? null : anchor, ascending ? anchor : null, compact: true);
            var batch = await ReadCompactBatchAsync(url, ct);
            using var doc = batch.Document;
            var root = doc.RootElement;
            if (Int(root, "projectionVersion") != CompactStorageProfile)
                throw new InvalidDataException("RedLeaf returned an unsupported compact transcript profile");
            var items = root.GetProperty("items");
            var count = items.GetArrayLength();
            if (Bool(root, "hasMore") is not { } hasMore)
                throw new InvalidDataException("RedLeaf returned an invalid compact transcript continuation");
            if (Int(root, "count") != count || count > limit || (hasMore && count == 0)
                || (batch.EncodedBytes > CompactStorageBatchTargetBytes && count != 1))
                throw new InvalidDataException("RedLeaf returned an invalid compact transcript batch");

            // Verify the whole batch before a soft stop or exact-record lookup can use it.
            var previous = anchor;
            foreach (var item in items.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                long id = item.GetProperty("id").GetInt64();
                if (id <= 0 || (previous is { } edge && (ascending ? id <= edge : id >= edge))
                    || Str(item, "stream") != "session-messages"
                    || !Guid.TryParse(Str(item, "entityId"), out var parent)
                    || parent != parentId)
                    throw new InvalidDataException("RedLeaf returned compact transcript records outside the requested keyset or parent");
                previous = id;
            }

            foreach (var item in items.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var mapped = MapRecord(item, sessionId, compact: true);
                if (mapped.Message.SessionId != sessionId)
                    throw new InvalidDataException("RedLeaf returned a transcript record for a different session");
                yield return mapped;
            }
            if (!hasMore) yield break;
            anchor = previous;
        }
    }

    private async Task<(JsonDocument Document, long EncodedBytes)> ReadCompactBatchAsync(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength > MaxCompactStorageBatchBytes)
            throw new InvalidDataException("RedLeaf compact transcript batch exceeds its transport budget");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (bytes.Length + read > MaxCompactStorageBatchBytes)
                throw new InvalidDataException("RedLeaf compact transcript batch exceeds its transport budget");
            bytes.Write(buffer, 0, read);
        }
        if (declaredLength is { } length && length != bytes.Length)
            throw new InvalidDataException("RedLeaf returned an incomplete compact transcript batch");
        return (JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length)), bytes.Length);
    }

    internal Task<HttpResponseMessage> OpenTranscriptFieldAsync(
        string entityId, string sessionId, string provider, string epoch,
        long recordId, TranscriptField field, string? range, bool download, CancellationToken ct) =>
        ReadCheckpointAsync(sessionId, async () =>
        {
            var view = ReadView(provider, sessionId, epoch);
            var record = await FindCompactRecordAsync(entityId, sessionId, recordId, ct);
            if (record is null || view?.IsRemoved(record.Sequence) == true
                || (field == TranscriptField.Arguments
                    ? record.ToolInputRef is null
                    : record.EventType != "tool_result" || (record.ToolResultRef is null && record.PayloadRef is null)))
                throw new KeyNotFoundException("Transcript field was not found in this session");

            ReadView(provider, sessionId, epoch);
            var selector = field == TranscriptField.Arguments ? "arguments" : "result";
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"api/streams/session-messages/records/{recordId}/fields/{selector}" +
                $"?entity_id={Uri.EscapeDataString(entityId)}{(download ? "&download=true" : "")}");
            if (range is not null)
                request.Headers.TryAddWithoutValidation("Range", range);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            try
            {
                ReadView(provider, sessionId, epoch);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }, ct);

    private Task<T> ReadCheckpointAsync<T>(string sessionId, Func<Task<T>> read, CancellationToken ct) =>
        Checkpoints is null ? read() : Checkpoints.ReadAsync(sessionId, read, ct);

    private TranscriptEpochView? ReadView(string provider, string sessionId, string epoch)
    {
        var view = Sequences?.CurrentView(provider, sessionId);
        if ((view?.Epoch ?? TranscriptOrdering.Epoch(provider, sessionId)) != epoch)
            throw new TranscriptEpochChangedException();
        return view;
    }

    private static TranscriptFieldRef? MapInputRef(JsonElement record, JsonElement data, long id)
    {
        if (Str(data, "payload_kind") == "tool-input" && MapPayloadRef(record, data, id) is { } payload)
            return new(id, "arguments", payload.Available ? "available" : "expired", payload.Length);
        return Bool(data, "tool_input_present") == true ? new(id, "arguments", "available") : null;
    }

    private static TranscriptFieldRef? MapResultRef(JsonElement data, long id, TranscriptPayloadRef? payload)
    {
        if (Str(data, "event_type") != "tool_result" || IsControlToolRecord(data))
            return null;
        if (Bool(data, "tool_result_present") == true)
            // RedLeaf honors retained inline text before the payload. Its byte length may differ.
            return new(id, "result", "available");
        return payload is { Kind: "tool-output", Available: false }
            ? new(id, "result", "expired", payload.Length)
            : null;
    }

    private static bool IsControlToolRecord(JsonElement data) =>
        ToolActivityProjection.IsControlTool(Str(data, "tool_name"), Str(data, "message_id"), Str(data, "provider"))
        || Bool(data, "synthetic") == true || Str(data, "request_id") is not null
        || Str(data, "approval_id") is not null || Str(data, "question_kind") is not null
        || (data.TryGetProperty("permission", out var permission) && permission.ValueKind != JsonValueKind.Null);

    private static void KeepControlPayloadRoutes(List<MappedTranscriptRecord> group)
    {
        // Older providers can omit tool_name on a result. The complete group lets us keep the
        // existing settled-question route when the invocation carries its control identity.
        HashSet<(string? Provider, string Id)>? controlIds = null;
        foreach (var record in group)
        {
            var message = record.Message;
            if (message.EventType == "tool_use" && message.MessageId is { } id
                && ToolActivityProjection.IsControlTool(message.ToolName, id, message.Provider))
                (controlIds ??= []).Add((message.Provider, id));
        }
        if (controlIds is null) return;
        foreach (var record in group)
        {
            var message = record.Message;
            if (message.PayloadRef is not null && message.MessageId is { } id && controlIds.Contains((message.Provider, id)))
                message.ToolResultRef = null;
        }
    }

    private static ToolActivity? MapToolActivity(JsonElement data)
    {
        if (!data.TryGetProperty("tool_activity", out var activity) || activity.ValueKind != JsonValueKind.Object)
            return null;

        ToolActivityTarget? target = null;
        if (activity.TryGetProperty("target", out var value) && value.ValueKind == JsonValueKind.Object
            && BoundedString(value, "path", 512) is { } path)
        {
            int? line = value.TryGetProperty("line", out var number) && number.ValueKind == JsonValueKind.Number
                && number.TryGetInt32(out var parsed) && parsed > 0 ? parsed : null;
            target = new(path, line);
        }

        var mapped = new ToolActivity
        {
            Name = BoundedString(activity, "name", 96),
            Category = BoundedString(activity, "category", 32),
            Target = target,
            Outcome = BoundedString(activity, "outcome", 32),
            JobId = BoundedString(activity, "jobId", 96),
            TaskId = BoundedString(activity, "taskId", 96),
            SkillId = BoundedString(activity, "skillId", 96),
        };
        return ToolActivityProjection.Fit(mapped);
    }

    private static string? BoundedString(JsonElement element, string key, int limit) =>
        Str(element, key) is { Length: > 0 } value && value.Length <= limit ? value : null;
}
