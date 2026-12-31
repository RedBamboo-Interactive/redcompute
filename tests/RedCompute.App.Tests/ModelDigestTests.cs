using System.Net;
using System.Net.Http;
using System.Text;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.App.Services.ModelDigest;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class ModelDigestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 14, 55, 0, TimeSpan.Zero);

    // ---- explicit model map --------------------------------------------------------------------

    [Theory]
    [InlineData("claude-opus-5-5", "claude-opus-5-5", "Opus 5.5")]
    [InlineData("gpt-6.2-sol", "gpt-6-2-sol", "GPT-6.2 Sol")]
    [InlineData("gpt-6.3-astra", "gpt-6-3-astra", "GPT-6.3 Astra")]
    [InlineData("gemini-4-carbon", "gemini-4-carbon", "Gemini 4 Carbon")]
    public void Mapped_models_name_their_exact_BenchLM_slug(string model, string slug, string label)
    {
        var mapped = ModelDigestCatalog.Find(model);

        Assert.NotNull(mapped);
        Assert.Equal(slug, mapped.BenchLmSlug);
        Assert.Equal(label, mapped.Label);
    }

    [Theory]
    [InlineData("venice-deepseek/deepseek-v4-1-flash-uncensored")]
    [InlineData("ollama/gemma4-heretic-fast")]
    [InlineData("ollama/qwen3.8-uncensored-standard")]
    [InlineData("meta/muse-spark-deep")]
    [InlineData("deepseek-v4-1-flash")]
    [InlineData("opus")]
    [InlineData("sonnet")]
    [InlineData("Claude-Opus-5-5")]
    [InlineData("gpt-6-2-sol")]
    public void Unmapped_models_and_fine_tunes_have_no_slug(string model)
        => Assert.Null(ModelDigestCatalog.Find(model));

    [Fact]
    public void A_matching_profile_name_on_a_different_endpoint_does_not_enable_Venice()
    {
        // deepseek-v4-1-flash is ranked; the Venice uncensored fine-tune must not borrow it.
        var digest = Build(Modes(("venice-deepseek", "deep", "venice-deepseek/deepseek-v4-1-flash-uncensored")),
            [Provider("venice-deepseek", names: new() { ["venice-deepseek/deepseek-v4-1-flash-uncensored"] = "DeepSeek V4.1 Flash Uncensored" })]);

        var entry = Assert.Single(digest.Entries);
        Assert.Null(entry.Benchmark);
        Assert.Null(entry.Price);
        Assert.Null(entry.Plan);
        Assert.Equal("DeepSeek V4.1 Flash Uncensored", entry.ModelLabel);
    }

    [Fact]
    public void A_mapped_model_carries_rank_score_interval_and_categories_from_the_top_feed()
    {
        var digest = Build(Modes(("anthropic-direct", "deep", "claude-opus-5-5")), [Provider("anthropic-direct")]);

        var entry = Assert.Single(digest.Entries);
        Assert.Equal("deep-claude", entry.QualityMode);
        Assert.Equal("Opus 5.5", entry.ModelLabel);
        Assert.False(entry.Local);
        var benchmark = Assert.IsType<DigestBenchmark>(entry.Benchmark);
        Assert.Equal("claude-opus-5-5", benchmark.Slug);
        Assert.Equal("https://benchlm.ai/models/claude-opus-5-5", benchmark.Url);
        Assert.Equal(8, benchmark.Rank);           // the top feed's rank wins over the full feed's 9
        Assert.Equal(82.4, benchmark.Score);
        Assert.Equal(new DigestInterval(78.41, 86.47), benchmark.Interval);
        Assert.Equal("supported", benchmark.Evidence);
        Assert.Equal(new DigestCategory(87.6, 6), benchmark.Categories["coding"]);
        Assert.Equal(new DigestCategory(87.0, 7), benchmark.Categories["agentic"]);
        Assert.Equal(new DigestCategory(80.7, 9), benchmark.Categories["reasoning"]);
        Assert.Equal(new DigestPrice(4, 20), entry.Price);
        Assert.Equal(224, digest.TotalRanked);
    }

    [Fact]
    public void A_model_beyond_the_top_fifty_takes_rank_and_categories_from_the_full_feed()
    {
        var digest = Build(Modes(("codex-default", "fast", "gpt-6-luna")), [Provider("codex-default")]);

        var benchmark = Assert.Single(digest.Entries).Benchmark!;
        Assert.Equal("gpt-6-luna", benchmark.Slug);
        Assert.Equal(57, benchmark.Rank);
        Assert.Equal(61.3, benchmark.Score);
        Assert.Equal("estimated", benchmark.Evidence);
        Assert.Equal(new DigestCategory(62.5, 50), benchmark.Categories["coding"]);
    }

    [Fact]
    public void A_top_row_whose_name_is_not_unique_in_the_full_feed_joins_nothing()
    {
        var full = BenchLmFeed.ParseFull("""
            {"counts":{"overall":2},"items":[
              {"rank":3,"slug":"a","model":"Twin","displayScore":70},
              {"rank":4,"slug":"b","model":"Twin","displayScore":69}]}
            """);
        var top = BenchLmFeed.ParseTop("""{"models":[{"rank":1,"model":"Twin","overallScore":99}]}""");

        var joined = BenchLmFeed.Join(full, top);

        Assert.Equal(3, joined.Models["a"].Rank);
        Assert.Equal(4, joined.Models["b"].Rank);
    }

    [Fact]
    public void Entries_cover_each_provider_and_tier_with_a_mode_and_skip_the_rest()
    {
        var modes = Modes(
            ("anthropic-direct", "fast", "claude-haiku-5-5"),
            ("anthropic-direct", "deep", "claude-opus-5-5"),
            ("opencode-default", "standard", "sonnet"));
        var digest = Build(modes, [Provider("anthropic-direct"), Provider("opencode-default"), Provider("unused")]);

        Assert.Equal(
            [("anthropic-direct", "fast"), ("anthropic-direct", "deep"), ("opencode-default", "standard")],
            digest.Entries.Select(entry => (entry.Provider, entry.QualityTier)));
        var opencode = digest.Entries[2];
        Assert.Null(opencode.Benchmark);
        Assert.Equal("sonnet", opencode.ModelLabel);
    }

    [Fact]
    public void A_local_provider_is_marked_local_and_carries_no_price_or_plan()
    {
        var digest = Build(Modes(("ollama-local", "deep", "ollama/qwen3.8-uncensored-standard")),
            [Provider("ollama-local", local: true, plan: "claude-max-20x")]);

        var entry = Assert.Single(digest.Entries);
        Assert.True(entry.Local);
        Assert.Null(entry.Price);
        Assert.Null(entry.Plan);
        Assert.Equal("qwen3.8-uncensored-standard", entry.ModelLabel);
    }

    [Theory]
    [InlineData("http://localhost:11434/v1", true)]
    [InlineData("http://127.0.0.1:11434", true)]
    [InlineData("http://[::1]:11434", true)]
    [InlineData("https://api.anthropic.com", false)]
    [InlineData("https://api.venice.ai/api/v1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Local_means_a_loopback_endpoint(string? endpoint, bool local)
        => Assert.Equal(local, UnifiedSessionEndpoints.IsLocalEndpoint(endpoint));

    // ---- plan value ----------------------------------------------------------------------------

    [Fact]
    public void Claude_Ultra_on_Opus_costs_about_nine_and_forty_seven_cents_per_million()
    {
        var digest = Build(Modes(("anthropic-direct", "deep", "claude-opus-5-5")),
            [Provider("anthropic-direct", plan: "claude-max-20x")]);

        var plan = Assert.Single(digest.Entries).Plan!;
        Assert.Equal("claude-max-20x", plan.Slug);
        Assert.Equal("Claude Ultra", plan.Label);
        Assert.Equal(200, plan.MonthlyUsd);
        Assert.Equal(1973.97, plan.WeeklyApiValueUsd);
        Assert.Equal(0.0234, plan.Ratio, precision: 4);              // 200 / (1974 × 52/12)
        Assert.Equal(0.09, plan.Effective!.InputPerM, precision: 2);   // $4 × ratio
        Assert.Equal(0.47, plan.Effective.OutputPerM, precision: 2);   // $20 × ratio
        Assert.Equal(new DigestMeasured("2026-12-07", "2026-12-14", 25), plan.Measured);
    }

    [Fact]
    public void Ratio_is_the_fee_over_the_monthly_api_value()
        => Assert.Equal(200 / (1974 * 52d / 12d), ModelDigestBuilder.Ratio(200, 1974), precision: 12);

    [Fact]
    public void Carbon_uses_the_all_Carbon_value_and_Neon_and_Hydrogen_the_Neon_Hydrogen_value()
    {
        var digest = Build(Modes(
                ("antigravity-api", "deep", "gemini-4-neon"),
                ("antigravity-api", "standard", "gemini-4-hydrogen"),
                ("antigravity-api", "research", "gemini-4-carbon")),
            [Provider("antigravity-api", plan: "google-ai-ultra")]);

        var byTier = digest.Entries.ToDictionary(entry => entry.QualityTier, entry => entry.Plan!);
        Assert.Equal(2190, byTier["deep"].WeeklyApiValueUsd);
        Assert.Equal(2190, byTier["standard"].WeeklyApiValueUsd);
        Assert.Equal(730, byTier["research"].WeeklyApiValueUsd);
        Assert.Equal(199.99, byTier["research"].MonthlyUsd);
        Assert.Equal("Google AI Ultra", byTier["research"].Label);
        Assert.Equal(199.99 / (730 * 52d / 12d), byTier["research"].Ratio, precision: 6);
        Assert.Null(byTier["research"].Measured);
        // Carbon at $4/$20 list: a third of the value per fee dollar costs three times as much.
        Assert.Equal(4 * 199.99 / (730 * 52d / 12d), byTier["research"].Effective!.InputPerM, precision: 4);
    }

    [Fact]
    public void A_Google_plan_on_a_model_outside_the_quota_classes_has_no_measurement()
    {
        var digest = Build(Modes(("antigravity-api", "deep", "claude-opus-5-5")),
            [Provider("antigravity-api", plan: "google-ai-ultra")]);

        Assert.Null(Assert.Single(digest.Entries).Plan);
    }

    [Theory]
    [InlineData("ClaudeCode", "claude-max-20x", "Claude Ultra", 200)]
    [InlineData("Codex", "chatgpt-pro-200-codex", "ChatGPT Pro", 200)]
    [InlineData("Antigravity", "google-ai-ultra", "Google AI Ultra", 199.99)]
    public void Each_subscription_provider_type_is_assumed_on_its_200_dollar_tier(
        string providerType, string slug, string label, double monthlyUsd)
    {
        var plan = ModelDigestCatalog.AssumedPlanFor(providerType);

        Assert.NotNull(plan);
        Assert.Equal((slug, label, monthlyUsd), (plan.Slug, plan.Label, plan.MonthlyUsd));
    }

    [Theory]
    [InlineData("OpenCode")]
    [InlineData("TtsElevenLabs")]
    [InlineData("claudecode")]
    [InlineData("anthropic-direct")]
    [InlineData("")]
    [InlineData(null)]
    public void Every_other_provider_type_has_no_assumed_plan(string? providerType)
        => Assert.Null(ModelDigestCatalog.AssumedPlanFor(providerType));

    [Theory]
    [InlineData("anthropic-direct", "ClaudeCode", "claude-max-20x")]
    [InlineData("claude-at-work", "ClaudeCode", "claude-max-20x")]   // another installation's slug: keyed by type
    [InlineData("codex-default", "Codex", "chatgpt-pro-200-codex")]
    [InlineData("antigravity-api", "Antigravity", "google-ai-ultra")]
    [InlineData("venice-deepseek", null, null)]                       // an OpenCode profile
    [InlineData("muse-spark-b8f5a973", null, null)]
    [InlineData("opencode-default", "OpenCode", null)]
    public void A_provider_gets_the_plan_of_its_type_whatever_its_slug(string slug, string? providerType, string? plan)
    {
        var entity = new ProviderEntityConfig(slug, slug, slug, "test", null, null, null, null, "active", null)
        {
            ProviderType = providerType,
        };

        var provider = UnifiedSessionEndpoints.DigestProviderFor(new(entity), null, (_, _) => { });

        Assert.Equal(plan, provider.Plan?.Slug);
    }

    [Fact]
    public void Codex_is_priced_on_ChatGPT_Pro()
    {
        var digest = Build(Modes(("codex-default", "deep", "gpt-6.2-sol")),
            [Provider("codex-default", plan: "chatgpt-pro-200-codex")]);

        var plan = Assert.Single(digest.Entries).Plan!;
        Assert.Equal(("chatgpt-pro-200-codex", "ChatGPT Pro", 200d), (plan.Slug, plan.Label, plan.MonthlyUsd));
        Assert.Equal(919.37, plan.WeeklyApiValueUsd);
        Assert.Equal(2 * 200 / (919.37196 * 52d / 12d), plan.Effective!.InputPerM, precision: 4);
    }

    [Fact]
    public void A_provider_without_a_plan_has_none()
    {
        var digest = Build(Modes(("venice-deepseek", "deep", "venice-deepseek/deepseek-v4-1-flash-uncensored")),
            [Provider("venice-deepseek")]);

        Assert.Null(Assert.Single(digest.Entries).Plan);
    }

    [Fact]
    public void An_assumed_plan_Wokey_does_not_publish_has_no_measurement()
    {
        var upstreams = Upstreams() with
        {
            Wokey = new FetchResult<IReadOnlyDictionary<string, WokeyPlanMeasure>>(WokeyFeed.ParseUsageLimits(
                WokeyJson.Replace("\"slug\":\"chatgpt-pro-200-codex\",\"status\":\"published\"",
                    "\"slug\":\"chatgpt-pro-200-codex\",\"status\":\"collecting\"", StringComparison.Ordinal)), null, Now),
        };
        var digest = Build(Modes(("codex-default", "deep", "gpt-6.2-sol")),
            [Provider("codex-default", plan: "chatgpt-pro-200-codex")], upstreams);

        Assert.Null(Assert.Single(digest.Entries).Plan);
    }

    [Fact]
    public void A_plan_without_a_listed_price_keeps_its_value_but_no_effective_price()
    {
        var upstreams = Upstreams() with { Pricing = Failed<IReadOnlyDictionary<string, BenchLmPrice>>() };
        var digest = Build(Modes(("anthropic-direct", "deep", "claude-opus-5-5")),
            [Provider("anthropic-direct", plan: "claude-max-20x")], upstreams);

        var entry = Assert.Single(digest.Entries);
        Assert.Null(entry.Price);
        Assert.NotNull(entry.Plan);
        Assert.Null(entry.Plan.Effective);
    }

    // ---- pace ----------------------------------------------------------------------------------

    [Fact]
    public void Pace_projects_the_week_from_the_weekly_window()
    {
        var usage = Usage(usedPercent: 66, resetsIn: TimeSpan.FromMinutes(10_080 * 0.03));
        var digest = Build(Modes(("anthropic-direct", "deep", "claude-opus-5-5")),
            [Provider("anthropic-direct", plan: "claude-max-20x")], usage: new() { ["anthropic-direct"] = usage });

        var pace = Assert.Single(digest.Entries).Plan!.Pace!;
        Assert.Equal(66, pace.UsedPercent);
        Assert.Equal(0.97, pace.ElapsedFraction, precision: 4);
        Assert.Equal(68.0, pace.ProjectedPercent, precision: 1);       // min(100, 66 / 0.97)
        Assert.Equal(Now + TimeSpan.FromMinutes(10_080 * 0.03), pace.ResetsAt);
        Assert.Equal(0.14, pace.Effective!.InputPerM, precision: 2);   // 0.0935 / 0.68
        Assert.Equal(0.69, pace.Effective.OutputPerM, precision: 2);   // 0.4676 / 0.68
    }

    [Fact]
    public void Projection_never_exceeds_a_full_week()
    {
        var pace = ModelDigestBuilder.Pace(Usage(usedPercent: 90, resetsIn: TimeSpan.FromDays(3.5)), new DigestPrice(1, 1), Now)!;

        Assert.Equal(100, pace.ProjectedPercent);
        Assert.Equal(1, pace.Effective!.InputPerM, precision: 6);
    }

    [Fact]
    public void Under_fifteen_percent_of_the_window_elapsed_there_is_no_pace()
    {
        var early = Usage(usedPercent: 5, resetsIn: TimeSpan.FromMinutes(10_080 * 0.86));
        var justEnough = Usage(usedPercent: 5, resetsIn: TimeSpan.FromMinutes(10_080 * 0.85));

        Assert.Null(ModelDigestBuilder.Pace(early, new DigestPrice(1, 1), Now));
        Assert.NotNull(ModelDigestBuilder.Pace(justEnough, new DigestPrice(1, 1), Now));
    }

    [Fact]
    public void No_usage_source_a_past_reset_or_no_weekly_window_gives_no_pace()
    {
        Assert.Null(ModelDigestBuilder.Pace(null, new DigestPrice(1, 1), Now));
        Assert.Null(ModelDigestBuilder.Pace(Usage(50, TimeSpan.FromMinutes(-5)), new DigestPrice(1, 1), Now));
        var fiveHourOnly = new ProviderUsageSnapshot("claude-code", "Claude Code", null, Now,
            [new ProviderUsageBucket("claude", "Claude", [new ProviderUsageWindow("five_hour", 40, 300, Now.AddHours(1))])]);
        Assert.Null(ModelDigestBuilder.Pace(fiveHourOnly, new DigestPrice(1, 1), Now));

        var digest = Build(Modes(("anthropic-direct", "deep", "claude-opus-5-5")),
            [Provider("anthropic-direct", plan: "claude-max-20x")]);
        Assert.Null(Assert.Single(digest.Entries).Plan!.Pace);
    }

    [Fact]
    public void Codex_primary_weekly_window_is_used_whatever_its_bucket()
    {
        var codex = new ProviderUsageSnapshot("codex", "Codex", "pro", Now,
        [
            new ProviderUsageBucket("codex", "Codex",
            [
                new ProviderUsageWindow("secondary", 10, 300, Now.AddHours(2)),
                new ProviderUsageWindow("primary", 50, 10_080, Now.AddDays(2)),
            ]),
        ]);

        var pace = ModelDigestBuilder.Pace(codex, new DigestPrice(2, 10), Now)!;

        Assert.Equal(0.7143, pace.ElapsedFraction, precision: 4);
        Assert.Equal(70.0, pace.ProjectedPercent, precision: 1);
    }

    // ---- sources degrade on their own -----------------------------------------------------------

    [Fact]
    public void BenchLM_down_leaves_benchmark_price_and_rank_null_but_the_plan_value_standing()
    {
        var upstreams = Upstreams() with
        {
            Leaderboard = Failed<BenchLmLeaderboard>(),
            Top = Failed<IReadOnlyList<BenchLmTopRow>>(),
            Pricing = Failed<IReadOnlyDictionary<string, BenchLmPrice>>(),
        };
        var digest = Build(Modes(("anthropic-direct", "deep", "claude-opus-5-5")),
            [Provider("anthropic-direct", plan: "claude-max-20x")], upstreams);

        var entry = Assert.Single(digest.Entries);
        Assert.Null(digest.TotalRanked);
        Assert.Null(entry.Benchmark);
        Assert.Null(entry.Price);
        Assert.Equal(1973.97, entry.Plan!.WeeklyApiValueUsd);
        var benchLm = digest.Sources.Single(source => source.Id == "benchlm");
        Assert.False(benchLm.Ok);
        Assert.Null(benchLm.FetchedAt);
        Assert.True(digest.Sources.Single(source => source.Id == "wokey").Ok);
    }

    [Fact]
    public void Wokey_down_nulls_only_the_plans_it_measures()
    {
        var upstreams = Upstreams() with { Wokey = Failed<IReadOnlyDictionary<string, WokeyPlanMeasure>>() };
        var digest = Build(Modes(("anthropic-direct", "deep", "claude-opus-5-5"), ("antigravity-api", "deep", "gemini-4-neon")),
            [Provider("anthropic-direct", plan: "claude-max-20x"), Provider("antigravity-api", plan: "google-ai-ultra")], upstreams);

        Assert.Null(digest.Entries[0].Plan);
        Assert.NotNull(digest.Entries[0].Benchmark);
        Assert.NotNull(digest.Entries[1].Plan);
        Assert.False(digest.Sources.Single(source => source.Id == "wokey").Ok);
        Assert.True(digest.Sources.Single(source => source.Id == "wokey-antigravity").Ok);
    }

    [Fact]
    public void Antigravity_page_mismatch_nulls_only_the_Google_plan()
    {
        var upstreams = Upstreams() with { Antigravity = Failed<IReadOnlyDictionary<string, GooglePlanValue>>() };
        var digest = Build(Modes(("antigravity-api", "deep", "gemini-4-neon"), ("anthropic-direct", "deep", "claude-opus-5-5")),
            [Provider("antigravity-api", plan: "google-ai-ultra"), Provider("anthropic-direct", plan: "claude-max-20x")], upstreams);

        Assert.Null(digest.Entries[0].Plan);
        Assert.NotNull(digest.Entries[0].Benchmark);
        Assert.NotNull(digest.Entries[1].Plan);
        var source = digest.Sources.Single(item => item.Id == "wokey-antigravity");
        Assert.False(source.Ok);
        Assert.Equal("https://wokey.ai/antigravity-limits", source.Url);
    }

    [Fact]
    public void Sources_credit_BenchLM_with_its_license_and_both_Wokey_pages()
    {
        var digest = Build(Modes(), []);

        Assert.Equal(["benchlm", "wokey", "wokey-antigravity"], digest.Sources.Select(source => source.Id));
        var benchLm = digest.Sources[0];
        Assert.Equal(("BenchLM.ai", "https://benchlm.ai", "CC BY-NC 4.0", true), (benchLm.Name, benchLm.Url, benchLm.License, benchLm.Ok));
        Assert.Equal(("Wokey", "https://wokey.ai/claude-usage-limits"), (digest.Sources[1].Name, digest.Sources[1].Url));
        Assert.All(digest.Sources, source => Assert.Equal(Now.AddMinutes(-5), source.FetchedAt));
    }

    [Fact]
    public async Task Venice_uses_base_benchmarks_and_independent_variant_prices()
    {
        var handler = new UpstreamHandler(failing: []);
        var service = new ModelDigestService(handler);
        var modes = Modes(("custom", "deep", "custom/deepseek-v4-1-flash-uncensored"),
            ("custom", "fast", "glm-5-3-flash-uncensored"), ("custom", "standard", "custom/other"));
        var provider = Provider("custom") with { Venice = true };
        Task<ModelDigestResponse> Read(ModelDigestService source) => source.BuildAsync(Tiers, modes,
            [provider], new Dictionary<string, IProviderUsageSource>(), CancellationToken.None);

        var digest = await Read(service);
        await Read(service);
        var request = Assert.Single(handler.Requests, r => r.RequestUri!.ToString() == ModelDigestService.VeniceUrl);
        Assert.Null(request.Headers.Authorization);
        Assert.True(digest.Sources.Single(s => s.Id == "venice").Ok);
        var deep = digest.Entries.Single(e => e.QualityTier == "deep");
        Assert.Equal("DeepSeek V4.1 Flash", deep.Benchmark!.BaseModel);
        Assert.Equal(20, deep.Benchmark.Rank);
        Assert.Equal(new DigestPrice(0.33, 1.32), deep.Price);
        Assert.Null(deep.Plan);
        var fast = digest.Entries.Single(e => e.QualityTier == "fast");
        Assert.Equal("GLM-5.3-Flash", fast.Benchmark!.BaseModel);
        Assert.Equal(new DigestPrice(0.165, 0.55), fast.Price);
        var other = digest.Entries.Single(e => e.QualityTier == "standard");
        Assert.Null(other.Benchmark);
        Assert.Equal(new DigestPrice(1, 2), other.Price);

        var noPrice = await Read(new ModelDigestService(new UpstreamHandler(["api.venice.ai"])));
        Assert.False(noPrice.Sources.Single(s => s.Id == "venice").Ok);
        Assert.All(noPrice.Entries, e => Assert.Null(e.Price));
        Assert.Equal(20, noPrice.Entries.Single(e => e.QualityTier == "deep").Benchmark!.Rank);
        var noRank = await Read(new ModelDigestService(new UpstreamHandler(["benchlm.ai"])));
        Assert.All(noRank.Entries, e => { Assert.Null(e.Benchmark); Assert.NotNull(e.Price); });
    }

    [Fact]
    public async Task The_service_degrades_each_failing_upstream_on_its_own()
    {
        var handler = new UpstreamHandler(failing: ["benchlm.ai/data/pricing.json", "wokey.ai/antigravity-limits"]);
        var service = new ModelDigestService(handler);

        var digest = await service.BuildAsync(Tiers, Modes(
                ("anthropic-direct", "deep", "claude-opus-5-5"), ("antigravity-api", "deep", "gemini-4-neon")),
            [Provider("anthropic-direct", plan: "claude-max-20x"), Provider("antigravity-api", plan: "google-ai-ultra")],
            new Dictionary<string, IProviderUsageSource>(), CancellationToken.None);

        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.Host == "api.venice.ai");
        var claude = digest.Entries[0];
        Assert.Null(claude.Benchmark!.BaseModel);
        Assert.Equal(8, claude.Benchmark!.Rank);
        Assert.Null(claude.Price);
        Assert.Null(claude.Plan!.Effective);
        Assert.Null(digest.Entries[1].Plan);
        var benchLm = digest.Sources.Single(source => source.Id == "benchlm");
        Assert.False(benchLm.Ok);
        Assert.Contains("pricing.json: HTTP 503", benchLm.Error);
        Assert.False(digest.Sources.Single(source => source.Id == "wokey-antigravity").Ok);
        Assert.True(digest.Sources.Single(source => source.Id == "wokey").Ok);
        Assert.All(handler.UserAgents, agent => Assert.Equal("Mozilla/5.0 (compatible; model-digest/1.0)", agent));
        Assert.All(handler.Requests, request => Assert.False(request.Headers.Contains("Authorization")));
    }

    // ---- Wokey parsers -------------------------------------------------------------------------

    [Fact]
    public void Antigravity_parser_reads_the_saved_page_table()
    {
        var values = WokeyFeed.ParseAntigravity(Fixture("antigravity-limits.html"));

        Assert.NotNull(values);
        Assert.Equal(new GooglePlanValue(19.99, 121, 40), values[ModelDigestCatalog.GoogleAiPro]);
        Assert.Equal(new GooglePlanValue(199.99, 2190, 730), values[ModelDigestCatalog.GoogleAiUltra]);
    }

    [Fact]
    public void Antigravity_parser_refuses_a_changed_table()
        => Assert.Null(WokeyFeed.ParseAntigravity(Fixture("antigravity-limits-changed.html")));

    [Theory]
    [InlineData("Google AI Ultra $199.99 (Neon / Hydrogen)", "Google AI Ultra $199.99 (Neon)")]                // unknown model mix
    [InlineData("<td>$2,190 ($1,990–$2,430)</td>", "<td>about $2,190</td>")]                                      // reshaped weekly cell
    [InlineData("<td>$2,190 ($1,990–$2,430)</td>", "<td>$2,190 ($2,200–$2,430)</td>")]                            // value outside its range
    [InlineData("Google AI Ultra $199.99 (all Carbon)</th><td>$199.99", "Google AI Ultra $199.99 (all Carbon)</th><td>$249.99")] // fee disagrees
    [InlineData("<tr><th scope=\"row\">Google AI Pro (all Carbon)", "<tr><th scope=\"row\">Google AI Pro (Neon / Hydrogen)")] // duplicate row
    [InlineData("</tbody>", "<tr><th scope=\"row\">Google AI Max (all Carbon)</th><td>$1</td><td>$1</td><td>$1 ($1–$1)</td><td>1</td><td>$1</td><td>1×</td></tr></tbody>")] // extra row
    [InlineData("What the Gemini quota is worth in API dollars", "What Gemini costs")]                           // heading gone
    public void Antigravity_parser_refuses_any_deviation(string from, string to)
    {
        var html = Fixture("antigravity-limits.html");
        Assert.Contains(from, html);

        Assert.Null(WokeyFeed.ParseAntigravity(html.Replace(from, to, StringComparison.Ordinal)));
    }

    [Fact]
    public void Wokey_usage_limits_keeps_only_published_plans()
    {
        var plans = WokeyFeed.ParseUsageLimits(WokeyJson);

        Assert.Equal(["chatgpt-pro-200-codex", "claude-max-20x"], plans.Keys.Order());
        Assert.Equal(new WokeyPlanMeasure(1973.965650242656, 25, "2026-12-07", "2026-12-14"), plans["claude-max-20x"]);
    }

    // ---- shared in-memory fetch ----------------------------------------------------------------

    [Fact]
    public async Task Concurrent_callers_share_one_fetch_and_the_value_is_held_for_its_ttl()
    {
        var time = new ManualTime(Now);
        var calls = 0;
        var release = new TaskCompletionSource();
        var fetch = new SharedFetch<string>(async _ =>
        {
            Interlocked.Increment(ref calls);
            await release.Task;
            return "value";
        }, TimeSpan.FromHours(1), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10), time);

        var first = fetch.GetAsync();
        var second = fetch.GetAsync();
        release.SetResult();
        Assert.Equal("value", (await first).Value);
        Assert.Equal("value", (await second).Value);
        Assert.Equal(1, calls);

        time.Advance(TimeSpan.FromMinutes(59));
        await fetch.GetAsync();
        Assert.Equal(1, calls);

        time.Advance(TimeSpan.FromMinutes(2));
        await fetch.GetAsync();
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task An_expired_value_is_never_served_when_the_refetch_fails()
    {
        var time = new ManualTime(Now);
        var fail = false;
        var fetch = new SharedFetch<string>(_ => fail ? throw new HttpRequestException("down") : Task.FromResult<string?>("fresh"),
            TimeSpan.FromHours(1), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10), time);

        Assert.True((await fetch.GetAsync()).Ok);
        fail = true;
        time.Advance(TimeSpan.FromHours(1));

        var result = await fetch.GetAsync();
        Assert.False(result.Ok);
        Assert.Null(result.Value);
        Assert.Equal("down", result.Error);
    }

    [Fact]
    public async Task A_caller_giving_up_does_not_cancel_the_shared_fetch()
    {
        var release = new TaskCompletionSource();
        var fetch = new SharedFetch<string>(async ct => { await release.Task.WaitAsync(ct); return "value"; },
            TimeSpan.FromHours(1), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        using var gaveUp = new CancellationTokenSource();

        var abandoned = fetch.GetAsync(gaveUp.Token);
        var patient = fetch.GetAsync();
        gaveUp.Cancel();
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.Equal("value", (await patient).Value);
    }

    [Fact]
    public async Task A_fetch_that_outlives_its_timeout_fails_as_timed_out()
    {
        var fetch = new SharedFetch<string>(async ct => { await Task.Delay(Timeout.Infinite, ct); return "never"; },
            TimeSpan.FromHours(1), TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(50));

        var result = await fetch.GetAsync();

        Assert.False(result.Ok);
        Assert.StartsWith("timed out", result.Error);
    }

    // ---- fixtures ------------------------------------------------------------------------------

    private static readonly IReadOnlyList<QualityTier> Tiers =
    [
        new("t-fast", "fast", "Fast", null, null, 0),
        new("t-standard", "standard", "Standard", null, null, 1),
        new("t-deep", "deep", "Deep", null, null, 2),
        new("t-research", "research", "Research", null, null, 3),
    ];

    private static IReadOnlyList<QualityMode> Modes(params (string Provider, string Tier, string Model)[] modes)
        => modes.Select(mode => new QualityMode(
            $"{mode.Tier}-{mode.Provider}", ModeSlug(mode.Provider, mode.Tier), mode.Tier, mode.Provider, mode.Model,
            null, null, null, null, false, null)).ToArray();

    private static string ModeSlug(string provider, string tier) => provider switch
    {
        "anthropic-direct" => $"{tier}-claude",
        _ => $"{tier}-{provider}",
    };

    private static DigestProvider Provider(string slug, bool local = false, string? plan = null,
        Dictionary<string, string>? names = null)
        => new(slug, local,
            plan is null ? null : ModelDigestCatalog.AssumedPlanByProviderType.Values.Single(definition => definition.Slug == plan),
            names ?? new Dictionary<string, string>());

    private static ModelDigestResponse Build(IReadOnlyList<QualityMode> modes, IReadOnlyList<DigestProvider> providers,
        DigestUpstreams? upstreams = null, Dictionary<string, ProviderUsageSnapshot?>? usage = null)
        => ModelDigestBuilder.Build(Tiers, modes, providers, upstreams ?? Upstreams(),
            usage ?? new Dictionary<string, ProviderUsageSnapshot?>(), Now);

    private static ProviderUsageSnapshot Usage(double usedPercent, TimeSpan resetsIn)
        => new("claude-code", "Claude Code", null, Now,
        [
            new ProviderUsageBucket("claude", "Claude",
            [
                new ProviderUsageWindow("five_hour", 12, 300, Now.AddHours(3)),
                new ProviderUsageWindow("seven_day", usedPercent, 10_080, Now + resetsIn),
            ]),
        ]);

    private static DigestUpstreams Upstreams()
    {
        var fetched = Now.AddMinutes(-5);
        return new DigestUpstreams(
            new FetchResult<BenchLmLeaderboard>(BenchLmFeed.ParseFull(FullLeaderboardJson), null, fetched),
            new FetchResult<IReadOnlyList<BenchLmTopRow>>(BenchLmFeed.ParseTop(TopLeaderboardJson), null, fetched),
            new FetchResult<IReadOnlyDictionary<string, BenchLmPrice>>(BenchLmFeed.ParsePricing(PricingJson), null, fetched),
            new FetchResult<IReadOnlyDictionary<string, WokeyPlanMeasure>>(WokeyFeed.ParseUsageLimits(WokeyJson), null, fetched),
            new FetchResult<IReadOnlyDictionary<string, GooglePlanValue>>(
                WokeyFeed.ParseAntigravity(Fixture("antigravity-limits.html")), null, fetched));
    }

    private static FetchResult<T> Failed<T>() where T : class => new(null, "HTTP 503", Now);

    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "model-digest", name));

    // Trimmed shapes of the live feeds (2026-12-18). The full feed ranks Opus 9th here on purpose:
    // the top-50 API row (8th) must win where it joins.
    private const string FullLeaderboardJson = """
        {"counts":{"overall":224},
         "items":[
           {"rank":9,"slug":"claude-opus-5-5","model":"Claude Opus 5.5","displayScore":82.1,"evidenceStatus":"supported","scoreInterval90":{"lower":78.0,"upper":86.0},"url":"https://benchlm.ai/models/claude-opus-5-5"},
           {"rank":3,"slug":"gemini-4-neon","model":"Gemini 4 Neon","displayScore":92.5,"evidenceStatus":"supported","scoreInterval90":{"lower":88.1,"upper":96.9}},
           {"rank":12,"slug":"gemini-4-hydrogen","model":"Gemini 4 Hydrogen","displayScore":79.1,"evidenceStatus":"supported"},
           {"rank":5,"slug":"gemini-4-carbon","model":"Gemini 4 Carbon","displayScore":88.6,"evidenceStatus":"supported"},
           {"rank":6,"slug":"gpt-6-2-sol","model":"GPT-6.2 Sol","displayScore":85.6,"evidenceStatus":"supported"},
           {"rank":57,"slug":"gpt-6-luna","model":"GPT-6 Luna","displayScore":61.3,"evidenceStatus":"Estimated","url":"https://benchlm.ai/models/gpt-6-luna"},
           {"rank":75,"slug":"glm-5-3-flash","model":"GLM-5.3-Flash","displayScore":60.0},
           {"rank":20,"slug":"deepseek-v4-1-flash","model":"DeepSeek V4.1 Flash","displayScore":73.0,"evidenceStatus":"supported"}
         ],
         "categories":{
           "coding":[{"slug":"claude-opus-5-5","rank":7,"score":87.0},{"slug":"gpt-6-luna","rank":50,"score":62.5}],
           "agentic":[{"slug":"gpt-6-luna","rank":49,"score":63.3}],
           "reasoning":[{"slug":"gpt-6-luna","rank":61,"score":56.8}]
         }}
        """;

    private const string TopLeaderboardJson = """
        {"models":[
          {"rank":8,"model":"Claude Opus 5.5","overallScore":82.4,"evidenceStatus":"supported","interval90":{"lower":78.41,"upper":86.47},
           "categoryScores":{"agentic":87.0,"coding":87.6,"reasoning":80.7,"math":70.1},"categoryRanks":{"agentic":7,"coding":6,"reasoning":9,"math":12}},
          {"rank":3,"model":"Gemini 4 Neon","overallScore":92.5,"evidenceStatus":"supported","interval90":{"lower":88.1,"upper":96.9},
           "categoryScores":{"agentic":91.0,"coding":93.0,"reasoning":92.0},"categoryRanks":{"agentic":3,"coding":3,"reasoning":3}},
          {"rank":30,"model":"Unknown Model","overallScore":70.0}
        ]}
        """;

    private const string PricingJson = """
        {"items":[
          {"slug":"claude-opus-5-5","inputPrice":4,"outputPrice":20},
          {"slug":"gemini-4-neon","inputPrice":3,"outputPrice":15},
          {"slug":"gemini-4-hydrogen","inputPrice":1.5,"outputPrice":7.5},
          {"slug":"gemini-4-carbon","inputPrice":4,"outputPrice":20},
          {"slug":"gpt-6-2-sol","inputPrice":2,"outputPrice":10},
          {"slug":"gpt-6-luna","inputPrice":0.1,"outputPrice":0.5},
          {"slug":"deepseek-v4-1-flash","inputPrice":0.2,"outputPrice":0.8},
          {"slug":"no-price","inputPrice":null,"outputPrice":null}
        ]}
        """;

    private const string WokeyJson = """
        {"data":{"generatedAt":"2026-12-18T08:13:01.193Z","plans":[
          {"slug":"claude-max-20x","status":"published","current":{"apiUsd":{"p25":1779.49,"p50":1973.965650242656,"p75":2098.43},
            "accounts":25,"periodStart":"2026-12-07T04:18:08.513Z","periodEnd":"2026-12-14T04:18:08.513Z"}},
          {"slug":"chatgpt-pro-100-codex","status":"collecting","current":{}},
          {"slug":"chatgpt-pro-200-codex","status":"published","current":{"apiUsd":{"p50":919.37196},"accounts":9,
            "periodStart":"2026-12-07T04:28:10.950Z","periodEnd":"2026-12-14T04:28:10.950Z"}},
          {"slug":"claude-pro","status":"collecting","current":{"apiUsd":{"p50":204.98}}}
        ]}}
        """;

    private sealed class UpstreamHandler(string[] failing) : HttpMessageHandler
    {
        public List<string> UserAgents { get; } = [];
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request);
                UserAgents.Add(request.Headers.UserAgent.ToString());
            }

            var url = request.RequestUri!.ToString();
            if (failing.Any(part => url.Contains(part, StringComparison.Ordinal)))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            var body = url switch
            {
                ModelDigestService.LeaderboardUrl => FullLeaderboardJson,
                ModelDigestService.TopUrl => TopLeaderboardJson,
                ModelDigestService.PricingUrl => PricingJson,
                ModelDigestService.VeniceUrl => """
                    {"data":[
                      {"id":"deepseek-v4-1-flash-uncensored","model_spec":{"pricing":{"input":{"usd":0.33},"output":{"usd":1.32}}}},
                      {"id":"glm-5-3-flash-uncensored","model_spec":{"pricing":{"input":{"usd":0.165},"output":{"usd":0.55}}}},
                      {"id":"other","model_spec":{"pricing":{"input":{"usd":1},"output":{"usd":2}}}},
                      {"id":"other","model_spec":{"pricing":{"input":{"usd":-1},"output":{"usd":3}}}},
                      {"id":"other","model_spec":{"pricing":{"input":{"usd":99}}}}
                    ]}
                    """,
                ModelDigestService.WokeyUsageUrl => WokeyJson,
                ModelDigestService.WokeyAntigravityUrl => Fixture("antigravity-limits.html"),
                _ => null,
            };
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
        }
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
