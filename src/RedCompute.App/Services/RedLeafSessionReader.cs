using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RedBamboo.AppHost.Auth;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services.SessionBindings;
using RedCompute.Core.Sessions;

namespace RedCompute.App.Services;

internal sealed record SessionEntityRead(UnifiedSessionInfo Info, string EntityId, string Slug);

/// <summary>One searched session: where it matched (a transcript snippet and message, or its title) and its record's age.</summary>
internal sealed record SessionSearchCandidate(UnifiedSessionInfo Info, DateTimeOffset UpdatedAt, string? Snippet, string? MessageUid);

internal sealed record TranscriptPageReadResult(
    IReadOnlyList<UnifiedMessageRecord> Messages,
    long? OldestRecordId,
    long? NewestRecordId,
    bool HasEarlier,
    bool HasLater);

internal sealed class TranscriptPageTooLargeException : Exception
{
    public TranscriptPageTooLargeException(int recordCount, int inlineBytes)
        : base("One logical transcript message exceeds the safe page response budget")
    {
        RecordCount = recordCount;
        InlineBytes = inlineBytes;
    }

    public int RecordCount { get; }
    public int InlineBytes { get; }
}

/// <summary>
/// RedLeaf-backed session reads (read-path cutover): the UI's session list
/// and history come from ai-session entities + session-messages records
/// instead of the plugin SQLite DBs. RedLeaf is a hard dependency here by
/// decision — failures propagate to the caller, no local fallback.
/// </summary>
public sealed partial class RedLeafSessionReader : ISessionRollbackTranscript
{
    internal const int MaxTranscriptPageLimit = 500;
    internal const int MaxTranscriptBoundaryRecords = 10_000;
    internal const int MaxTranscriptBoundaryBytes = 16 * 1024 * 1024;
    private const int RedLeafMaxPageSize = 1000;

    private readonly HttpClient _http;
    private readonly HttpClient _recoveryHttp;
    private readonly JwtService? _recoveryJwt;
    private readonly QualityModeService _qualityModes;
    internal TranscriptCheckpointCoordinator? Checkpoints { get; init; }
    internal ITranscriptSequenceStore? Sequences { get; init; }

    internal string CurrentEpoch(string provider, string sessionId) =>
        Sequences?.CurrentView(provider, sessionId)?.Epoch ?? TranscriptOrdering.Epoch(provider, sessionId);

    internal TranscriptCursor Cursor(string provider, string sessionId, IReadOnlyList<UnifiedMessageRecord> history) =>
        Sequences?.CurrentView(provider, sessionId) is { } view
            ? TranscriptOrdering.Cursor(view, history)
            : TranscriptOrdering.Cursor(provider, sessionId, history);

    /// <summary>
    /// A rolled-back session's records as one epoch: sequences keep their order across a rotation, so
    /// a client only ever sees the current epoch, and records of a removed range stay out even if one
    /// reached RedLeaf after it was marked.
    /// </summary>
    internal List<UnifiedMessageRecord> ProjectEpoch(string provider, string sessionId, IEnumerable<UnifiedMessageRecord> messages)
    {
        if (Sequences?.CurrentView(provider, sessionId) is not { } view) return messages.ToList();
        var visible = new List<UnifiedMessageRecord>();
        foreach (var message in messages)
        {
            if (view.IsRemoved(message.Sequence)) continue;
            if (message.Epoch is not null) message.Epoch = view.Epoch;
            visible.Add(message);
        }
        return visible;
    }

    async Task<(string? EntityId, List<UnifiedMessageRecord> History)> ISessionRollbackTranscript.ReadAsync(
        string sessionId, CancellationToken ct)
    {
        var (info, entityId) = await GetSessionInfoAsync(sessionId);
        if (info is null || entityId is null) return (null, []);
        var (_, history) = await GetSessionAsync(sessionId);
        return (entityId, history);
    }

    Task<bool> ISessionRollbackTranscript.CanMarkAsync(string entityId, CancellationToken ct) =>
        CanMarkRolledBackAsync(entityId, ct);

    Task ISessionRollbackTranscript.MarkAsync(string entityId, long fromRecordId, string rollbackId, CancellationToken ct) =>
        MarkRolledBackAsync(entityId, fromRecordId, rollbackId, ct);

