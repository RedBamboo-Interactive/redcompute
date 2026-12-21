using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using RedCompute.App.Data;

namespace RedCompute.App.Services;

/// <summary>
/// One Leaf Voice call as <c>GET /voice-session/sessions</c> and <c>voice-session.updated</c> show it. Content-free
/// by construction: it is built only from <see cref="VoiceCallRow"/>, which holds no SDP, instructions, history,
/// transcript, voice prompt, token or relay credential. Every member is always written, null included.
/// </summary>
public sealed class VoiceCallRecord
{
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string Id { get; init; }

    /// <summary>The provider's name under the voice-session capability, as <c>/status</c> lists it.</summary>
    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string Provider { get; init; }

    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Model { get; init; }

    [JsonPropertyName("isRoom"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public bool IsRoom { get; init; }

    [JsonPropertyName("discussionId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? DiscussionId { get; init; }

    [JsonPropertyName("originApp"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? OriginApp { get; init; }

    /// <summary><c>connecting</c>, <c>active</c>, <c>closed</c> or <c>failed</c>.</summary>
    [JsonPropertyName("status"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string Status { get; init; }

    [JsonPropertyName("createdAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("connectedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTimeOffset? ConnectedAt { get; init; }

    [JsonPropertyName("closedAt"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>connectedAt to closedAt; null until closed, and for a call that never connected.</summary>
    [JsonPropertyName("durationMs"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? DurationMs { get; init; }

    [JsonPropertyName("endReason"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? EndReason { get; init; }

    [JsonPropertyName("errorCode"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("delegationCount"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int DelegationCount { get; init; }

    internal static VoiceCallRecord From(VoiceCallRow row) => new()
    {
        Id = row.Id,
        Provider = row.Provider,
        Model = row.Model,
        IsRoom = row.IsRoom,
        DiscussionId = row.DiscussionId,
        OriginApp = row.OriginApp,
        Status = row.Status,
        CreatedAt = row.CreatedAt.ToUniversalTime(),
        ConnectedAt = row.ConnectedAt?.ToUniversalTime(),
        ClosedAt = row.ClosedAt?.ToUniversalTime(),
        DurationMs = row.ConnectedAt is { } connected && row.ClosedAt is { } closed
            ? Math.Max(0, (long)(closed - connected).TotalMilliseconds) : null,
        EndReason = row.EndReason,
        ErrorCode = row.ErrorCode,
        DelegationCount = row.DelegationCount,
    };
}

/// <summary>Where <see cref="VoiceSessionCoordinator"/> hands call records. Must return at once and never throw.</summary>
internal interface IVoiceCallRecorder
{
    /// <param name="row">A snapshot the recorder owns from now on.</param>
    /// <param name="announce">False for a quiet activity refresh that changes no listed field.</param>
    void Submit(VoiceCallRow row, bool announce = true);
}

/// <summary>
/// Persists <see cref="VoiceCallRow"/> snapshots in the job database, in order, on one background writer, so a live
/// call never waits on SQLite. Each persisted change is then raised as <see cref="Changed"/>. A call that already
/// ended is never rewritten. Failures are logged and dropped: a record is bookkeeping, never part of the call.
/// </summary>
public sealed class VoiceCallRecordStore : IVoiceCallRecorder, IAsyncDisposable
{
    public const int DefaultListLimit = 200;
    public const int MaxListLimit = 5000;

    private readonly Func<RedComputeDbContext> _dbFactory;
    private readonly Action<string> _log;
    private readonly Channel<object> _queue = Channel.CreateUnbounded<object>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Task _writer;

    public VoiceCallRecordStore(Func<RedComputeDbContext> dbFactory, Action<string> log)
    {
        _dbFactory = dbFactory;
        _log = log;
        _writer = Task.Run(RunWriterAsync);
    }

    /// <summary>Raised on the writer after a change was stored (or failed to store: the call is still live).</summary>
    public event Action<VoiceCallRecord>? Changed;

    void IVoiceCallRecorder.Submit(VoiceCallRow row, bool announce)
    {
        if (!_queue.Writer.TryWrite(new Pending(row, announce)))
            _log($"[Voice] Call record {row.Id} dropped: the record writer has stopped");
    }

    /// <summary>
    /// Closes every call a previous process left <c>connecting</c> or <c>active</c>: <c>closed</c>,
    /// <c>host_restart</c>, at its last known activity. Run once at startup, before any call is admitted.
    /// </summary>
    public int ReconcileInterruptedCalls()
    {
        using var db = _dbFactory();
        var open = db.VoiceCalls
            .Where(call => call.Status == VoiceCallStatuses.Connecting || call.Status == VoiceCallStatuses.Active)
            .ToList();
        foreach (var call in open)
        {
            call.Status = VoiceCallStatuses.Closed;
            call.EndReason = VoiceCallEndReasons.HostRestart;
            call.ClosedAt = call.LastActivityAt < call.CreatedAt ? call.CreatedAt : call.LastActivityAt;
            if (call.ConnectedAt is { } connected && call.ClosedAt < connected) call.ClosedAt = connected;
        }
        if (open.Count > 0) db.SaveChanges();
        return open.Count;
    }

    /// <summary>
    /// Newest first. <paramref name="userId"/> null with <paramref name="everyone"/> false sees nothing.
    /// </summary>
    public (IReadOnlyList<VoiceCallRecord> Items, int Total) List(string? userId, bool everyone,
        DateTimeOffset? since, int limit)
    {
        if (!everyone && string.IsNullOrWhiteSpace(userId)) return ([], 0);
        using var db = _dbFactory();
        IQueryable<VoiceCallRow> query = db.VoiceCalls.AsNoTracking();
        if (!everyone) query = query.Where(call => call.UserId == userId);
        if (since is { } from)
        {
            // Stored as round-trip UTC text, so the bound must be UTC too.
            var utc = from.ToUniversalTime();
            query = query.Where(call => call.CreatedAt >= utc);
        }
        var total = query.Count();
        var rows = query.OrderByDescending(call => call.CreatedAt).ThenByDescending(call => call.Id)
            .Take(Math.Clamp(limit, 1, MaxListLimit)).ToList();
        return (rows.Select(VoiceCallRecord.From).ToList(), total);
    }

    /// <summary>Waits, at most <paramref name="timeout"/>, until everything submitted before the call is stored.</summary>
    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(done)) return _writer.IsCompleted;
        try
        {
            await done.Task.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { _log("[Voice] Call record writer did not finish within 5 s"); }
    }

    private sealed record Pending(VoiceCallRow Row, bool Announce);

    private async Task RunWriterAsync()
    {
        await foreach (var item in _queue.Reader.ReadAllAsync())
        {
            if (item is TaskCompletionSource flush)
            {
                flush.TrySetResult();
                continue;
            }
            var pending = (Pending)item;
            bool announce;
            try { announce = await PersistAsync(pending.Row) && pending.Announce; }
            catch (Exception ex)
            {
                _log($"[Voice] Call record {pending.Row.Id} could not be stored: {ex.GetType().Name}: {ex.Message}");
                announce = pending.Announce;
            }
            if (!announce) continue;
            try { Changed?.Invoke(VoiceCallRecord.From(pending.Row)); }
            catch (Exception ex) { _log($"[Voice] Call record listener failed for {pending.Row.Id}: {ex.GetType().Name}"); }
        }
    }

    /// <summary>False when the stored call had already ended, so nothing changed.</summary>
    private async Task<bool> PersistAsync(VoiceCallRow row)
    {
        await using var db = _dbFactory();
        var stored = await db.VoiceCalls.FindAsync(row.Id);
        if (stored is null) db.VoiceCalls.Add(row.Copy());
        else if (VoiceCallStatuses.IsTerminal(stored.Status)) return false;
        else db.Entry(stored).CurrentValues.SetValues(row);
        await db.SaveChangesAsync();
        return true;
    }
}
