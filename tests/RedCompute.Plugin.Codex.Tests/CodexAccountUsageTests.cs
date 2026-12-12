using System.Text.Json;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.Plugin.Codex.Tests;

public class CodexAccountUsageTests
{
    [Fact]
    public void ParseSnapshot_MapsAccountQuotaWithoutSparkOrResetCreditIds()
    {
        using var doc = JsonDocument.Parse("""
            {
              "rateLimits": {
                "limitId": "codex",
                "primary": { "usedPercent": 39, "windowDurationMins": 10080, "resetsAt": 1788747933 },
                "planType": "pro"
              },
              "rateLimitsByLimitId": {
                "codex_bengalfox": {
                  "limitId": "codex_bengalfox",
                  "limitName": "GPT-5.3-Codex-Spark",
                  "primary": { "usedPercent": 12.5, "windowDurationMins": 300, "resetsAt": 1788635137 },
                  "secondary": { "usedPercent": 4, "windowDurationMins": 10080, "resetsAt": 1789221937 },
                  "planType": "pro"
                },
                "codex": {
                  "limitId": "codex",
                  "limitName": null,
                  "primary": { "usedPercent": 39, "windowDurationMins": 10080, "resetsAt": 1788747933 },
                  "credits": { "hasCredits": false, "unlimited": false, "balance": "0" },
                  "planType": "pro"
                }
              },
              "rateLimitResetCredits": {
                "availableCount": 3,
                "credits": [{ "id": "opaque-secret-ish-id" }]
              }
            }
            """);

        var snapshot = CodexAccountUsageService.ParseSnapshot(doc.RootElement);

        Assert.Equal("codex", snapshot.Provider);
        Assert.Equal("Codex", snapshot.DisplayName);
        Assert.Equal("pro", snapshot.PlanType);
        Assert.Equal(3, snapshot.ResetCreditsAvailable);
        Assert.Null(snapshot.ResetOffer);
        Assert.Null(snapshot.ResetCreditExpirations);
        var bucket = Assert.Single(snapshot.Buckets);
        Assert.Equal("codex", bucket.Id);
        Assert.Equal("Codex", bucket.Name);
        Assert.Equal(39, bucket.Windows.Single().UsedPercent);
        Assert.DoesNotContain("GPT-5.3-Codex-Spark", JsonSerializer.Serialize(snapshot));
        Assert.DoesNotContain("opaque-secret-ish-id", JsonSerializer.Serialize(snapshot));
    }

    private static JsonElement Account(string first = "earliest-private-id") => JsonSerializer.SerializeToElement(new
    {
        rateLimitResetCredits = new
        {
            availableCount = 4,
            credits = new object[]
            {
                new { status = "available", resetType = "codexRateLimits", id = "forever", expiresAt = (long?)null },
                new { status = "redeemed", resetType = "codexRateLimits", id = "spent", expiresAt = 4100000000L },
                new { status = "available", resetType = "unknown", id = "unknown", expiresAt = 4100000000L },
                new { status = "available", resetType = "codexRateLimits", id = "bad", expiresAt = long.MaxValue },
                new { status = "available", resetType = "codexRateLimits", id = "old", expiresAt = 100 },
                new { status = "available", resetType = "codexRateLimits", id = "later", expiresAt = 4200000000L },
                new { status = "available", resetType = "codexRateLimits", id = first, expiresAt = 4102444800L }
            }
        }
    });

    [Fact]
    public void ResetDetails_ArePartialSortedAndKeepProviderIdsPrivate()
    {
        var usage = CodexAccountUsageService.ParseSnapshot(Account());
        Assert.Equal(4, usage.ResetCreditsAvailable);
        Assert.Equal(new DateTimeOffset?[] { DateTimeOffset.FromUnixTimeSeconds(4102444800L),
            DateTimeOffset.FromUnixTimeSeconds(4200000000L), null }, usage.ResetCreditExpirations);
        Assert.NotNull(usage.ResetOffer);
        Assert.DoesNotContain("earliest-private-id", JsonSerializer.Serialize(usage));
    }

    [Theory]
    [InlineData("reset", ProviderResetOutcome.Reset)]
    [InlineData("nothingToReset", ProviderResetOutcome.NothingToReset)]
    [InlineData("noCredit", ProviderResetOutcome.NoCredit)]
    [InlineData("alreadyRedeemed", ProviderResetOutcome.AlreadyRedeemed)]
    public async Task Reset_RefreshesAndSpendsOnlyConfirmedCredit(string outcome, ProviderResetOutcome expected)
    {
        var offer = CodexAccountUsageService.ParseSnapshot(Account()).ResetOffer!.Value;
        var key = Guid.NewGuid();
        var calls = 0;
        var result = await CodexAccountUsageService.RedeemAsync(offer, key, (method, args) =>
        {
            if (++calls == 1)
            {
                Assert.Equal("account/rateLimits/read", method);
                return Task.FromResult(Account());
            }
            Assert.Equal("account/rateLimitResetCredit/consume", method);
            var payload = JsonSerializer.SerializeToElement(args);
            Assert.Equal("earliest-private-id", payload.GetProperty("creditId").GetString());
            Assert.Equal(key, payload.GetProperty("idempotencyKey").GetGuid());
            return Task.FromResult(JsonSerializer.SerializeToElement(new { outcome }));
        });
        Assert.Equal(2, calls);
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task Reset_DoesNotSubstituteAnotherCreditEvenWithTheSameExpiry()
    {
        var offer = CodexAccountUsageService.ParseSnapshot(Account()).ResetOffer!.Value;
        var result = await CodexAccountUsageService.RedeemAsync(offer, Guid.NewGuid(), (method, _) =>
        {
            Assert.Equal("account/rateLimits/read", method);
            return Task.FromResult(Account("different"));
        });
        Assert.Equal(ProviderResetOutcome.OfferChanged, result);
    }

    [Fact]
    public void ParseSnapshot_FallsBackToLegacySingleBucket()
    {
        using var doc = JsonDocument.Parse("""
            {
              "rateLimits": {
                "limitId": "codex",
                "primary": { "usedPercent": 90, "windowDurationMins": 300, "resetsAt": 1788635137 },
                "rateLimitReachedType": null,
                "planType": "plus"
              }
            }
            """);

        var snapshot = CodexAccountUsageService.ParseSnapshot(doc.RootElement);

        var bucket = Assert.Single(snapshot.Buckets);
        Assert.Equal("plus", snapshot.PlanType);
        Assert.Equal(90, Assert.Single(bucket.Windows).UsedPercent);
    }
}