    /// <summary>Marks a transcript's records as rolled back from one record on. RedLeaf keeps them.</summary>
    internal async Task MarkRolledBackAsync(string entityId, long fromRecordId, string rollbackId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("api/streams/session-messages/records/rollback",
            new { entity_id = entityId, from_id = fromRecordId, rollback_id = rollbackId }, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>False on a kernel without the mark route. A mark past every record changes nothing.</summary>
    internal async Task<bool> CanMarkRolledBackAsync(string entityId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("api/streams/session-messages/records/rollback",
            new { entity_id = entityId, from_id = long.MaxValue, rollback_id = "probe" }, ct);
        return response.IsSuccessStatusCode;
    }

    /// <summary>How long one request to RedLeaf may take before it is given up: the production deadline.</summary>
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    public RedLeafSessionReader(string redLeafBaseUrl, JwtService jwtService, QualityModeService qualityModes)
        : this(redLeafBaseUrl, jwtService, qualityModes, RequestTimeout)
    {
    }

    /// <summary>For a test that is about what the reader does with an answer, not about how long RedLeaf may take to give it.</summary>
    internal RedLeafSessionReader(string redLeafBaseUrl, JwtService jwtService, QualityModeService qualityModes, TimeSpan requestTimeout)
    {
        _qualityModes = qualityModes;
        _recoveryJwt = jwtService;
        // RedLeaf deliberately permits its signed RedCompute projection owner to enumerate
        // confidential session entities. Keep the reader's existing admin permission while
        // emitting that service identity instead of the unrelated "system" user subject.
        // The badge is fetched per request (cached in vault mode), never fixed at construction.
        _http = new HttpClient(new BadgeBearerHandler(
            () => jwtService.GenerateServiceAccessToken("redcompute", roles: ["service", "admin"])))
        {
            BaseAddress = new Uri(redLeafBaseUrl.TrimEnd('/') + "/"),
            Timeout = requestTimeout,
        };
        _recoveryHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) {
            BaseAddress = _http.BaseAddress, Timeout = _http.Timeout };
    }

    internal RedLeafSessionReader(HttpClient http, QualityModeService qualityModes, JwtService? recoveryJwt = null)
    {
        _http = http;
        _recoveryHttp = http;
        _qualityModes = qualityModes;
        _recoveryJwt = recoveryJwt;
    }

    public Task<SessionRecoveryAuthority> RecoverAuthorityAsync(
        UnifiedSessionInfo session, SessionInputQueueItem item, CancellationToken ct)
        => RecoverAuthorityAsync(session, item, ct, null, TimeSpan.Zero);

    internal Task<SessionRecoveryAuthority> RecoverNativeMcpAuthorityAsync(UnifiedSessionInfo session,
        SessionInputQueueItem item, IExecutionTokenIssuer issuer, TimeSpan lifetime, CancellationToken ct)
        => RecoverAuthorityAsync(session, item, ct, issuer, lifetime);

    private async Task<SessionRecoveryAuthority> RecoverAuthorityAsync(
        UnifiedSessionInfo session, SessionInputQueueItem item, CancellationToken ct,
        IExecutionTokenIssuer? nativeMcpIssuer, TimeSpan lifetime)
    {
        if (_recoveryHttp.BaseAddress is not { IsLoopback: true })
            return new(null, "recovery_host_untrusted", false);
        if (_recoveryJwt is null) return new(null, "recovery_service_unavailable", false);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/session-recovery-token") {
            Content = JsonContent.Create(new { sessionId = session.Id, provider = session.TranscriptProvider ?? session.Provider,
                queueItemId = item.Id, messageUid = item.MessageUid, ownerUserId = item.OwnerUserId, provenance = item.Provenance }) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            _recoveryJwt.GenerateServiceAccessToken("redcompute", roles: ["service", "admin"]));
        using var response = await _recoveryHttp.SendAsync(request, ct);
        if ((int)response.StatusCode is >= 300 and < 400
            || response.RequestMessage?.RequestUri is { IsLoopback: false })
            return new(null, "recovery_host_redirect", false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!response.IsSuccessStatusCode)
            return new(null, Str(document.RootElement, "error") ?? "recovery_host_unavailable",
                (int)response.StatusCode >= 500);
        var token = Str(document.RootElement, "accessToken");
        var principal = token is null ? null : _recoveryJwt?.ValidateToken(token);
        if (principal is null || !ExecutionIdentityClaims.TryRead(principal, out var identity, out _)
            || identity is null || identity.Beneficiary.Kind != "user" || identity.Beneficiary.Id != item.OwnerUserId
            // Recovery runs as exactly who queued the input: the owning Agent, or the first-party app
            // the owner typed into (Code's composer). Never a different actor or kind.
            || identity.Actor.Kind is not ("agent" or "app") || identity.Actor.Kind != item.Provenance.Actor.Kind
            || identity.Actor.EntityId != item.Provenance.Actor.EntityId
            || identity.App.Id != item.Provenance.Origin.App.Id
            || identity.Actor.Kind == "app" && (identity.Actor.Id != identity.App.Id
                || item.Provenance.Actor.Id != item.Provenance.Origin.App.Id)
            || !identity.Context.Any(c => c.Kind == "accepted-input-recovery" && c.Id == item.Id && c.Route == item.MessageUid)
            || !identity.Context.Any(c => c.Kind == "ai-session" && c.Id == session.Id))
            return new(null, "recovery_identity_invalid", false);
        var parentId = item.Provenance.Context.FirstOrDefault(c => c.Kind == "execution")?.Id;
        if (!Guid.TryParse(parentId, out _)) parentId = null;
        if (identity.ParentExecutionId != parentId || identity.ExecutionId == parentId)
            return new(null, "recovery_identity_invalid", false);
        if (nativeMcpIssuer is not null)
        {
            var discussion = item.Provenance.Context.FirstOrDefault(c => c.Kind == "discussion")?.Id;
            if (session.Provider != "claude-code" || identity.App.Id != "nova" || identity.Actor.Kind != "agent"
                || string.IsNullOrEmpty(discussion)
                || identity.Context.FirstOrDefault(c => c.Kind == "discussion")?.Id != discussion)
                return new(null, "native_mcp_recovery_scope_invalid", false);
            // Leaf's recovery badge names the queue item and ai-session. The native plan
            // route expects the ordinary Claude process-child session and provider context.
            token = SessionExecutionToken.IssueRecoveredClaudeChild(nativeMcpIssuer, identity, principal, lifetime, session.Id);
        }
        return new(token, null, false);
    }
    /// <summary>Read the canonical transcript with the authority recovered for this exact queue control.</summary>
    internal async Task<IReadOnlyList<BindingHistoryText>> ReadBindingHistoryAsync(UnifiedSessionInfo session,
        string bearer, int limit, long? after, long? through, CancellationToken ct)
    {
        if (_recoveryHttp.BaseAddress is not { IsLoopback: true })
            throw new InvalidOperationException("The binding history host is outside the local authorization boundary.");

        async Task<IReadOnlyList<BindingHistoryText>> ReadAsync()
        {
            var provider = session.TranscriptProvider ?? session.Provider;
            var query = $"api/entities?type=ai-session&data.session_id={Uri.EscapeDataString(session.Id)}" +
                $"&data.provider={Uri.EscapeDataString(provider)}&limit=2";
            using var entityReply = await GetBindingJsonAsync(query, bearer, ct);
            var entities = entityReply.RootElement.GetProperty("items");
            if (entities.GetArrayLength() != 1 || Str(entities[0], "id") is not { } entityId)
                throw new HttpRequestException("The authorized logical session transcript is unavailable.",
                    null, System.Net.HttpStatusCode.NotFound);

            var records = $"api/streams/session-messages/records?entity_id={Uri.EscapeDataString(entityId)}&order=desc&limit={limit}";
            if (after is not null) records += $"&after_id={after.Value}";
            if (through is not null) records += $"&before_id={checked(through.Value + 1)}";
            using var recordsReply = await GetBindingJsonAsync(records, bearer, ct);
            return recordsReply.RootElement.GetProperty("items").EnumerateArray().Select(row =>
            {
                var message = MapRecord(row, session.Id).Message;
                var canonical = Sequences?.CurrentView(provider, session.Id)?.IsRemoved(message.Sequence) != true;
                var text = canonical && message.Role is ("user" or "assistant") && message.EventType == "text";
                return new BindingHistoryText(message.Id, message.Role, message.EventType, message.MessageUid,
                    text ? message.Content : null, text ? BindingArtifacts(message) : []);
            }).ToArray();
        }
        return Checkpoints is null ? await ReadAsync() : await Checkpoints.ReadAsync(session.Id, ReadAsync, ct);
    }

    private static IReadOnlyList<BindingHandoffArtifact> BindingArtifacts(UnifiedMessageRecord message)
    {
        if (string.IsNullOrWhiteSpace(message.AttachmentsJson)) return [];
        try
        {
            using var attachments = JsonDocument.Parse(message.AttachmentsJson);
            if (attachments.RootElement.ValueKind != JsonValueKind.Object
                || !attachments.RootElement.TryGetProperty("attachments", out var items) || items.ValueKind != JsonValueKind.Array)
                return [];
            return items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
                .Take(12).Select(item => (Kind: Str(item, "kind"), Name: Str(item, "name") ?? Str(item, "filename")))
                .Where(item => item.Kind is not null && !string.IsNullOrWhiteSpace(item.Name))
                .Select(item => new BindingHandoffArtifact(message.Id, item.Kind!, item.Name!.Split('/', (char)92)[^1])).ToArray();
        }
        catch (JsonException) { return []; }
    }

