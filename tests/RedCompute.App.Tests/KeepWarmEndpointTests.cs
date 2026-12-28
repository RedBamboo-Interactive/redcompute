using System.Reflection;
using System.Text.Json;
using RedCompute.App.Services.CacheKeepWarm;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>The JSON the clients read: a session's <c>promptCache</c> and a provider's usage, with keep-warm laid over both.</summary>
[Collection("Unified session endpoint mapping")]
public sealed class KeepWarmEndpointTests : IDisposable
{
    public interface IUsageProvider : SessionWorkStateTests.ITestProvider, IProviderUsageSource;

    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(), "keep-warm-endpoint", Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _requestAt = DateTimeOffset.UtcNow.AddMinutes(-10);
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly KeepWarmFakes.Provider _warm;
    private readonly CacheKeepWarmCoordinator _coordinator;
    private readonly IUsageProvider _claude = DispatchProxy.Create<IUsageProvider, ClaudeCostFloorTests.ClaudeProvider>();

    public KeepWarmEndpointTests()
    {
        _warm = KeepWarmFakes.Provider.Claude(() => _now);
        _coordinator = new([_warm], new KeepWarmFakes.Sessions(), new CacheKeepWarmStore(Path.Combine(_root, "redcompute.db")),
            new KeepWarmFakes.Jobs(), _ => new ModelTokenPricing(4, 0.4, 20), (_, _) => { }, (_, _) => { }, () => _now);
        _warm.Add(_requestAt, "session-1");
        ((ClaudeCostFloorTests.ClaudeProvider)(object)_claude).PromptCache =
            new(new(100_000, 99_500), LatestRequest: new(100_000, 99_500), LastRequestAt: _requestAt, TtlSeconds: 3600);
    }

    [Fact]
    public async Task A_session_shows_the_planned_refresh_then_what_it_did()
    {
        var planned = await Cache("GET", "/ai-session/sessions/{id}", body => body.GetProperty("session"));
        Assert.Equal(_requestAt, planned.GetProperty("lastRequestAt").GetDateTimeOffset());
        Assert.Equal(3600, planned.GetProperty("ttlSeconds").GetInt32());
        Assert.Equal(JsonValueKind.Null, planned.GetProperty("guaranteedSeconds").ValueKind);
        var warm = planned.GetProperty("keepWarm");
        Assert.Equal(_requestAt.AddMinutes(57), warm.GetProperty("nextRefreshAt").GetDateTimeOffset());
        Assert.Equal(0, warm.GetProperty("refreshes").GetInt32());
        Assert.Equal(JsonValueKind.Null, warm.GetProperty("lastRefreshedAt").ValueKind);

        _now = _requestAt.AddMinutes(57);
        _coordinator.Sweep();
        await _coordinator.SettleAsync();
        var refreshed = await Cache("POST", "/ai-session/sessions/{id}/resume", body => body);
        // The last real request stays the last real request.
        Assert.Equal(_requestAt, refreshed.GetProperty("lastRequestAt").GetDateTimeOffset());
        warm = refreshed.GetProperty("keepWarm");
        Assert.Equal(1, warm.GetProperty("refreshes").GetInt32());
        Assert.Equal(_now, warm.GetProperty("lastRefreshedAt").GetDateTimeOffset());
        Assert.Equal(_now.AddHours(1), warm.GetProperty("warmUntil").GetDateTimeOffset());
        Assert.Equal(_requestAt.AddMinutes(114), warm.GetProperty("nextRefreshAt").GetDateTimeOffset());
        Assert.Equal((99_400 * 0.4 + 600 * 4 * 2 + 4 * 20) / 1e6, warm.GetProperty("refreshCostUsd").GetDouble(), precision: 6);
    }

    [Fact]
    public async Task A_providers_usage_shows_the_setting_and_the_last_seven_days()
    {
        _now = _requestAt.AddMinutes(57);
        _coordinator.Sweep();
        await _coordinator.SettleAsync();
        _warm.KeepConversationsWarm = false;

        var usage = await Invoke("GET", "/ai-session/providers/{provider}/usage", body => body.GetProperty("keepWarm"));
        Assert.False(usage.GetProperty("enabled").GetBoolean());
        Assert.Equal(7, usage.GetProperty("days").GetInt32());
        Assert.Equal(1, usage.GetProperty("refreshes").GetInt32());

        // A host without keep-warm says so with null, not with zeros.
        var (_, none) = await ClaudeCostFloorTests.InvokeOnLiveSessionAsync("GET", "/ai-session/providers/{provider}/usage", null,
            body => body.GetProperty("keepWarm"), _claude);
        Assert.Equal(JsonValueKind.Null, none.ValueKind);
    }

    private Task<JsonElement> Cache(string method, string pattern, Func<JsonElement, JsonElement> session)
        => Invoke(method, pattern, body => session(body).GetProperty("promptCache"));

    private async Task<JsonElement> Invoke(string method, string pattern, Func<JsonElement, JsonElement> select)
        => (await ClaudeCostFloorTests.InvokeOnLiveSessionAsync(method, pattern, null, select, _claude, _coordinator)).Session;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
