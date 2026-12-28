using System.IO;
using Microsoft.Data.Sqlite;
using RedCompute.App.Data;
using RedCompute.Core.Sessions;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services.CacheKeepWarm;

/// <summary>How a refresh ended, as stored.</summary>
internal static class CacheRefreshOutcomes
{
    /// <summary>In flight. One left by a process that died becomes <see cref="Failed"/> at the next start.</summary>
    public const string Started = "started";
    /// <summary>It read the conversation from cache, so the cache's lifetime started again.</summary>
    public const string Refreshed = "refreshed";
    /// <summary>It read little from cache: the cache was gone.</summary>
    public const string Cold = "cold";
    public const string ShorterLifetime = "shorter-lifetime";
    public const string UsageLimited = "usage-limited";
    public const string Failed = "failed";
}

/// <summary>One refresh.</summary>
/// <param name="SessionId">The session clients know.</param>
/// <param name="NativeSessionId">The provider's session that was refreshed; another one after a provider switch.</param>
/// <param name="RequestAt">The session's last real request when the refresh ran: what it kept alive.</param>
internal sealed record CacheRefreshRecord(long Id, string Provider, string SessionId, string NativeSessionId, string? Model,
    DateTimeOffset RequestAt, DateTimeOffset StartedAt, TimeSpan Lifetime, string Outcome,
    long? InputTokens = null, long? CachedTokens = null, long? WrittenTokens = null, long? OutputTokens = null,
    long? StartupTokens = null, double? CostUsd = null, string? Error = null, Guid? JobId = null, DateTimeOffset? CompletedAt = null)
{
    /// <summary>The refresh used tokens and nobody knows what they cost.</summary>
    public bool CostUnknown => InputTokens is not null && CostUsd is null;
}

/// <summary>One real request that found a cache only a refresh had kept alive.</summary>
internal sealed record CacheRewriteAvoided(string Provider, string SessionId, string NativeSessionId, string? Model,
    DateTimeOffset PreviousRequestAt, DateTimeOffset RequestAt, long CachedTokens, long TokensSaved, double? GrossSavedUsd);

/// <summary>
/// Every cache refresh and every rewrite one avoided, durable in RedCompute's own SQLite database, with the
/// per-session totals kept in memory: session reads and events ask for them all the time.
/// </summary>
internal sealed class CacheKeepWarmStore
{
    public const int UsageDays = 7;

    private readonly string _connectionString;
    private readonly object _gate = new();
    private readonly Dictionary<string, Totals> _totals = new(StringComparer.Ordinal);
    /// <summary>The refreshes since each provider session's latest refreshed real request.</summary>
    private readonly Dictionary<(string Provider, string NativeId), List<CacheRefreshRecord>> _current = [];

    /// <summary>
    /// The sums of one session or one period. A sum is unknown (null) once a part of it is, never partial; a
    /// refresh that failed before it used a token adds nothing.
    /// </summary>
    private sealed class Totals
    {
        private DateTimeOffset? _lastRefreshedAt, _warmUntil;
        private int _refreshes, _avoided;
        private long _tokensSaved;
        private double? _cost = 0, _gross = 0;

        public void Add(CacheRefreshRecord refresh)
        {
            _cost = refresh.CostUnknown ? null : _cost + (refresh.CostUsd ?? 0);
            if (refresh.Outcome != CacheRefreshOutcomes.Refreshed) return;
            _refreshes++;
            if (_lastRefreshedAt >= refresh.StartedAt) return;
            _lastRefreshedAt = refresh.StartedAt;
            _warmUntil = refresh.StartedAt + refresh.Lifetime;
        }

        public void Add(CacheRewriteAvoided avoided)
        {
            _avoided++;
            _tokensSaved += avoided.TokensSaved;
            _gross += avoided.GrossSavedUsd;
        }

        public PromptCacheKeepWarm ForSession(DateTimeOffset? nextRefreshAt)
            => new(_lastRefreshedAt, _warmUntil, nextRefreshAt, _refreshes, _cost, _avoided, _tokensSaved, _gross, _gross - _cost);

        public ProviderKeepWarmUsage ForProvider(bool enabled)
            => new(enabled, UsageDays, _refreshes, _cost, _avoided, _tokensSaved, _gross, _gross - _cost);
    }