    private async Task<JsonDocument> GetBindingJsonAsync(string url, string bearer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        using var response = await _recoveryHttp.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    public async Task<List<UnifiedSessionInfo>> GetSessionsAsync(string? provider, int limit, bool includeDismissed,
        Func<UnifiedSessionInfo, bool>? include = null)
    {
        // Entities can't be server-sorted by a data key; recently-started is a
        // subset of recently-updated (upserts bump UpdatedAt), so fetch the
        // most recently updated page and order client-side.
        var url = "api/entities?type=ai-session&sort_by=updated_at&sort_dir=desc&limit=500";
        if (provider != null)
            url += $"&data.provider={Uri.EscapeDataString(provider)}";
        if (!includeDismissed)
            url += "&data.dismissed=false";

        using var doc = await GetJsonAsync(url);
        var sessions = new List<UnifiedSessionInfo>();
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var info = MapSession(item);
            if (info != null) sessions.Add(info);
        }

        // An old session can carry new work. Preserve its audit timestamp, and keep ongoing
        // sessions discoverable ahead of dormant history. LINQ preserves input order on ties.
        return sessions.OrderByDescending(s => s.Status is SessionStatus.Active or SessionStatus.Starting)
            .ThenByDescending(s => s.StartedAt)
            .Where(s => include?.Invoke(s) ?? true).Take(limit).ToList();
    }

    /// <summary>
    /// One page of dismissed (archived) sessions, most recently updated first. Paging is over
    /// stored rows, so <paramref name="include"/> may return fewer items than requested;
    /// NextOffset is null only once the stored rows are exhausted.
    /// </summary>
    public async Task<(List<UnifiedSessionInfo> Items, int? NextOffset)> GetDismissedSessionsPageAsync(
        string? provider, int limit, int offset, string? search, Func<UnifiedSessionInfo, bool>? include = null)
    {
        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(offset, 0);
        var url = $"api/entities?type=ai-session&data.dismissed=true&sort_by=updated_at&sort_dir=desc&limit={limit}&offset={offset}";
        if (provider != null)
            url += $"&data.provider={Uri.EscapeDataString(provider)}";
        if (!string.IsNullOrWhiteSpace(search))
            url += $"&search={Uri.EscapeDataString(search.Trim())}";

        using var doc = await GetJsonAsync(url);
        var rows = doc.RootElement.GetProperty("items");
        var sessions = new List<UnifiedSessionInfo>();
        foreach (var item in rows.EnumerateArray())
        {
            var info = MapSession(item);
            if (info != null && (include?.Invoke(info) ?? true)) sessions.Add(info);
        }
        return (sessions, rows.GetArrayLength() < limit ? null : offset + limit);
    }

    /// <param name="tail">Null: the whole transcript. 0: the session only, no transcript records read.
    /// Otherwise the newest <paramref name="tail"/> records (at least one).</param>
    public async Task<(UnifiedSessionInfo? Info, List<UnifiedMessageRecord> History)> GetSessionAsync(
        string sessionId, int? tail = null)
    {
        using var read = await ReadSessionEntityAsync(sessionId);
        return read is null ? (null, []) : await FromEntityAsync(read.Entity, tail);
    }

    public async Task<(UnifiedSessionInfo? Info, string? EntityId)> GetSessionInfoAsync(
        string sessionId, CancellationToken ct = default)
    {
        using var read = await ReadSessionEntityAsync(sessionId, ct);
        if (read is null) return (null, null);
        var entity = read.Entity;
        return (MapSession(entity), entity.GetProperty("id").GetString());
    }

    /// <summary>The session's durable record with the entity id and the exact slug the mirror upserts by.</summary>
    internal async Task<SessionEntityRead?> GetSessionEntityAsync(string sessionId, CancellationToken ct = default)
    {
        using var read = await ReadSessionEntityAsync(sessionId, ct);
        if (read is null) return null;
        var entity = read.Entity;
        var info = MapSession(entity);
        var entityId = entity.TryGetProperty("id", out var id) ? id.GetString() : null;
        var slug = entity.TryGetProperty("slug", out var s) ? s.GetString() : null;
        return info is null || entityId is null || slug is null ? null : new SessionEntityRead(info, entityId, slug);
    }

    /// <summary>
    /// Mirrors an explicit title onto the durable record: <c>title_source</c> and
    /// <c>title_updated_at</c> merged into data, then the name through the by-slug upsert, which
    /// keeps the slug (PATCH of a name would re-slug the entity and fork the mirror).
    /// </summary>
    internal async Task UpdateSessionTitleAsync(SessionEntityRead entity, string title, string source,
        DateTimeOffset at, CancellationToken ct = default)
    {
        using (var patch = await _http.PatchAsJsonAsync($"api/entities/{Uri.EscapeDataString(entity.EntityId)}/data",
            new Dictionary<string, object?> { ["title_source"] = source, ["title_updated_at"] = at.ToString("O") }, ct))
            patch.EnsureSuccessStatusCode();
        using var rename = await _http.PutAsJsonAsync($"api/entities/by-slug/{Uri.EscapeDataString(entity.Slug)}",
            new { name = title }, ct);
        rename.EnsureSuccessStatusCode();
    }

    internal const int MaxSearchCandidates = 100;

