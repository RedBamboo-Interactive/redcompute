using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.Plugin.Codex;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>Which stored sessions the providers offer to the cache keep-warm sweep, from the real plugin databases.</summary>
[Collection("Plugin database path")]
public sealed class KeepWarmSessionsTests : IDisposable
{
    private static readonly DateTimeOffset RequestAt = DateTimeOffset.UtcNow.AddMinutes(-50);

    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "keep-warm-sessions", Guid.NewGuid().ToString("N"));
    private readonly string _claudePath = ClaudeDbContext.DbPath;
    private readonly string _codexPath = CodexDbContext.DbPath;
    private readonly ClaudeSessionStore _claudeStore = new();
    private readonly CodexSessionStore _codexStore = new();
    private readonly ClaudeSessionService _claude;
    private readonly CodexInteractiveService _codex;

    public KeepWarmSessionsTests()
    {
        Directory.CreateDirectory(_root);
        ClaudeDbContext.DbPath = Path.Combine(_root, "claude.db");
        CodexDbContext.DbPath = Path.Combine(_root, "codex.db");
        using (var db = new ClaudeDbContext()) db.Initialize();
        using (var db = new CodexDbContext()) db.Initialize();
        _claude = new ClaudeSessionService(new ClaudeConfig(), new ClaudeDeveloperInstructionsTests.MemoryJobTracker(), _claudeStore,
            new ClaudeDeveloperInstructionsTests.NullQualityModes(), () => null, (_, _) => { });
        _codex = new CodexInteractiveService(new CodexConfig(), _codexStore, null!, null!, null!, null!, null!, () => null, (_, _) => { });
    }

    [Theory]
    [InlineData(3600, null, true)]
    [InlineData(300, null, false)]
    [InlineData(null, null, false)] // unknown lifetime
    [InlineData(3600, PromptCacheInvalidations.ModelChanged, false)]
    [InlineData(3600, PromptCacheInvalidations.Compacted, false)]
    public void Claude_offers_only_a_valid_cache_whose_last_request_reported_an_hour(int? ttl, string? invalidatedBy, bool offered)
    {
        SaveClaude("s", ttl, invalidatedBy);
        Assert.Equal(offered, _claude.GetKeepWarmCandidate("s") is not null);
        Assert.Equal(offered ? 1 : 0, _claude.GetKeepWarmCandidates(RequestAt.AddHours(-1)).Count);
    }

    [Fact]
    public void A_drop_to_five_minutes_ends_it_at_once_and_a_real_hour_brings_it_back()
    {
        SaveClaude("s", 3600);
        Assert.Equal(TimeSpan.FromHours(1), _claude.GetKeepWarmCandidate("s")!.Lifetime);
        SaveClaude("s", 300);
        Assert.Null(_claude.GetKeepWarmCandidate("s"));
        SaveClaude("s", 3600);
        Assert.NotNull(_claude.GetKeepWarmCandidate("s"));
    }

    [Fact]
    public void Neither_a_dismissed_session_nor_one_without_a_native_thread_or_a_last_request_is_offered()
    {
        SaveClaude("dismissed", 3600, change: record => record.Dismissed = true);
        SaveClaude("no-thread", 3600, change: record => record.ClaudeSessionId = null);
        SaveClaude("no-request", 3600, change: record => record.PromptCache = record.PromptCache! with { LastRequestAt = null });
        Assert.Empty(_claude.GetKeepWarmCandidates(RequestAt.AddHours(-1)));
        Assert.Null(_claude.GetKeepWarmCandidate("dismissed"));
        Assert.Null(_claude.GetKeepWarmCandidate("unknown"));
    }

    [Theory]
    [InlineData("gpt-6.2-sol", 1800, null, true)]
    [InlineData("gpt-6.2-sol", null, null, false)] // no request observed on a model with a documented minimum
    [InlineData("gpt-5.1", 1800, null, false)]     // the next request runs an older model
    [InlineData("gpt-6.2-sol", 1800, PromptCacheInvalidations.Compacted, false)]
    public void Codex_offers_only_the_documented_thirty_minutes(string model, int? guaranteed, string? invalidatedBy, bool offered)
    {
        SaveCodex("c", model, guaranteed, invalidatedBy);
        var candidate = _codex.GetKeepWarmCandidate("c");
        Assert.Equal(offered, candidate is not null);
        if (offered)
        {
            Assert.Equal(TimeSpan.FromMinutes(30), candidate!.Lifetime);
            Assert.Equal(RequestAt, candidate.LastRequestAt);
            Assert.Equal(1_000, candidate.ContextTokens);
        }
        Assert.Equal(offered ? 1 : 0, _codex.GetKeepWarmCandidates(RequestAt.AddHours(-1)).Count);
    }

    [Fact]
    public void The_stores_list_by_last_activity()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, at) in new[] { ("a", now.AddMinutes(-10)), ("b", now.AddMinutes(-59)), ("old", now.AddMinutes(-61)), ("older", now.AddDays(-2)) })
        {
            SaveClaude(id, 3600, change: record => record.LastActivity = at);
            SaveCodex(id, "gpt-6.2-sol", 1800, change: record => record.LastActivity = at);
        }
        string[] recent = ["a", "b"];
        Assert.Equal(recent, _claudeStore.GetSessionsActiveSince(now.AddHours(-1)).Select(record => record.Id).Order());
        Assert.Equal(recent, _codexStore.GetSessionsActiveSince(now.AddHours(-1)).Select(record => record.Id).Order());
    }

    [Fact]
    public void A_message_steered_into_a_running_turn_is_not_a_second_turn()
    {
        void Claude(string role, string type, string? uid) => _claudeStore.AddMessage(new ClaudeMessageRecord
        {
            SessionId = "s", Role = role, EventType = type, Content = "x", MessageUid = uid, Timestamp = DateTimeOffset.UtcNow,
        });
        void Codex(string role, string type, string? uid) => _codexStore.AddMessage(new CodexMessageRecord
        {
            SessionId = "s", Role = role, EventType = type, Content = "x", MessageUid = uid, Timestamp = DateTimeOffset.UtcNow,
        });
        foreach (var (add, count) in new (Action<string, string, string?>, Func<int>)[]
                 { (Claude, () => _claudeStore.CountUserTurns("s")), (Codex, () => _codexStore.CountUserTurns("s")) })
        {
            Assert.Equal(0, count());
            add("user", "text", "u1");
            Assert.Equal(1, count());
            add("assistant", "text", "a1");
            add("user", "text", "u2");
            add("assistant", "tool_use", "a1");
            Assert.Equal(1, count());
            add("user", "text", "u3");
            add("assistant", "text", "a2");
            Assert.Equal(2, count());
        }
    }

    private void SaveClaude(string id, int? ttl, string? invalidatedBy = null, Action<ClaudeSessionRecord>? change = null)
    {
        var record = _claudeStore.FindSession(id) ?? new ClaudeSessionRecord
        {
            Id = id, ProjectName = "T", ProjectPath = _root, Status = "Idle", ClaudeSessionId = Guid.NewGuid().ToString(),
            StartedAt = RequestAt.AddHours(-1), LastActivity = RequestAt.AddMinutes(1), Model = "claude-opus-5-6",
        };
        record.PromptCache = new(new(1_000, 900), LatestRequest: new(1_000, 900), LastRequestAt: RequestAt, TtlSeconds: ttl, InvalidatedBy: invalidatedBy);
        change?.Invoke(record);
        _claudeStore.SaveSession(record);
    }

    private void SaveCodex(string id, string model, int? guaranteed, string? invalidatedBy = null, Action<CodexSessionRecord>? change = null)
    {
        var record = new CodexSessionRecord
        {
            Id = id, ProjectName = "T", ProjectPath = _root, Status = "Idle", ThreadId = Guid.NewGuid().ToString(),
            StartedAt = RequestAt.AddHours(-1), LastActivity = RequestAt.AddMinutes(1), Model = model,
            PromptCache = new(new(1_000, 900), LatestRequest: new(1_000, 900), LastRequestAt: RequestAt,
                InvalidatedBy: invalidatedBy, GuaranteedSeconds: guaranteed),
        };
        change?.Invoke(record);
        _codexStore.SaveSession(record);
    }

    public void Dispose()
    {
        ClaudeDbContext.DbPath = _claudePath;
        CodexDbContext.DbPath = _codexPath;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