    public CacheKeepWarmStore(string? databasePath = null)
    {
        var usePooling = databasePath is null;
        databasePath ??= ComputeStorage.Current.Database;
        if (Path.GetDirectoryName(databasePath) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = RedComputeDbContext.DatabaseFileName(databasePath),
            Pooling = usePooling,
            DefaultTimeout = 5,
        }.ToString();
        EnsureSchema();
        Load();
    }

    /// <summary>
    /// What keep-warm did, and plans, for the session clients know as <paramref name="sessionId"/>; null when nothing
    /// was recorded and nothing is planned.
    /// </summary>
    public PromptCacheKeepWarm? ForSession(string sessionId, DateTimeOffset? nextRefreshAt = null)
    {
        lock (_gate)
            return (_totals.GetValueOrDefault(sessionId) ?? (nextRefreshAt is null ? null : new Totals()))?.ForSession(nextRefreshAt);
    }

    /// <summary>The refreshes made since the provider session's real request at <paramref name="requestAt"/>, oldest first.</summary>
    public IReadOnlyList<CacheRefreshRecord> Since(string provider, string nativeSessionId, DateTimeOffset requestAt)
    {
        lock (_gate)
            return _current.TryGetValue((provider, nativeSessionId), out var refreshes)
                ? refreshes.Where(refresh => refresh.RequestAt == requestAt).ToArray() : [];
    }

