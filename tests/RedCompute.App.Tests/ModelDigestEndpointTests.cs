using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.App.Services.ModelDigest;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.PluginSdk;
using Xunit;
using Xunit.Abstractions;

namespace RedCompute.App.Tests;

public sealed class ModelDigestEndpointTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Route_is_listed_in_discovery_beside_the_session_routes()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();
        var endpoints = new EndpointRegistry(app);

        UnifiedSessionEndpoints.MapModelDigest(endpoints, new CapabilityRegistry(), new RedComputeConfig(), (_, _) => { },
            () => null, () => null);

        var route = Assert.Single(endpoints.GetEndpoints(), endpoint => endpoint.Path == "/ai-session/model-digest");
        Assert.Equal("GET", route.Method);
        Assert.Contains("BenchLM.ai", route.Description);
        Assert.Contains("CC BY-NC 4.0", route.Description);
        Assert.Contains("Wokey", route.Description);
        Assert.Contains("extra.subscriptionPlan", route.Description);
    }

    [Fact]
    public async Task Without_provider_and_quality_services_the_route_is_not_configured()
    {
        await using var host = await DigestHost.StartAsync(new ModelDigestService(new UnreachableHandler()), configured: false);

        using var response = await host.Client.GetAsync("/ai-session/model-digest");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Answers_the_contract_over_http_with_every_upstream_down()
    {
        await using var host = await DigestHost.StartAsync(new ModelDigestService(new UnreachableHandler()));

        var digest = await host.GetDigestAsync();

        Assert.Null(digest["totalRanked"]?.GetValue<int?>());
        Assert.All(digest["sources"]!.AsArray(), source => Assert.False(source!["ok"]!.GetValue<bool>()));
        var claude = Entry(digest, "anthropic-direct", "deep");
        Assert.Equal("deep-claude", claude["qualityMode"]!.GetValue<string>());
        Assert.Equal("claude-opus-5-5", claude["model"]!.GetValue<string>());
        Assert.Equal("Opus 5.5", claude["modelLabel"]!.GetValue<string>());
        Assert.Null(claude["benchmark"]);
        Assert.Null(claude["price"]);
        Assert.Null(claude["plan"]);
        Assert.True(Entry(digest, "ollama-local", "deep")["local"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Answers_with_plan_and_pace_from_the_provider_setting_and_its_usage()
    {
        var usage = new StubUsage("claude-code", usedPercent: 66, resetsIn: TimeSpan.FromHours(5));
        await using var host = await DigestHost.StartAsync(new ModelDigestService(new CannedUpstreams()), usage);

        var digest = await host.GetDigestAsync();

        var plan = Entry(digest, "anthropic-direct", "deep")["plan"]!;
        Assert.Equal("claude-max-20x", plan["slug"]!.GetValue<string>());
        Assert.Equal(0.0935, plan["effective"]!["inputPerM"]!.GetValue<double>(), precision: 4);
        var pace = plan["pace"]!;
        Assert.Equal(66, pace["usedPercent"]!.GetValue<double>());
        Assert.True(pace["effective"]!["inputPerM"]!.GetValue<double>() > 0.0935);
        Assert.Equal(1, usage.Calls);

        // Usage is read at most once a minute; a second digest reuses it.
        await host.GetDigestAsync();
        Assert.Equal(1, usage.Calls);

        // The Google plan on Carbon prices the all-Carbon quota.
        Assert.Equal(730, Entry(digest, "antigravity-api", "research")["plan"]!["weeklyApiValueUsd"]!.GetValue<double>());
        Assert.Null(Entry(digest, "codex-default", "deep")["plan"]);   // no plan set
    }

    [Fact]
    public async Task A_plan_saved_through_the_provider_settings_form_reaches_the_digest()
    {
        // Leaf's provider form saves a field as PUT /compute/settings/capability/ai-session/provider/{name}
        // with {"extra":{...}}: RedCompute's provider config holds it (as a JsonElement), the entity does not.
        var config = new RedComputeConfig { RedLeafUrl = "http://redleaf.invalid" };
        using var relayed = JsonDocument.Parse("{\"subscriptionPlan\":\"chatgpt-pro-200-codex\"}");
        config.Capabilities["ai-session"] = new CapabilityConfig
        {
            Providers =
            {
                ["codex"] = new ProviderConfig
                {
                    Type = "Codex",
                    Extra = new Dictionary<string, object?> { ["subscriptionPlan"] = relayed.RootElement.GetProperty("subscriptionPlan").Clone() },
                },
            },
        };
        await using var host = await DigestHost.StartAsync(new ModelDigestService(new CannedUpstreams()), config: config);

        var digest = await host.GetDigestAsync();

        var plan = Entry(digest, "codex-default", "deep")["plan"]!;
        Assert.Equal("chatgpt-pro-200-codex", plan["slug"]!.GetValue<string>());
        Assert.Equal("ChatGPT Pro $200", plan["label"]!.GetValue<string>());
        Assert.Equal(919.37, plan["weeklyApiValueUsd"]!.GetValue<double>());
    }

    [Fact]
    public async Task A_caller_without_a_user_gets_no_account_pace()
    {
        var usage = new StubUsage("claude-code", usedPercent: 66, resetsIn: TimeSpan.FromHours(5));
        await using var host = await DigestHost.StartAsync(new ModelDigestService(new CannedUpstreams()), usage, signedIn: false);

        var digest = await host.GetDigestAsync();

        Assert.NotNull(Entry(digest, "anthropic-direct", "deep")["plan"]);
        Assert.Null(Entry(digest, "anthropic-direct", "deep")["plan"]!["pace"]);
        Assert.Equal(0, usage.Calls);
    }

    /// <summary>
    /// The live proof: a disposable host on its own port, the real BenchLM and Wokey upstreams,
    /// the provider and mode catalogue of the reference installation (served by a fake RedLeaf)
    /// and a stub usage source for Claude. Writes the answer to REDCOMPUTE_MODEL_DIGEST_OUT when set.
    /// </summary>
    [LiveModelDigestFact]
    public async Task Live_upstreams_answer_the_contract()
    {
        var usage = new StubUsage("claude-code", usedPercent: 66, resetsIn: TimeSpan.FromHours(5));
        await using var host = await DigestHost.StartAsync(new ModelDigestService(), usage);

        var digest = await host.GetDigestAsync();
        var json = digest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        output.WriteLine(json);
        if (Environment.GetEnvironmentVariable("REDCOMPUTE_MODEL_DIGEST_OUT") is { Length: > 0 } path)
            await File.WriteAllTextAsync(path, json);

        Assert.All(digest["sources"]!.AsArray(), source => Assert.True(source!["ok"]!.GetValue<bool>(), source!.ToJsonString()));
        Assert.True(digest["totalRanked"]!.GetValue<int>() > 50);
        var opus = Entry(digest, "anthropic-direct", "deep");
        Assert.Equal("claude-opus-5-5", opus["benchmark"]!["slug"]!.GetValue<string>());
        Assert.NotNull(opus["price"]);
        Assert.NotNull(opus["plan"]!["effective"]);
        Assert.NotNull(Entry(digest, "antigravity-api", "deep")["plan"]);
        Assert.Null(Entry(digest, "venice-deepseek", "deep")["benchmark"]);
    }

    private static JsonNode Entry(JsonNode digest, string provider, string tier)
        => digest["entries"]!.AsArray().Single(entry =>
            entry!["provider"]!.GetValue<string>() == provider && entry["qualityTier"]!.GetValue<string>() == tier)!;

    // ---- host --------------------------------------------------------------------------------

    private sealed class DigestHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _cachePath;
        public HttpClient Client { get; }

        private DigestHost(WebApplication app, HttpClient client, string cachePath)
        {
            _app = app;
            Client = client;
            _cachePath = cachePath;
        }

        public static async Task<DigestHost> StartAsync(ModelDigestService digest, IProviderUsageSource? usage = null,
            bool signedIn = true, bool configured = true, RedComputeConfig? config = null)
        {
            config ??= new RedComputeConfig { RedLeafUrl = "http://redleaf.invalid" };
            var log = new Action<string, Guid?>((_, _) => { });
            var catalog = new HttpClient(new FakeRedLeaf());
            var providers = new ProviderConfigService(config, log, catalog);
            await providers.RefreshAsync();
            var cachePath = Path.Combine(Path.GetTempPath(), $"redcompute-model-digest-modes-{Guid.NewGuid():N}.json");
            var quality = new QualityModeService(config, log, providers, new HttpClient(new FakeRedLeaf()), cachePath,
                TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2));
            Assert.True(await quality.InitialSyncAsync());

            var registry = new CapabilityRegistry();
            if (usage is not null)
                registry.Register("ai-session", new CapabilityDefinition { Slug = "ai-session", DisplayName = "AI Session" },
                    new CapabilityConfig(), new Dictionary<string, IBackendProvider> { ["claude-code"] = (IBackendProvider)usage }, "claude-code");

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            if (signedIn)
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "owner")], "signed"));
                    return next(context);
                });
            UnifiedSessionEndpoints.MapModelDigest(new EndpointRegistry(app), registry, config, log,
                () => configured ? providers : null, () => configured ? quality : null, digest);
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return new DigestHost(app, new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(60) }, cachePath);
        }

        public async Task<JsonNode> GetDigestAsync()
        {
            using var response = await Client.GetAsync("/ai-session/model-digest");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            return JsonNode.Parse(body)!;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            if (File.Exists(_cachePath)) File.Delete(_cachePath);
        }
    }

    /// <summary>The provider and quality-mode entities of the reference installation (18 Dec 2026), with plans set.</summary>
    private sealed class FakeRedLeaf : HttpMessageHandler
    {
        private static readonly (string Provider, string Tier, string Slug, string Model)[] Modes =
        [
            ("anthropic-direct", "fast", "fast-claude", "claude-haiku-5-5"),
            ("anthropic-direct", "standard", "standard-claude", "claude-sonnet-5-5"),
            ("anthropic-direct", "deep", "deep-claude", "claude-opus-5-5"),
            ("anthropic-direct", "research", "research-claude", "claude-fable-5-2"),
            ("codex-default", "fast", "fast-codex", "gpt-6-luna"),
            ("codex-default", "standard", "standard-codex", "gpt-6.2-sol"),
            ("codex-default", "deep", "deep-codex", "gpt-6.2-sol"),
            ("codex-default", "research", "research-codex", "gpt-6.3-astra"),
            ("antigravity-api", "fast", "fast-antigravity", "gemini-4-hydrogen"),
            ("antigravity-api", "standard", "standard-antigravity", "gemini-4-hydrogen"),
            ("antigravity-api", "deep", "deep-antigravity", "gemini-4-neon"),
            ("antigravity-api", "research", "research-antigravity", "gemini-4-carbon"),
            ("venice-deepseek", "deep", "venice-deepseek-deep", "venice-deepseek/deepseek-v4-1-flash-uncensored"),
            ("ollama-local", "deep", "ollama-deep", "ollama/qwen3.8-uncensored-standard"),
            ("muse-spark", "deep", "deep-muse-spark", "meta/muse-spark-deep"),
            ("opencode-default", "standard", "standard-opencode", "sonnet"),
        ];

        private const string Providers = """
            {"items":[
              {"id":"p-claude","slug":"anthropic-direct","name":"Claude Code","data":{"backend":"claude-code","provider_type":"ClaudeCode","status":"active","capabilities":["ai-inference"],"endpoint_url":"https://api.anthropic.com","settings":{"extra":{"MaxSessions":99,"subscriptionPlan":"claude-max-20x"}}}},
              {"id":"p-codex","slug":"codex-default","name":"Codex","data":{"backend":"codex","provider_type":"Codex","status":"active","capabilities":["ai-inference"],"endpoint_url":""}},
              {"id":"p-antigravity","slug":"antigravity-api","name":"Antigravity","data":{"backend":"antigravity","provider_type":"Antigravity","runtime_binding":"dedicated","status":"active","capabilities":["ai-inference"],"endpoint_url":"https://generativelanguage.googleapis.com","settings":{"extra":{"subscriptionPlan":"google-ai-ultra"}}}},
              {"id":"p-venice","slug":"venice-deepseek","name":"Venice","data":{"backend":"opencode","runtime_binding":"shared","status":"active","capabilities":["ai-inference"],"endpoint_url":"https://api.venice.ai/api/v1","settings":{"opencode":{"id":"venice-deepseek","models":{"deepseek-v4-1-flash-uncensored":{"name":"DeepSeek V4.1 Flash Uncensored"}}}}}},
              {"id":"p-ollama","slug":"ollama-local","name":"Ollama","data":{"backend":"opencode","status":"active","endpoint_url":"http://localhost:11434/v1"}},
              {"id":"p-muse","slug":"muse-spark","name":"Muse Spark","data":{"backend":"opencode","runtime_binding":"shared","status":"active","endpoint_url":"https://api.ai.meta.com/v1","settings":{"opencode":{"id":"meta","models":{"muse-spark-deep":{"name":"Muse Spark Deep"}}}}}},
              {"id":"p-opencode","slug":"opencode-default","name":"OpenCode","data":{"backend":"opencode","provider_type":"OpenCode","status":"active","capabilities":["ai-inference"]}},
              {"id":"p-suno","slug":"suno","name":"Suno","data":{"provider_type":"Suno","backend":"suno","status":"active","capabilities":["music-generation"]}}
            ]}
            """;

        private const string Tiers = """
            {"items":[
              {"id":"tier-fast","slug":"fast","name":"Fast","data":{"label":"Fast","sort_order":0}},
              {"id":"tier-standard","slug":"standard","name":"Standard","data":{"label":"Standard","sort_order":1}},
              {"id":"tier-deep","slug":"deep","name":"Deep","data":{"label":"Deep","sort_order":2}},
              {"id":"tier-research","slug":"research","name":"Research","data":{"label":"Research","sort_order":3}}
            ]}
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            var json = query switch
            {
                _ when query.Contains("type=quality-tier", StringComparison.Ordinal) => Tiers,
                _ when query.Contains("type=quality-mode", StringComparison.Ordinal) => ModesJson(),
                _ when query.Contains("type=provider", StringComparison.Ordinal) => Providers,
                _ => """{"items":[]}""",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }

        private static string ModesJson() => new JsonObject
        {
            ["items"] = new JsonArray(Modes.Select(mode => (JsonNode)new JsonObject
            {
                ["id"] = "mode-" + mode.Slug,
                ["slug"] = mode.Slug,
                ["data"] = new JsonObject
                {
                    ["quality_tier"] = "tier-" + mode.Tier,
                    ["provider"] = mode.Provider,
                    ["model"] = mode.Model,
                    ["is_default"] = true,
                },
            }).ToArray()),
        }.ToJsonString();
    }

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("No such host is known.");
    }

    /// <summary>Minimal upstream answers: Opus and the Gemini 4 family, Claude Ultra, and the saved Antigravity table.</summary>
    private sealed class CannedUpstreams : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.ToString() switch
            {
                ModelDigestService.LeaderboardUrl => """
                    {"counts":{"overall":224},"items":[
                      {"rank":8,"slug":"claude-opus-5-5","model":"Claude Opus 5.5","displayScore":82.4,"evidenceStatus":"supported"},
                      {"rank":5,"slug":"gemini-4-carbon","model":"Gemini 4 Carbon","displayScore":88.6,"evidenceStatus":"supported"}]}
                    """,
                ModelDigestService.TopUrl => """{"models":[]}""",
                ModelDigestService.PricingUrl => """
                    {"items":[{"slug":"claude-opus-5-5","inputPrice":4,"outputPrice":20},{"slug":"gemini-4-carbon","inputPrice":4,"outputPrice":20}]}
                    """,
                ModelDigestService.WokeyUsageUrl => """
                    {"data":{"plans":[{"slug":"claude-max-20x","status":"published","current":{"apiUsd":{"p50":1973.97},"accounts":25,
                      "periodStart":"2026-12-07T04:18:08Z","periodEnd":"2026-12-14T04:18:08Z"}},
                      {"slug":"chatgpt-pro-200-codex","status":"published","current":{"apiUsd":{"p50":919.37196},"accounts":9}}]}}
                    """,
                ModelDigestService.WokeyAntigravityUrl => File.ReadAllText(
                    Path.Combine(AppContext.BaseDirectory, "Fixtures", "model-digest", "antigravity-limits.html")),
                _ => throw new HttpRequestException("unexpected upstream"),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
        }
    }

    /// <summary>A Claude usage source with a fixed weekly window, counting its reads.</summary>
    private sealed class StubUsage(string providerId, double usedPercent, TimeSpan resetsIn) : IBackendProvider, IProviderUsageSource
    {
        private int _calls;
        public int Calls => _calls;
        public string ProviderId => providerId;
        public string Name => providerId;
        public string CapabilitySlug => "ai-session";
        public TimeSpan HealthCheckInterval => TimeSpan.FromMinutes(1);

        public Task<ProviderUsageSnapshot?> GetProviderUsageAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult<ProviderUsageSnapshot?>(new ProviderUsageSnapshot(providerId, "Claude Code", null, now,
                [new ProviderUsageBucket("claude", "Claude", [new ProviderUsageWindow("seven_day", usedPercent, 10_080, now + resetsIn)])]));
        }

        public Task<bool> StartAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<BackendStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(BackendStatus.Running);
        public string? GetProxyTargetUrl() => null;
        public Task<JobResult?> ExecuteAsync(JobRequest request, CancellationToken ct = default) => Task.FromResult<JobResult?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Skipped unless REDCOMPUTE_LIVE_MODEL_DIGEST=1: calls the real BenchLM.ai and Wokey upstreams.</summary>
public sealed class LiveModelDigestFactAttribute : FactAttribute
{
    public LiveModelDigestFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("REDCOMPUTE_LIVE_MODEL_DIGEST") != "1")
            Skip = "Set REDCOMPUTE_LIVE_MODEL_DIGEST=1 to call the live BenchLM.ai and Wokey upstreams";
    }
}
