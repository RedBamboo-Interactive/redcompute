using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Plugin.Codex;

/// <summary>
/// Reads provider-wide ChatGPT quota state from Codex App Server and keeps the relevant account
/// snapshot warm with the incremental notifications emitted by interactive connections.
/// </summary>
internal sealed class CodexAccountUsageService
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    private const string SparkLimitId = "codex_bengalfox";

    private readonly CodexConfig _config;
    private readonly Action<string, Guid?> _log;
    private readonly IExecutionHost? _host;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _cacheLock = new();
    private ProviderUsageSnapshot? _cached;
    private DateTimeOffset _cacheExpiresAt;
    private bool _cacheIsComplete;

    internal ICliProcessLaunchGate LaunchGate { get; set; } = UnrestrictedCliProcessLaunchGate.Instance;

    public CodexAccountUsageService(CodexConfig config, Action<string, Guid?> log, IExecutionHost? host = null)
    {
        _config = config;
        _log = log;
        _host = host;
    }

    public async Task<ProviderUsageSnapshot?> GetAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && TryGetCompleteCache(out var cached)) return cached;

        await _refreshGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && TryGetCompleteCache(out cached)) return cached;

            var snapshot = await LaunchGate.RunWhenInstallIdleAsync(async spawned =>
            {
                await using var connection = await CodexAppServerConnection.StartAsync(
                    _config.CodexPath, workingDirectory: null, _log, ct: ct, spawned: spawned, host: _host);
                var result = await connection.SendRequestAsync(
                    "account/rateLimits/read", timeoutSeconds: 30, ct: ct);
                return ParseSnapshot(result);
            }, ct);
            lock (_cacheLock)
            {
                _cached = snapshot;
                _cacheExpiresAt = DateTimeOffset.UtcNow + CacheLifetime;
                _cacheIsComplete = true;
            }
            return snapshot;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task<ProviderResetOutcome> ResetAsync(Guid offer, Guid idempotencyKey, CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            return await LaunchGate.RunWhenInstallIdleAsync(async spawned =>
            {
                await using var connection = await CodexAppServerConnection.StartAsync(
                    _config.CodexPath, workingDirectory: null, _log, ct: ct, spawned: spawned, host: _host);
                return await RedeemAsync(offer, idempotencyKey,
                    (method, args) => connection.SendRequestAsync(method, args, timeoutSeconds: 30, ct: ct));
            }, ct);
        }
        finally
        {
            // Even a timeout may have spent the credit. Notifications only update quota windows.
            lock (_cacheLock) _cacheIsComplete = false;
            _refreshGate.Release();
        }
    }

    internal static async Task<ProviderResetOutcome> RedeemAsync(Guid offer, Guid idempotencyKey,
        Func<string, object?, Task<JsonElement>> send)
    {
        // Never let the provider substitute another credit after expiry or redemption elsewhere.
        var current = await send("account/rateLimits/read", null);
        var (count, credits) = ReadCredits(current);
        if (count is not > 0 || credits.Count == 0 || credits[0].Offer != offer)
            return ProviderResetOutcome.OfferChanged;

        var result = await send("account/rateLimitResetCredit/consume",
            new { creditId = credits[0].Id, idempotencyKey });
        return ReadString(result, "outcome") switch
        {
            "reset" => ProviderResetOutcome.Reset,
            "nothingToReset" => ProviderResetOutcome.NothingToReset,
            "noCredit" => ProviderResetOutcome.NoCredit,
            "alreadyRedeemed" => ProviderResetOutcome.AlreadyRedeemed,
            _ => throw new InvalidDataException("Unrecognized usage reset outcome")
        };
    }

    public void ApplyNotification(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("rateLimits", out var rateLimits)
            || rateLimits.ValueKind != JsonValueKind.Object)
            return;

        var updated = ParseBucket(rateLimits);
        if (updated is null || !ShouldExposeBucket(updated.Id)) return;

        lock (_cacheLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (_cached is null)
            {
                _cached = new ProviderUsageSnapshot(
                    "codex", "Codex", ReadString(rateLimits, "planType"), now, [updated]);
                _cacheIsComplete = false;
            }
            else
            {
                var buckets = _cached.Buckets
                    .Where(bucket => !bucket.Id.Equals(updated.Id, StringComparison.OrdinalIgnoreCase))
                    .Append(updated)
                    .OrderBy(bucket => bucket.Id.Equals("codex", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(bucket => bucket.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                _cached = _cached with
                {
                    PlanType = ReadString(rateLimits, "planType") ?? _cached.PlanType,
                    FetchedAt = now,
                    Buckets = buckets,
                };
            }
            // A busy session must not extend the lifetime of the account's reset details.
        }
    }

    private bool TryGetCompleteCache(out ProviderUsageSnapshot? snapshot)
    {
        lock (_cacheLock)
        {
            snapshot = _cached;
            var now = DateTimeOffset.UtcNow;
            return _cacheIsComplete && snapshot is not null && now < _cacheExpiresAt
                && !(snapshot.ResetCreditExpirations?.FirstOrDefault() <= now);
        }
    }

    internal static ProviderUsageSnapshot ParseSnapshot(JsonElement result)
    {
        var buckets = new List<ProviderUsageBucket>();
        if (result.TryGetProperty("rateLimitsByLimitId", out var byId)
            && byId.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in byId.EnumerateObject())
                if (ParseBucket(property.Value) is { } bucket)
                    if (ShouldExposeBucket(bucket.Id))
                        buckets.Add(bucket);
        }
        else if (result.TryGetProperty("rateLimits", out var rateLimits)
                 && rateLimits.ValueKind == JsonValueKind.Object
                 && ParseBucket(rateLimits) is { } bucket)
        {
            buckets.Add(bucket);
        }

        buckets = buckets
            .OrderBy(item => item.Id.Equals("codex", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var planType = buckets
            .Select(bucket => ReadBucketPlan(result, bucket.Id))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (planType is null
            && result.TryGetProperty("rateLimits", out var legacyRateLimits)
            && legacyRateLimits.ValueKind == JsonValueKind.Object)
            planType = ReadString(legacyRateLimits, "planType");

        var (count, credits) = ReadCredits(result);
        return new ProviderUsageSnapshot(
            "codex", "Codex", planType, DateTimeOffset.UtcNow, buckets, count)
        {
            ResetCreditExpirations = credits.Count == 0 ? null : credits.Select(c => c.ExpiresAt).ToArray(),
            ResetOffer = credits.FirstOrDefault()?.Offer
        };
    }

    // Only a process-local fingerprint leaves the plugin. Restarting invalidates outstanding offers.
    private static readonly byte[] OfferKey = RandomNumberGenerator.GetBytes(32);
    private sealed record Credit(string Id, DateTimeOffset? ExpiresAt)
    {
        public Guid Offer => new(HMACSHA256.HashData(OfferKey, Encoding.UTF8.GetBytes(Id)).AsSpan(0, 16));
    }

    private static (int? Count, List<Credit> Credits) ReadCredits(JsonElement result)
    {
        if (!result.TryGetProperty("rateLimitResetCredits", out var reset)
            || reset.ValueKind != JsonValueKind.Object)
            return (null, []);
        var count = ReadInt(reset, "availableCount");
        if (count is not > 0 || !reset.TryGetProperty("credits", out var rows)
            || rows.ValueKind != JsonValueKind.Array)
            return (count, []);

        var credits = new List<Credit>();
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || ReadString(row, "status") != "available"
                || ReadString(row, "resetType") != "codexRateLimits"
                || ReadString(row, "id") is not { Length: > 0 } id || string.IsNullOrWhiteSpace(id)
                || !row.TryGetProperty("expiresAt", out var expiry))
                continue;
            DateTimeOffset? expiresAt = null;
            if (expiry.ValueKind != JsonValueKind.Null)
            {
                if (ReadLong(row, "expiresAt") is not { } seconds) continue;
                try { expiresAt = DateTimeOffset.FromUnixTimeSeconds(seconds); }
                catch (ArgumentOutOfRangeException) { continue; }
                if (expiresAt <= now) continue;
            }
            credits.Add(new Credit(id, expiresAt));
        }
        return (count, credits.OrderBy(c => c.ExpiresAt ?? DateTimeOffset.MaxValue)
            .ThenBy(c => c.Id, StringComparer.Ordinal).DistinctBy(c => c.Id).Take(count.Value).ToList());
    }

    private static string? ReadBucketPlan(JsonElement result, string id)
    {
        if (!result.TryGetProperty("rateLimitsByLimitId", out var byId)
            || byId.ValueKind != JsonValueKind.Object
            || !byId.TryGetProperty(id, out var bucket)
            || bucket.ValueKind != JsonValueKind.Object)
            return null;
        return ReadString(bucket, "planType");
    }

    private static bool ShouldExposeBucket(string id)
        => !id.Equals(SparkLimitId, StringComparison.OrdinalIgnoreCase);

    private static ProviderUsageBucket? ParseBucket(JsonElement value)
    {
        var id = ReadString(value, "limitId");
        if (string.IsNullOrWhiteSpace(id)) return null;

        var windows = new List<ProviderUsageWindow>();
        AddWindow(value, "primary", windows);
        AddWindow(value, "secondary", windows);

        ProviderUsageCredits? credits = null;
        if (value.TryGetProperty("credits", out var creditValue)
            && creditValue.ValueKind == JsonValueKind.Object)
        {
            credits = new ProviderUsageCredits(
                ReadBool(creditValue, "hasCredits"),
                ReadBool(creditValue, "unlimited"),
                ReadString(creditValue, "balance"));
        }

        var name = ReadString(value, "limitName");
        if (string.IsNullOrWhiteSpace(name))
            name = id.Equals("codex", StringComparison.OrdinalIgnoreCase) ? "Codex" : id;

        return new ProviderUsageBucket(
            id, name, windows, credits, ReadString(value, "rateLimitReachedType"));
    }

    private static void AddWindow(
        JsonElement bucket,
        string id,
        ICollection<ProviderUsageWindow> target)
    {
        if (!bucket.TryGetProperty(id, out var value) || value.ValueKind != JsonValueKind.Object)
            return;
        var usedPercent = ReadDouble(value, "usedPercent");
        var duration = ReadInt(value, "windowDurationMins");
        if (usedPercent is null || duration is null) return;

        DateTimeOffset? resetsAt = null;
        if (ReadLong(value, "resetsAt") is { } seconds)
        {
            try { resetsAt = DateTimeOffset.FromUnixTimeSeconds(seconds); }
            catch (ArgumentOutOfRangeException) { }
        }

        target.Add(new ProviderUsageWindow(id, usedPercent.Value, duration.Value, resetsAt));
    }

    private static string? ReadString(JsonElement value, string name)
        => value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool? ReadBool(JsonElement value, string name)
        => value.TryGetProperty(name, out var property)
           && property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean()
            : null;

    private static int? ReadInt(JsonElement value, string name)
        => value.TryGetProperty(name, out var property)
           && property.ValueKind == JsonValueKind.Number
           && property.TryGetInt32(out var number)
            ? number
            : null;

    private static long? ReadLong(JsonElement value, string name)
        => value.TryGetProperty(name, out var property)
           && property.ValueKind == JsonValueKind.Number
           && property.TryGetInt64(out var number)
            ? number
            : null;

    private static double? ReadDouble(JsonElement value, string name)
        => value.TryGetProperty(name, out var property)
           && property.ValueKind == JsonValueKind.Number
           && property.TryGetDouble(out var number)
            ? number
            : null;
}