    /// <summary>
    /// Sessions matching <paramref name="query"/> in their title or in user and assistant text,
    /// from RedLeaf's search indexes: two bounded queries, never a transcript scan. Title matches
    /// come from the entity index restricted to the name path; transcript matches from the
    /// session-messages index restricted to text records (thinking and tool records excluded,
    /// re-checked here so an older RedLeaf that ignores the filter cannot leak them). Confidential
    /// sessions are not in the ambient indexes. The caller filters authorization and orders.
    /// </summary>
    internal async Task<IReadOnlyList<SessionSearchCandidate>> SearchSessionsAsync(string query, CancellationToken ct = default)
    {
        var candidates = new Dictionary<string, SessionSearchCandidate>(StringComparer.Ordinal);

        var url = "api/search/conversations?q=" + Uri.EscapeDataString(query)
            + "&streams=session-messages&event_type=text"
            + "&record_fields=message_uid,event_type,parent_tool_use_id"
            + $"&include_data=true&limit={MaxSearchCandidates}&snippets=3";
        using (var transcript = await GetJsonAsync(url, ct))
        {
            if (transcript.RootElement.TryGetProperty("conversations", out var conversations)
                && conversations.ValueKind == JsonValueKind.Array)
            {
                foreach (var group in conversations.EnumerateArray())
                {
                    if (Str(group, "entityType") != "ai-session"
                        || !group.TryGetProperty("entityData", out var data)
                        || MapSessionData(Str(group, "entityName"), data) is not { } info)
                        continue;
                    var hit = group.TryGetProperty("hits", out var hits) && hits.ValueKind == JsonValueKind.Array
                        ? hits.EnumerateArray().FirstOrDefault(IsConversationText)
                        : default;
                    if (hit.ValueKind != JsonValueKind.Object) continue;
                    var fields = hit.GetProperty("fields");
                    candidates[info.Id] = new SessionSearchCandidate(info, UpdatedAt(group, "entityUpdatedAt"),
                        Str(hit, "snippet"), Str(fields, "message_uid"));
                }
            }
        }

        using (var titles = await PostJsonAsync("api/search/query", new
        {
            query,
            sources = new[] { "entities" },
            entityTypes = new[] { "ai-session" },
            fieldPaths = new[] { "name" },
            pageSize = MaxSearchCandidates,
        }, ct))
        {
            if (titles.RootElement.TryGetProperty("entities", out var section)
                && section.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("entity", out var entity)
                        || Str(entity, "typeSlug") != "ai-session"
                        || !entity.TryGetProperty("data", out var data)
                        || MapSessionData(Str(entity, "name"), data) is not { } info
                        || candidates.ContainsKey(info.Id))
                        continue;
                    // Identity fragments also cover slug and type; only a title match counts.
                    var match = item.TryGetProperty("matches", out var matches) && matches.ValueKind == JsonValueKind.Array
                        ? matches.EnumerateArray().FirstOrDefault(m => Str(m, "fieldPath") == "name")
                        : default;
                    if (match.ValueKind != JsonValueKind.Object) continue;
                    candidates[info.Id] = new SessionSearchCandidate(info, UpdatedAt(entity, "updatedAt"),
                        Str(match, "excerpt") ?? info.Title, null);
                }
            }
        }

        return candidates.Values.ToList();

        static bool IsConversationText(JsonElement hit)
            => Str(hit, "role") is "user" or "assistant"
                && hit.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object
                && Str(fields, "event_type") == "text"
                && string.IsNullOrEmpty(Str(fields, "parent_tool_use_id"));

        static DateTimeOffset UpdatedAt(JsonElement element, string key)
            => Str(element, key) is { } value && DateTimeOffset.TryParse(value, out var at) ? at : DateTimeOffset.MinValue;
    }

    private async Task<JsonDocument> PostJsonAsync(string url, object body, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(url, body, ct);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    internal Task<TranscriptPageReadResult> GetTranscriptPageAsync(
        string entityId,
        string sessionId,
        int limit,
        long? beforeRecordId,
        long? afterRecordId,
        CancellationToken ct = default) =>
        ReadCheckpointAsync(sessionId, () => ReadTranscriptPageAsync(
            entityId, sessionId, limit, beforeRecordId, afterRecordId, ct), ct);

    private async Task<TranscriptPageReadResult> ReadTranscriptPageAsync(
        string entityId, string sessionId, int limit, long? beforeRecordId, long? afterRecordId,
        CancellationToken ct)
    {
        if (beforeRecordId.HasValue && afterRecordId.HasValue)
            throw new ArgumentException("before and after are mutually exclusive");

        limit = Math.Clamp(limit, 1, MaxTranscriptPageLimit);
        var ascending = afterRecordId.HasValue;
        var anchor = beforeRecordId ?? afterRecordId;
        var selected = new List<MappedTranscriptRecord>(limit);
        var batchAnchor = anchor;
        var hasOutsideBoundary = false;
        string? boundaryUid = null;
        var boundaryRecordCount = 0;
        var boundaryBytes = 0;
        var extendingBoundary = false;
        var coalescer = new LegacyThinkingCoalescer(ascending);

        bool Select(MappedTranscriptRecord record)
        {
            if (selected.Count < limit)
            {
                selected.Add(record);
                return false;
            }

            if (!extendingBoundary)
            {
                boundaryUid = selected[^1].Message.MessageUid;
                if (string.IsNullOrWhiteSpace(boundaryUid))
                {
                    hasOutsideBoundary = true;
                    return true;
                }

                (boundaryRecordCount, boundaryBytes) = BoundarySize(selected, boundaryUid);
                EnsureBoundaryBudget(boundaryRecordCount, boundaryBytes);
                extendingBoundary = true;
            }

            if (!string.Equals(record.Message.MessageUid, boundaryUid, StringComparison.Ordinal))
            {
                hasOutsideBoundary = true;
                return true;
            }

            boundaryRecordCount++;
            boundaryBytes = checked(boundaryBytes + record.InlineBytes);
            EnsureBoundaryBudget(boundaryRecordCount, boundaryBytes);
            selected.Add(record);
            return false;
        }

        while (true)
        {
            var requestLimit = extendingBoundary || coalescer.HasPending
                ? RedLeafMaxPageSize
                : Math.Min(RedLeafMaxPageSize, limit + 1);
            var batch = await GetRecordBatchAsync(
                entityId,
                sessionId,
                ascending,
                requestLimit,
                beforeRecordId: ascending ? null : batchAnchor,
                afterRecordId: ascending ? batchAnchor : null,
                ct);

            if (batch.Count == 0)
            {
                if (coalescer.Flush() is { } finalRecord)
                    Select(finalRecord);
                break;
            }

            var stop = false;
            foreach (var record in batch)
            {
                foreach (var mapped in coalescer.Push(record))
                {
                    if (Select(mapped))
                    {
                        stop = true;
                        break;
                    }
                }
                if (stop) break;
            }

            if (stop)
                break;

            if (batch.Count < requestLimit)
            {
                if (coalescer.Flush() is { } finalRecord)
                    Select(finalRecord);
                break;
            }

            batchAnchor = ascending ? batch[^1].LastRecordId : batch[^1].FirstRecordId;
        }

        if (selected.Count > 0)
        {
            var edgeUid = selected[^1].Message.MessageUid;
            if (!string.IsNullOrWhiteSpace(edgeUid))
            {
                var size = BoundarySize(selected, edgeUid);
                EnsureBoundaryBudget(size.Count, size.Bytes);
            }
            else
            {
                EnsureBoundaryBudget(1, selected[^1].InlineBytes);
            }
        }

        if (!ascending)
            selected.Reverse();

        var messages = selected.Select(record => record.Message).ToList();
        long? oldestRecordId = selected.Count == 0 ? null : selected[0].FirstRecordId;
        long? newestRecordId = selected.Count == 0 ? null : selected[^1].LastRecordId;
        bool hasEarlier;
        bool hasLater;
        if (messages.Count > 0)
        {
            hasEarlier = ascending
                ? await HasRecordBeforeAsync(entityId, sessionId, oldestRecordId!.Value, ct)
                : hasOutsideBoundary;
            hasLater = ascending
                ? hasOutsideBoundary
                : await HasRecordAfterAsync(entityId, sessionId, newestRecordId!.Value, ct);
        }
        else if (anchor.HasValue)
        {
            hasEarlier = ascending
                ? await HasRecordAtOrBeforeAsync(entityId, sessionId, anchor.Value, ct)
                : await HasRecordBeforeAsync(entityId, sessionId, anchor.Value, ct);
            hasLater = ascending
                ? await HasRecordAfterAsync(entityId, sessionId, anchor.Value, ct)
                : await HasRecordAtOrAfterAsync(entityId, sessionId, anchor.Value, ct);
        }
        else
        {
            hasEarlier = false;
            hasLater = false;
        }

        return new TranscriptPageReadResult(
            messages,
            oldestRecordId,
            newestRecordId,
            hasEarlier,
            hasLater);
    }

    public async Task<(UnifiedSessionInfo? Info, List<UnifiedMessageRecord> History)> GetSessionByJobIdAsync(
        Guid jobId, Func<UnifiedSessionInfo, bool> canRead)
    {
        // Migrated entities carry the SQLite text form (uppercase), the live
        // mirror writes lowercase — try both.
        var result = await GetByDataFilterAsync($"data.job_id={jobId.ToString().ToLowerInvariant()}", canRead);
        if (result.Info == null)
            result = await GetByDataFilterAsync($"data.job_id={jobId.ToString().ToUpperInvariant()}", canRead);
        return result;
    }

    private async Task<(UnifiedSessionInfo? Info, List<UnifiedMessageRecord> History)> GetByDataFilterAsync(
        string filter, Func<UnifiedSessionInfo, bool> canRead)
    {
        using var doc = await GetJsonAsync($"api/entities?type=ai-session&{filter}&limit=1");
        var items = doc.RootElement.GetProperty("items");
        if (items.GetArrayLength() == 0)
            return (null, []);
        return await FromEntityAsync(items[0], null, canRead);
    }

    /// <summary>The most entity ids <see cref="ReadSessionEntityAsync"/> remembers; past it the map starts over.</summary>
    internal const int MaxKnownEntityIds = 4096;

    // Where each session's ai-session entity is (session id -> entity id), never what it says: RedCompute is
    // not the only writer of an entity (RedLeaf's entity API, its relocation rebaser and version reverts change
    // data too), so every read fetches the entity itself and the caller's access is decided on what it says now.
    private readonly ConcurrentDictionary<string, string> _entityIds = new(StringComparer.Ordinal);

    internal int KnownEntityIds => _entityIds.Count;

    private sealed class SessionEntityDocument(JsonDocument document, JsonElement entity) : IDisposable
    {
        public JsonElement Entity { get; } = entity;
        public void Dispose() => document.Dispose();
    }

    /// <summary>
    /// The session's ai-session entity as RedLeaf holds it now: by its id when this reader has found it before (a
    /// primary-key read), otherwise by the <c>data.session_id</c> query, which also records the id. A by-id read
    /// that does not answer with that session's entity (deleted, replaced, unreadable, or any failure) forgets the
    /// id and asks the query, exactly as before.
    /// </summary>
    private async Task<SessionEntityDocument?> ReadSessionEntityAsync(string sessionId, CancellationToken ct = default)
    {
        if (_entityIds.TryGetValue(sessionId, out var knownId))
        {
            try
            {
                using var response = await _http.GetAsync($"api/entities/{Uri.EscapeDataString(knownId)}", ct);
                if (response.IsSuccessStatusCode)
                {
                    var byId = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    if (IsEntityOf(byId.RootElement, sessionId, knownId))
                        return new SessionEntityDocument(byId, byId.RootElement);
                    byId.Dispose();
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                // The query below decides, as it did before the id was known.
            }
            _entityIds.TryRemove(new KeyValuePair<string, string>(sessionId, knownId));
        }

        var doc = await GetJsonAsync(
            $"api/entities?type=ai-session&data.session_id={Uri.EscapeDataString(sessionId)}&limit=1", ct);
        var items = doc.RootElement.GetProperty("items");
        if (items.GetArrayLength() == 0)
        {
            doc.Dispose();
            return null;
        }
        var entity = items[0];
        if (Str(entity, "id") is not { } entityId || !IsEntityOf(entity, sessionId, entityId))
        {
            doc.Dispose();
            return null;
        }
        if (_entityIds.Count >= MaxKnownEntityIds) _entityIds.Clear();
        _entityIds[sessionId] = entityId;
        return new SessionEntityDocument(doc, entity);
    }

    /// <summary>An ai-session entity with this id whose data names this session.</summary>
    private static bool IsEntityOf(JsonElement entity, string sessionId, string entityId)
    {
        if (entity.ValueKind != JsonValueKind.Object || Str(entity, "id") != entityId) return false;
        if (Str(entity, "typeSlug") is { } type && type != "ai-session") return false;
        if (!entity.TryGetProperty("data", out var data)) return false;
        if (data.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var parsed = JsonDocument.Parse(data.GetString()!);
                return Str(parsed.RootElement, "session_id") == sessionId;
            }
            catch (JsonException) { return false; }
        }
        return data.ValueKind == JsonValueKind.Object && Str(data, "session_id") == sessionId;
    }

    private async Task<(UnifiedSessionInfo? Info, List<UnifiedMessageRecord> History)> FromEntityAsync(
        JsonElement entity, int? tail, Func<UnifiedSessionInfo, bool>? canRead = null)
    {
        var info = MapSession(entity);
        if (info == null)
            return (null, []);

        // Do not load transcript records for metadata-only reads or a caller outside the session policy.
        if (tail == 0 || canRead?.Invoke(info) == false)
            return (info, []);

        var entityId = entity.GetProperty("id").GetString()!;
        var history = Checkpoints is null
            ? await GetHistoryAsync(entityId, info.Id, tail)
            : await Checkpoints.ReadAsync(info.Id, () => GetHistoryAsync(entityId, info.Id, tail));
        return (info, ProjectEpoch(info.Provider, info.Id, history));
    }

    private async Task<List<UnifiedMessageRecord>> GetHistoryAsync(string entityId, string sessionId, int? tail)
    {
        var history = new List<UnifiedMessageRecord>();

        if (tail is { } requestedTail)
        {
            var pageSize = Math.Clamp(requestedTail, 1, 10_000);
            using var doc = await GetJsonAsync(
                $"api/streams/session-messages/records?entity_id={entityId}&order=desc&limit={pageSize}");
            var records = doc.RootElement.GetProperty("items").EnumerateArray().ToArray();
            for (var i = records.Length - 1; i >= 0; i--)
                history.Add(MapRecord(records[i], sessionId).Message);
            return history;
        }

        long afterId = 0;
        while (true)
        {
            using var doc = await GetJsonAsync(
                $"api/streams/session-messages/records?entity_id={entityId}&order=asc&limit=1000&after_id={afterId}");
            var items = doc.RootElement.GetProperty("items");
            foreach (var rec in items.EnumerateArray())
            {
                afterId = rec.GetProperty("id").GetInt64();
                history.Add(MapRecord(rec, sessionId).Message);
            }
            if (items.GetArrayLength() < 1000) break;
        }
        return history;
    }

    private async Task<List<MappedTranscriptRecord>> GetRecordBatchAsync(
        string entityId,
        string sessionId,
        bool ascending,
        int limit,
        long? beforeRecordId,
        long? afterRecordId,
        CancellationToken ct, string? assistantUid = null)
    {
        var url = RecordBatchUrl(entityId, ascending, limit, beforeRecordId, afterRecordId);
        if (assistantUid is not null) url += $"&search={Uri.EscapeDataString(assistantUid)}";
        using var doc = await GetJsonAsync(url, ct);
        return doc.RootElement.GetProperty("items")
            .EnumerateArray()
            .Select(record => MapRecord(record, sessionId))
            .ToList();
    }

    internal Task<QueueTurnResult> ReadExactTurnResultAsync(string entityId, UnifiedSessionInfo session,
        SessionTurnRecord turn, string assistantUid, SessionTurnTextProof proof, CancellationToken ct)
        => ReadCheckpointAsync(session.Id, async () =>
        {
            // RedLeaf's existing search narrows the transfer. Only the exact durable UID is evidence of ownership.
            const int batchSize = 64;
            var matches = new List<UnifiedMessageRecord>();
            long? after = null;
            for (int count = 0; count < MaxTranscriptBoundaryRecords; count += batchSize)
            {
                var batch = await GetRecordBatchAsync(entityId, session.Id, ascending: true, batchSize,
                    beforeRecordId: null, afterRecordId: after, ct, assistantUid);
                matches.AddRange(batch.Select(record => record.Message).Where(message =>
                    message.SessionId == session.Id && message.MessageUid == assistantUid
                    && message.Role == "assistant" && message.EventType == "text"
                    && message.Phase != "commentary" && string.IsNullOrEmpty(message.ParentToolUseId)
                    && !string.IsNullOrWhiteSpace(message.Content)));
                if (batch.Count < batchSize)
                {
                    var visible = ProjectEpoch(session.TranscriptProvider ?? session.Provider, session.Id, matches);
                    if (visible.Count != matches.Count || visible.Count > proof.Parts)
                        return new(turn.TurnId, "unavailable", null, [assistantUid]);
                    if (visible.Count < proof.Parts)
                        return new(turn.TurnId, "pending", null, [assistantUid]);
                    // A retried append can arrive after a newer row. Sequence preserves the original part order.
                    var content = string.Concat(visible.OrderBy(message => message.Sequence ?? message.Id)
                        .Select(message => message.Content));
                    return SessionTurnTextProof.Hash(content) == proof.Sha256
                        ? new QueueTurnResult(turn.TurnId, "completed", content, [assistantUid])
                        : new QueueTurnResult(turn.TurnId, "unavailable", null, [assistantUid]);
                }
                after = batch[^1].LastRecordId;
            }
            return new QueueTurnResult(turn.TurnId, "unavailable", null, [assistantUid]);
        }, ct);

    private static string RecordBatchUrl(string entityId, bool ascending, int limit,
        long? beforeRecordId, long? afterRecordId, bool compact = false)
    {
        var url =
            $"api/streams/session-messages/records{(compact ? "/compact" : "")}?entity_id={Uri.EscapeDataString(entityId)}" +
            $"&order={(ascending ? "asc" : "desc")}&limit={Math.Clamp(limit, 1, RedLeafMaxPageSize)}";
        if (beforeRecordId.HasValue)
            url += $"&before_id={beforeRecordId.Value}";
        if (afterRecordId.HasValue)
            url += $"&after_id={afterRecordId.Value}";

        return url;
    }

    private async Task<bool> HasRecordBeforeAsync(
        string entityId,
        string sessionId,
        long recordId,
        CancellationToken ct) =>
        (await GetRecordBatchAsync(
            entityId, sessionId, ascending: false, limit: 1,
            beforeRecordId: recordId, afterRecordId: null, ct)).Count > 0;

    private async Task<bool> HasRecordAfterAsync(
        string entityId,
        string sessionId,
        long recordId,
        CancellationToken ct) =>
        (await GetRecordBatchAsync(
            entityId, sessionId, ascending: true, limit: 1,
            beforeRecordId: null, afterRecordId: recordId, ct)).Count > 0;

    private async Task<bool> HasRecordAtAsync(
        string entityId,
        string sessionId,
        long recordId,
        CancellationToken ct)
    {
        if (recordId <= 0) return false;
        var records = await GetRecordBatchAsync(
            entityId, sessionId, ascending: true, limit: 1,
            beforeRecordId: null, afterRecordId: recordId - 1, ct);
        return records.Count == 1 && records[0].FirstRecordId == recordId;
    }

    private async Task<bool> HasRecordAtOrBeforeAsync(
        string entityId,
        string sessionId,
        long recordId,
        CancellationToken ct) =>
        await HasRecordAtAsync(entityId, sessionId, recordId, ct)
        || await HasRecordBeforeAsync(entityId, sessionId, recordId, ct);

    private async Task<bool> HasRecordAtOrAfterAsync(
        string entityId,
        string sessionId,
        long recordId,
        CancellationToken ct) =>
        await HasRecordAtAsync(entityId, sessionId, recordId, ct)
        || await HasRecordAfterAsync(entityId, sessionId, recordId, ct);

    private static MappedTranscriptRecord MapRecord(JsonElement rec, string sessionId, bool compact = false)
    {
        var id = rec.GetProperty("id").GetInt64();
        var dataJson = rec.GetProperty("data").GetString()!;
        using var data = JsonDocument.Parse(dataJson);
        var d = data.RootElement;
        var sequence = Long(d, "sequence");
        var payload = MapPayloadRef(rec, d, id);
        return new MappedTranscriptRecord(
            id,
            id,
            new UnifiedMessageRecord
            {
                Id = id,
                SessionId = Str(d, "session_id") ?? sessionId,
                Provider = Str(d, "provider"),
                Role = Str(d, "role") ?? "",
                EventType = Str(d, "event_type") ?? "",
                Content = Str(d, "content"),
                ToolName = Str(d, "tool_name"),
                ToolInput = Str(d, "tool_input"),
                ToolResult = Str(d, "tool_result"),
                ToolInputRef = compact ? MapInputRef(rec, d, id) : null,
                ToolResultRef = compact ? MapResultRef(d, id, payload) : null,
                ToolActivity = compact ? MapToolActivity(d) : null,
                PayloadRef = payload,
                MessageId = Str(d, "message_id"),
                Phase = Str(d, "phase"),
                MessageUid = Str(d, "message_uid"),
                TurnId = Str(d, "turn_id"),
                ParentToolUseId = Str(d, "parent_tool_use_id"),
                TurnOrigin = MapTurnOrigin(d),
                Epoch = Str(d, "epoch"),
                Sequence = sequence,
                Timestamp = Str(d, "timestamp") is { } ts && DateTimeOffset.TryParse(ts, out var t)
                    ? t : default,
                RecordCreatedAt = rec.TryGetProperty("createdAt", out var createdAt)
                    && createdAt.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(createdAt.GetString(), out var recordCreatedAt)
                        ? recordCreatedAt
                        : null,
                AttachmentsJson = Str(d, "attachments_json"),
            },
            compact ? 0 : Encoding.UTF8.GetByteCount(dataJson));
    }

    private static (int Count, int Bytes) BoundarySize(
        IReadOnlyList<MappedTranscriptRecord> records,
        string boundaryUid)
    {
        var count = 0;
        var bytes = 0;
        for (var i = records.Count - 1; i >= 0; i--)
        {
            var record = records[i];
            if (!string.Equals(record.Message.MessageUid, boundaryUid, StringComparison.Ordinal))
                break;
            count++;
            bytes = checked(bytes + record.InlineBytes);
        }
        return (count, bytes);
    }

    private static void EnsureBoundaryBudget(int recordCount, int inlineBytes)
    {
        if (recordCount > MaxTranscriptBoundaryRecords || inlineBytes > MaxTranscriptBoundaryBytes)
            throw new TranscriptPageTooLargeException(recordCount, inlineBytes);
    }

    internal Task<HttpResponseMessage> OpenPayloadAsync(
        string entityId, string sessionId, string provider, long recordId, string? range, CancellationToken ct) =>
        ReadCheckpointAsync(sessionId, () => OpenVisiblePayloadAsync(entityId, sessionId, provider, recordId, range, ct), ct);

    private async Task<HttpResponseMessage> OpenVisiblePayloadAsync(
        string entityId, string sessionId, string provider, long recordId, string? range, CancellationToken ct)
    {
        if (recordId <= 0 || !Guid.TryParse(entityId, out _))
            throw new KeyNotFoundException("Transcript payload record was not found in this session");
        var epoch = CurrentEpoch(provider, sessionId);
        var view = ReadView(provider, sessionId, epoch);
        var afterId = recordId - 1;
        using var doc = await GetJsonAsync(
            $"api/streams/session-messages/records?entity_id={Uri.EscapeDataString(entityId)}&order=asc&limit=1&after_id={afterId}", ct);
        var items = doc.RootElement.GetProperty("items");
        if (items.GetArrayLength() == 0 || items[0].GetProperty("id").GetInt64() != recordId)
            throw new KeyNotFoundException("Transcript payload record was not found in this session");

        var record = items[0];
        if (!record.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            throw new KeyNotFoundException("Transcript record has no payload");
        using (var data = JsonDocument.Parse(record.GetProperty("data").GetString()!))
        {
            if (Str(data.RootElement, "event_type") is not ("tool_result" or "image")
                || (Str(data.RootElement, "session_id") is { } recorded && recorded != sessionId)
                || view?.IsRemoved(Long(data.RootElement, "sequence")) == true)
                throw new KeyNotFoundException("Transcript payload is not downloadable output");
        }

        ReadView(provider, sessionId, epoch);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"api/streams/session-messages/records/{recordId}/payload");
        if (!string.IsNullOrWhiteSpace(range))
            request.Headers.TryAddWithoutValidation("Range", range);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (CurrentEpoch(provider, sessionId) == epoch)
            return response;
        response.Dispose();
        throw new TranscriptEpochChangedException();
    }

    private UnifiedSessionInfo? MapSession(JsonElement entity)
        => entity.TryGetProperty("data", out var data)
            ? MapSessionData(entity.TryGetProperty("name", out var name) ? name.GetString() : null, data)
            : null;

    /// <summary>
    /// An ai-session from its entity name and data. The entity routes return data as a JSON
    /// string; the search routes return it as an object. Both are accepted.
    /// </summary>
    private UnifiedSessionInfo? MapSessionData(string? name, JsonElement dataElement)
    {
        if (dataElement.ValueKind == JsonValueKind.String)
        {
            using var parsed = JsonDocument.Parse(dataElement.GetString()!);
            return MapSessionData(name, parsed.RootElement.Clone());
        }
        if (dataElement.ValueKind != JsonValueKind.Object) return null;
        var d = dataElement;

        var sessionId = Str(d, "session_id");
        if (sessionId == null) return null;

        var provider = Str(d, "provider") ?? "";
        var activeProvider = Str(d, "active_provider") ?? provider;
        var model = Str(d, "model");
        var inputTokens = Int(d, "input_tokens");
        var outputTokens = Int(d, "output_tokens");
        var cachedInputTokens = Int(d, "cache_read_input_tokens");
        d.TryGetProperty("prompt_cache", out var cache);
        PromptCacheUsage? promptCache = null;
        if (cache.ValueKind == JsonValueKind.Object)
        {
            try { promptCache = cache.Deserialize<PromptCacheUsage>(JsonSerializerOptions.Web); }
            catch (JsonException) { /* Optional usage must not break a session read. */ }
        }
        // Older Codex stores retained the reported totals, but updated their two fields independently.
        if (cache.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            && activeProvider.Equals("codex", StringComparison.OrdinalIgnoreCase)
            && PromptCacheCounts.From(inputTokens, cachedInputTokens) is { } legacyCodex)
            promptCache = new(legacyCodex, Partial: true);
        var reportedCost = Dbl(d, "cost_usd");
        var hasUsage = inputTokens.GetValueOrDefault() > 0 || outputTokens.GetValueOrDefault() > 0;
        // Codex subscription sessions may report no monetary charge (or a literal zero). Their
        // token usage still has an API-equivalent value, which is the useful number for suite
        // statistics. Never replace a positive provider-reported charge.
        var shouldEstimateCost = !reportedCost.HasValue
            || (activeProvider.Equals("codex", StringComparison.OrdinalIgnoreCase)
                && reportedCost <= 0
                && hasUsage);
        double? estimatedCost;
        if (activeProvider.Equals("claude-code", StringComparison.OrdinalIgnoreCase))
        {
            // Claude sessions recorded before costs accumulated across CLI processes kept only the
            // last process's total_cost_usd, often a small part of the session. Their token counters
            // did accumulate, so their estimate is a floor for the reported cost.
            var claudeEstimate = ClaudeTokenEstimate(model, inputTokens, cachedInputTokens, outputTokens);
            estimatedCost = !reportedCost.HasValue || claudeEstimate > reportedCost ? claudeEstimate : null;
        }
        else
        {
            estimatedCost = shouldEstimateCost
                ? _qualityModes.EstimateCostUsd(model, inputTokens, cachedInputTokens, outputTokens)
                : null;
        }

        return new UnifiedSessionInfo
        {
            Id = sessionId,
            Provider = provider,
            ProviderEntity = Str(d, "provider_entity"),
            ProjectName = Str(d, "project_name") ?? "",
            ProjectPath = Str(d, "project_path") ?? "",
            NodeId = Str(d, "node_id"),
            Placement = d.TryGetProperty("placement", out var placement) && placement.ValueKind == JsonValueKind.Object
                ? System.Text.Json.Nodes.JsonNode.Parse(placement.GetRawText()) as System.Text.Json.Nodes.JsonObject
                : null,
            RepositoryId = Str(d, "repository") is { } repositoryId
                && Guid.TryParse(repositoryId, out var repositoryGuid)
                    ? repositoryGuid
                    : null,
            Status = Enum.TryParse<SessionStatus>(Str(d, "status"), ignoreCase: true, out var s) ? s : SessionStatus.Stopped,
            StopReason = Str(d, "stop_reason"),
            StartedAt = Str(d, "started_at") is { } sa && DateTimeOffset.TryParse(sa, out var t) ? t : default,
            Model = model,
            ProviderSessionId = Str(d, "external_session_id"),
            Title = name,
            TitleSource = Str(d, "title_source"),
            MessageCount = Int(d, "message_count") ?? 0,
            CostUsd = estimatedCost ?? reportedCost,
            CostEstimated = estimatedCost.HasValue,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CachedInputTokens = cachedInputTokens,
            PromptCache = promptCache,
            CompactionCount = Int(d, "compaction_count"),
            // Older OpenCode snapshots stored ACP current context usage only in input_tokens.
            ContextTokens = Int(d, "context_tokens")
                ?? (provider.Equals("opencode", StringComparison.OrdinalIgnoreCase) ? inputTokens : null),
            // Provider runtime metadata is authoritative. The quality mode is only a fallback for
            // sessions whose provider did not report a live account/model-specific window.
            ContextWindow = Int(d, "context_window") ?? _qualityModes.GetContextWindow(model),
            Effort = Str(d, "effort"),
            QualityTier = Str(d, "quality_tier"),
            JobId = Str(d, "job_id") is { } j && Guid.TryParse(j, out var g) ? g : null,
            Source = Str(d, "source"),
            ExecutionProfile = Str(d, "execution_profile"),
            UserId = Str(d, "user_id"),
            OwnerAgentId = Str(d, "owner_agent_id"),
            Confidential = Bool(d, "confidential") ?? false,
            Dismissed = Bool(d, "dismissed") ?? false,
        };
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>
    /// The API-equivalent cost of a Claude session's cumulative tokens. Claude's input_tokens leaves
    /// out cache reads (cache_read_input_tokens), while the estimate counts cached input as part of
    /// input, so the reads are added back before pricing them at the cached rate.
    /// </summary>
    /// <remarks>
    /// A lower bound: cache writes (cache_creation_input_tokens, which the Claude provider records
    /// apart and Anthropic bills above the input rate) are not in it, because the model pricing has
    /// no rate for them.
    /// </remarks>
    private double? ClaudeTokenEstimate(string? model, int? inputTokens, int? cacheReadTokens, int? outputTokens)
    {
        if (!inputTokens.HasValue) return null;
        var reads = Math.Max(0, cacheReadTokens ?? 0);
        var input = (int)Math.Min(int.MaxValue, (long)Math.Max(0, inputTokens.Value) + reads);
        return _qualityModes.EstimateCostUsd(model, input, reads, outputTokens);
    }

    private static TurnOrigin? MapTurnOrigin(JsonElement data) =>
        data.TryGetProperty("turn_origin", out var origin) && origin.ValueKind == JsonValueKind.Object
            && Str(origin, "kind") is { } kind
            ? new TurnOrigin { Kind = kind, TaskId = Str(origin, "task_id") }
            : null;

    private static string? Str(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static int? Int(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static long? Long(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    private static double? Dbl(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static TranscriptPayloadRef? MapPayloadRef(JsonElement record, JsonElement data, long recordId)
    {
        if (!record.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            return null;
        return new TranscriptPayloadRef
        {
            RecordId = recordId,
            Kind = Str(data, "payload_kind") ?? "tool-output",
            Available = payload.TryGetProperty("available", out var available) && available.GetBoolean(),
            Length = payload.TryGetProperty("length", out var length) ? length.GetInt64() : 0,
            ContentType = Str(payload, "contentType") ?? "text/plain; charset=utf-8",
            Encoding = Str(payload, "encoding") ?? "utf-8",
            Sha256 = Str(payload, "sha256") ?? "",
        };
    }

    private sealed record MappedTranscriptRecord(
        long FirstRecordId,
        long LastRecordId,
        UnifiedMessageRecord Message,
        int InlineBytes);

    /// <summary>
    /// Collapses only the old Claude shape whose thinking deltas were persisted individually.
    /// The pending run deliberately survives RedLeaf request boundaries. Descending reads prepend
    /// content and replace metadata with the earlier fragment so the mapped unit is identical to
    /// an ascending read.
    /// </summary>
    private sealed class LegacyThinkingCoalescer(bool ascending, bool compact = false)
    {
        private MappedTranscriptRecord? _pending;
        private List<string?>? _chunks;
        private int _contentLength;

        public bool HasPending => _pending is not null;

        public IReadOnlyList<MappedTranscriptRecord> Push(MappedTranscriptRecord record)
        {
            if (_pending is null)
            {
                if (IsLegacyThinking(record))
                {
                    Start(record);
                    return [];
                }
                return [record];
            }

            if (CanMerge(_pending, record))
            {
                _contentLength = checked(_contentLength + (record.Message.Content?.Length ?? 0));
                if (compact)
                    EnsureBoundaryBudget(1, _contentLength);
                _chunks ??= [_pending.Message.Content];
                _chunks.Add(record.Message.Content);
                _pending = ascending
                    ? _pending with { LastRecordId = record.LastRecordId, InlineBytes = checked(_pending.InlineBytes + record.InlineBytes) }
                    : record with { LastRecordId = _pending.LastRecordId, InlineBytes = checked(_pending.InlineBytes + record.InlineBytes) };
                return [];
            }

            var completed = Flush()!;
            if (IsLegacyThinking(record))
            {
                Start(record);
                return [completed];
            }
            return [completed, record];
        }

        public MappedTranscriptRecord? Flush()
        {
            var completed = _pending;
            if (completed is not null && _chunks is not null)
            {
                if (!ascending)
                    _chunks.Reverse();
                completed.Message.Content = string.Concat(_chunks);
            }
            _pending = null;
            _chunks = null;
            return completed;
        }

        private void Start(MappedTranscriptRecord record)
        {
            _pending = record;
            _contentLength = record.Message.Content?.Length ?? 0;
        }

        private static bool CanMerge(MappedTranscriptRecord left, MappedTranscriptRecord right) =>
            IsLegacyThinking(left)
            && IsLegacyThinking(right)
            && string.Equals(left.Message.MessageUid, right.Message.MessageUid, StringComparison.Ordinal)
            && string.Equals(left.Message.Epoch, right.Message.Epoch, StringComparison.Ordinal);

        private static bool IsLegacyThinking(MappedTranscriptRecord record)
        {
            var message = record.Message;
            return message.Role == "assistant"
                && message.EventType == "thinking"
                && string.IsNullOrEmpty(message.MessageId)
                && !string.IsNullOrWhiteSpace(message.MessageUid)
                && message.PayloadRef is null
                && message.ToolName is null
                && message.ToolInput is null
                && message.ToolResult is null
                && message.Phase is null;
        }

    }
}