    /// <summary>Records that a refresh is about to start, so a crash cannot make it run again.</summary>
    public CacheRefreshRecord Begin(CacheRefreshRecord refresh)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO PromptCacheRefreshes (Provider, SessionId, NativeSessionId, Model, RequestAt, StartedAt, LifetimeSeconds, Outcome)
                VALUES ($provider, $session, $native, $model, $requestAt, $startedAt, $lifetime, $outcome)
                RETURNING Id
                """;
            Add(command, "$provider", refresh.Provider);
            Add(command, "$session", refresh.SessionId);
            Add(command, "$native", refresh.NativeSessionId);
            Add(command, "$model", refresh.Model);
            Add(command, "$requestAt", refresh.RequestAt.UtcTicks);
            Add(command, "$startedAt", refresh.StartedAt.UtcTicks);
            Add(command, "$lifetime", (long)refresh.Lifetime.TotalSeconds);
            Add(command, "$outcome", refresh.Outcome);
            var begun = refresh with { Id = (long)command.ExecuteScalar()! };
            Remember(begun);
            return begun;
        }
    }

    /// <summary>Records how a refresh ended.</summary>
    public void Complete(CacheRefreshRecord refresh)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE PromptCacheRefreshes SET Model = $model, CompletedAt = $completedAt, Outcome = $outcome,
                    InputTokens = $input, CachedTokens = $cached, WrittenTokens = $written, OutputTokens = $output,
                    StartupTokens = $startup, CostUsd = $cost, JobId = $job, Error = $error
                WHERE Id = $id
                """;
            Add(command, "$id", refresh.Id);
            Add(command, "$model", refresh.Model);
            Add(command, "$completedAt", refresh.CompletedAt?.UtcTicks);
            Add(command, "$outcome", refresh.Outcome);
            Add(command, "$input", refresh.InputTokens);
            Add(command, "$cached", refresh.CachedTokens);
            Add(command, "$written", refresh.WrittenTokens);
            Add(command, "$output", refresh.OutputTokens);
            Add(command, "$startup", refresh.StartupTokens);
            Add(command, "$cost", refresh.CostUsd);
            Add(command, "$job", refresh.JobId?.ToString());
            Add(command, "$error", refresh.Error);
            command.ExecuteNonQuery();
            Remember(refresh);
            Session(refresh.SessionId).Add(refresh);
        }
    }

    /// <summary>
    /// Books the provider's refreshes that started before <paramref name="before"/> at <paramref name="price"/>, where
    /// it gives one. Returns how many costs changed.
    /// </summary>
    public int Reprice(string provider, DateTimeOffset before, Func<CacheRefreshRecord, double?> price)
    {
        lock (_gate)
        {
            using var connection = Open();
            var changes = ReadRefreshes(connection, "Provider = $provider AND CostUsd IS NOT NULL", provider)
                .Where(refresh => refresh.StartedAt < before)
                .Select(refresh => (refresh.Id, Old: refresh.CostUsd!.Value, New: price(refresh)))
                .Where(change => change.New is { } cost && Math.Abs(cost - change.Old) > 0.0001)
                .ToArray();
            if (changes.Length == 0) return 0;
            using (var transaction = connection.BeginTransaction())
            {
                foreach (var (id, _, cost) in changes)
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = "UPDATE PromptCacheRefreshes SET CostUsd = $cost WHERE Id = $id";
                    Add(command, "$id", id);
                    Add(command, "$cost", cost);
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            _totals.Clear();
            _current.Clear();
            Read(connection);
            return changes.Length;
        }
    }

    /// <summary>Forgets a refresh that never ran, or that RedCompute's own shutdown ended.</summary>
    public void Discard(CacheRefreshRecord refresh)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM PromptCacheRefreshes WHERE Id = $id";
            Add(command, "$id", refresh.Id);
            command.ExecuteNonQuery();
            if (_current.TryGetValue((refresh.Provider, refresh.NativeSessionId), out var refreshes))
                refreshes.RemoveAll(other => other.Id == refresh.Id);
        }
    }

    /// <summary>Records an avoided rewrite, once per real request; false when it already was.</summary>
    public bool Record(CacheRewriteAvoided avoided)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO PromptCacheRewritesAvoided (Provider, SessionId, NativeSessionId, Model,
                    PreviousRequestAt, RequestAt, CachedTokens, TokensSaved, GrossSavedUsd)
                VALUES ($provider, $session, $native, $model, $previous, $requestAt, $cached, $saved, $gross)
                """;
            Add(command, "$provider", avoided.Provider);
            Add(command, "$session", avoided.SessionId);
            Add(command, "$native", avoided.NativeSessionId);
            Add(command, "$model", avoided.Model);
            Add(command, "$previous", avoided.PreviousRequestAt.UtcTicks);
            Add(command, "$requestAt", avoided.RequestAt.UtcTicks);
            Add(command, "$cached", avoided.CachedTokens);
            Add(command, "$saved", avoided.TokensSaved);
            Add(command, "$gross", avoided.GrossSavedUsd);
            if (command.ExecuteNonQuery() == 0) return false;
            Session(avoided.SessionId).Add(avoided);
            return true;
        }
    }

    /// <summary>What keep-warm did for a provider in the <see cref="UsageDays"/> days before <paramref name="now"/>.</summary>
    public ProviderKeepWarmUsage Usage(string provider, bool enabled, DateTimeOffset now)
    {
        var since = now.AddDays(-UsageDays).UtcTicks;
        var totals = new Totals();
        using var connection = Open();
        // One still in flight has no cost yet.
        foreach (var refresh in ReadRefreshes(connection, "Provider = $provider AND StartedAt >= $since AND Outcome <> 'started'", provider, since))
            totals.Add(refresh);
        foreach (var avoided in ReadAvoided(connection, "Provider = $provider AND RequestAt >= $since", provider, since))
            totals.Add(avoided);
        return totals.ForProvider(enabled);
    }

    private Totals Session(string sessionId)
        => _totals.TryGetValue(sessionId, out var totals) ? totals : _totals[sessionId] = new();

    private void Remember(CacheRefreshRecord refresh)
    {
        var key = (refresh.Provider, refresh.NativeSessionId);
        if (!_current.TryGetValue(key, out var refreshes)) _current[key] = refreshes = [];
        // A later real request ends the earlier one's refreshes; a late answer for that one changes nothing here.
        if (refreshes.Count > 0 && refreshes[0].RequestAt > refresh.RequestAt) return;
        refreshes.RemoveAll(other => other.RequestAt != refresh.RequestAt || other.Id == refresh.Id);
        refreshes.Add(refresh);
    }

    private void Load()
    {
        using var connection = Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                UPDATE PromptCacheRefreshes SET Outcome = 'failed', Error = 'RedCompute ended during the refresh'
                WHERE Outcome = 'started'
                """;
            command.ExecuteNonQuery();
        }
        Read(connection);
    }

    private void Read(SqliteConnection connection)
    {
        foreach (var refresh in ReadRefreshes(connection, "1 = 1"))
        {
            Session(refresh.SessionId).Add(refresh);
            Remember(refresh);
        }
        foreach (var avoided in ReadAvoided(connection, "1 = 1")) Session(avoided.SessionId).Add(avoided);
    }

    private static IEnumerable<CacheRefreshRecord> ReadRefreshes(SqliteConnection connection, string where,
        string? provider = null, long? since = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Id, Provider, SessionId, NativeSessionId, Model, RequestAt, StartedAt, LifetimeSeconds, Outcome,
                InputTokens, CachedTokens, WrittenTokens, OutputTokens, StartupTokens, CostUsd, Error, JobId, CompletedAt
            FROM PromptCacheRefreshes WHERE {where} ORDER BY Id
            """;
        AddPeriod(command, provider, since);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), Text(reader, 4),
                At(reader.GetInt64(5)), At(reader.GetInt64(6)), TimeSpan.FromSeconds(reader.GetInt64(7)), reader.GetString(8),
                Number(reader, 9), Number(reader, 10), Number(reader, 11), Number(reader, 12), Number(reader, 13),
                reader.IsDBNull(14) ? null : reader.GetDouble(14), Text(reader, 15),
                Guid.TryParse(Text(reader, 16), out var job) ? job : null,
                Number(reader, 17) is { } completed ? At(completed) : null);
    }

    private static IEnumerable<CacheRewriteAvoided> ReadAvoided(SqliteConnection connection, string where,
        string? provider = null, long? since = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT Provider, SessionId, NativeSessionId, Model, PreviousRequestAt, RequestAt, CachedTokens, TokensSaved, GrossSavedUsd
            FROM PromptCacheRewritesAvoided WHERE {where} ORDER BY Id
            """;
        AddPeriod(command, provider, since);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return new(reader.GetString(0), reader.GetString(1), reader.GetString(2), Text(reader, 3),
                At(reader.GetInt64(4)), At(reader.GetInt64(5)), reader.GetInt64(6), reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetDouble(8));
    }

    private static void AddPeriod(SqliteCommand command, string? provider, long? since)
    {
        if (provider is not null) Add(command, "$provider", provider);
        if (since is not null) Add(command, "$since", since);
    }

    private static DateTimeOffset At(long utcTicks) => new(utcTicks, TimeSpan.Zero);
    private static string? Text(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    private static long? Number(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetInt64(column);
    private static void Add(SqliteCommand command, string name, object? value)
        => command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private void EnsureSchema()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        // Times are UTC ticks: the request a refresh kept alive is matched exactly.
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS PromptCacheRefreshes (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Provider TEXT NOT NULL,
                SessionId TEXT NOT NULL,
                NativeSessionId TEXT NOT NULL,
                Model TEXT NULL,
                RequestAt INTEGER NOT NULL,
                StartedAt INTEGER NOT NULL,
                CompletedAt INTEGER NULL,
                LifetimeSeconds INTEGER NOT NULL,
                Outcome TEXT NOT NULL,
                InputTokens INTEGER NULL,
                CachedTokens INTEGER NULL,
                WrittenTokens INTEGER NULL,
                OutputTokens INTEGER NULL,
                StartupTokens INTEGER NULL,
                CostUsd REAL NULL,
                JobId TEXT NULL,
                Error TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_PromptCacheRefreshes_Provider ON PromptCacheRefreshes(Provider, StartedAt);
            CREATE TABLE IF NOT EXISTS PromptCacheRewritesAvoided (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Provider TEXT NOT NULL,
                SessionId TEXT NOT NULL,
                NativeSessionId TEXT NOT NULL,
                Model TEXT NULL,
                PreviousRequestAt INTEGER NOT NULL,
                RequestAt INTEGER NOT NULL,
                CachedTokens INTEGER NOT NULL,
                TokensSaved INTEGER NOT NULL,
                GrossSavedUsd REAL NULL,
                UNIQUE (Provider, NativeSessionId, PreviousRequestAt)
            );
            CREATE INDEX IF NOT EXISTS IX_PromptCacheRewritesAvoided_Provider ON PromptCacheRewritesAvoided(Provider, RequestAt);
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
