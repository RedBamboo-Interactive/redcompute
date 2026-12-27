using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.App.Services.CacheKeepWarm;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

// A Claude session recorded before costs accumulated across CLI processes keeps the last process's
// total, and a resumed one goes on from that stored cost (adba940c, 18 Dec 2026: $1.90 stored for about
// $21 of tokens). Every read path reports at least its token estimate, without storing it.
// (430 x 4 + 45,966,712 x 0.4 + 141,998 x 20) / 1M = 21.2283648.
[Collection("Unified session endpoint mapping")]
public sealed class ClaudeCostFloorTests
{
    private const double Stored = 1.90;
    private const double Estimate = 21.2283648;
    private const int Input = 430, Cached = 45_966_712, Output = 141_998;

    [Fact]
    public async Task A_live_Claude_session_below_its_token_estimate_reads_back_floored_through_GET()
    {
        var (status, session) = await InvokeOnLiveSessionAsync("GET", "/ai-session/sessions/{id}", "?tail=0",
            body => body.GetProperty("session"));

        Assert.Equal(200, status);
        Assert.Equal(Estimate, session.GetProperty("costUsd").GetDouble(), precision: 6);
        Assert.True(session.GetProperty("costEstimated").GetBoolean());
    }

    [Fact]
    public async Task The_resume_answer_built_from_the_live_provider_is_floored_too_and_the_provider_keeps_its_cost()
    {
        var provider = LiveClaude();
        var (status, session) = await InvokeOnLiveSessionAsync("POST", "/ai-session/sessions/{id}/resume", null,
            body => body, provider);

        Assert.Equal(200, status);
        Assert.Equal(Estimate, session.GetProperty("costUsd").GetDouble(), precision: 6);
        Assert.True(session.GetProperty("costEstimated").GetBoolean());
        // A read-time projection: what the provider holds (and stores) is still its accumulated cost.
        Assert.Equal(Stored, ((ClaudeProvider)(object)provider).Info().CostUsd);
    }

    [Fact]
    public async Task The_rule_floors_Claude_only_keeps_a_higher_reported_cost_and_is_idempotent()
    {
        var quality = await PricedQualityModesAsync();

        var claude = Session("claude-code", Stored);
        ClaudeCostFloor.Apply(ClaudeCostFloor.Apply(claude, quality), quality);
        Assert.Equal(Estimate, claude.CostUsd!.Value, precision: 6);
        Assert.True(claude.CostEstimated);

        var higher = ClaudeCostFloor.Apply(Session("claude-code", 25.0), quality);
        Assert.Equal(25.0, higher.CostUsd);
        Assert.False(higher.CostEstimated);

        var none = ClaudeCostFloor.Apply(Session("claude-code", null), quality);
        Assert.Equal(Estimate, none.CostUsd!.Value, precision: 6);

        var codex = ClaudeCostFloor.Apply(Session("codex", Stored), quality);
        Assert.Equal(Stored, codex.CostUsd);
        Assert.False(codex.CostEstimated);

        // No pricing for the model: nothing to floor with.
        var unpriced = Session("claude-code", Stored);
        unpriced.Model = "claude-unknown";
        Assert.Equal(Stored, ClaudeCostFloor.Apply(unpriced, quality).CostUsd);
        Assert.Equal(Stored, ClaudeCostFloor.Apply(Session("claude-code", Stored), null).CostUsd);
    }

    private static UnifiedSessionInfo Session(string provider, double? cost) => new()
    {
        Id = "session-1", Provider = provider, ProjectName = "p", ProjectPath = "/p", Status = SessionStatus.Idle,
        StartedAt = DateTimeOffset.UtcNow, UserId = "owner", Model = "claude-opus-5-5", CostUsd = cost,
        InputTokens = Input, CachedInputTokens = Cached, OutputTokens = Output,
    };

    internal static async Task<(int Status, JsonElement Session)> InvokeOnLiveSessionAsync(string method, string pattern,
        string? query, Func<JsonElement, JsonElement> select, SessionWorkStateTests.ITestProvider? provider = null,
        CacheKeepWarmCoordinator? keepWarm = null)
    {
        provider ??= LiveClaude();
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var registry = new CapabilityRegistry();
        registry.Register("ai-session", new CapabilityDefinition { Slug = "ai-session", DisplayName = "AI Session" },
            new CapabilityConfig(), new Dictionary<string, IBackendProvider> { ["claude-code"] = provider }, "claude-code");
        var quality = await PricedQualityModesAsync();
        var reader = new RedLeafSessionReader(new HttpClient(new RedLeaf(((ClaudeProvider)(object)provider).PromptCache)) { BaseAddress = new Uri("http://redleaf/") }, quality);
        await using var app = WebApplication.CreateSlimBuilder().Build();
        UnifiedSessionEndpoints.Map(new EndpointRegistry(app), registry, new NullJobs(), (_, _) => { }, f.Config,
            quality: quality, redLeafReader: reader, attachmentStore: f.Attachments, inputQueue: f.Service(),
            settleMirror: (_, _) => Task.CompletedTask, cacheKeepWarm: keepWarm);

        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Single(item => item.RoutePattern.RawText == pattern
                && item.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
        var context = new DefaultHttpContext
        {
            RequestServices = app.Services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "owner")], "signed")),
        };
        context.SetEndpoint(endpoint);
        context.Request.Method = method;
        if (query is not null) context.Request.QueryString = new QueryString(query);
        context.Request.RouteValues["id"] = "session-1";
        context.Request.RouteValues["provider"] = "claude-code";
        context.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.True(context.Response.StatusCode == 200, body);
        return (context.Response.StatusCode, select(JsonDocument.Parse(body).RootElement).Clone());
    }

    private static async Task<QualityModeService> PricedQualityModesAsync()
    {
        var config = new RedComputeConfig { RedLeafUrl = "http://redleaf" };
        var log = new Action<string, Guid?>((_, _) => { });
        var quality = new QualityModeService(config, log, new ProviderConfigService(config, log),
            new HttpClient(new RedLeaf()),
            Path.Combine(Path.GetTempPath(), $"redcompute-cost-floor-{Guid.NewGuid():N}.json"),
            TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2));
        Assert.True(await quality.InitialSyncAsync());
        return quality;
    }

    /// <summary>RedLeaf: the model pricing, and the live session's `ai-session` entity as its mirror wrote it.</summary>
    private sealed class RedLeaf(PromptCacheUsage? promptCache = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var query = request.RequestUri?.Query ?? "";
            var json = query switch
            {
                var q when q.Contains("type=quality-tier", StringComparison.Ordinal) =>
                    "{\"items\":[{\"id\":\"tier-deep\",\"slug\":\"deep\",\"name\":\"Deep\",\"data\":{\"label\":\"Deep\",\"sort_order\":1}}]}",
                var q when q.Contains("type=quality-mode", StringComparison.Ordinal) =>
                    "{\"items\":[{\"id\":\"mode-deep-claude\",\"slug\":\"deep-claude\",\"data\":{\"quality_tier\":\"tier-deep\",\"provider\":\"claude-code\",\"model\":\"claude-opus-5-5\",\"effort\":\"high\",\"is_default\":true}}]}",
                var q when q.Contains("type=inference-model", StringComparison.Ordinal) =>
                    "{\"items\":[{\"id\":\"opus\",\"slug\":\"claude-opus-5-5\",\"data\":{\"model_id\":\"claude-opus-5-5\",\"cost_input\":4.0,\"cost_cached_input\":0.4,\"cost_output\":20.0}}]}",
                var q when q.Contains("type=suite-config", StringComparison.Ordinal) =>
                    "{\"items\":[{\"id\":\"suite\",\"slug\":\"suite-config\",\"data\":{\"default_quality_tier\":\"tier-deep\"}}]}",
                _ when request.RequestUri!.AbsolutePath.StartsWith("/api/entities", StringComparison.Ordinal) =>
                    JsonSerializer.Serialize(new
                    {
                        items = new[]
                        {
                            new
                            {
                                id = "entity-1", name = "Long Claude session",
                                data = JsonSerializer.Serialize(new
                                {
                                    session_id = "session-1", provider = "claude-code", active_provider = "claude-code",
                                    status = "Idle", user_id = "owner", started_at = "2026-12-01T10:00:00Z",
                                    model = "claude-opus-5-5", message_count = 120, cost_usd = Stored,
                                    input_tokens = Input, cache_read_input_tokens = Cached, output_tokens = Output,
                                    prompt_cache = promptCache,
                                }),
                            },
                        },
                    }),
                _ => "{\"items\":[]}",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static SessionWorkStateTests.ITestProvider LiveClaude()
        => DispatchProxy.Create<SessionWorkStateTests.ITestProvider, ClaudeProvider>();

    /// <summary>The live Claude provider: the session it runs, with the cost it accumulated and stores.</summary>
    public class ClaudeProvider : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => SessionProviderProxy.Route(method, args, InvokeProvider);

        public PromptCacheUsage? PromptCache { get; set; }

        public UnifiedSessionInfo Info() => new()
        {
            Id = "session-1", Provider = "claude-code", ProjectName = "p", ProjectPath = "/p", Status = SessionStatus.Idle,
            StartedAt = DateTimeOffset.UtcNow, UserId = "owner", Model = "claude-opus-5-5", CostUsd = Stored,
            InputTokens = Input, CachedInputTokens = Cached, OutputTokens = Output, ProviderSessionId = "adba940c",
            PromptCache = PromptCache,
        };

        private object? InvokeProvider(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_ProviderId": return "claude-code";
                case "get_ProviderDisplayName": return "Claude Code";
                case "get_Capabilities": return SessionCapabilities.PersistentSessions | SessionCapabilities.Resume;
                case "get_Name": return "Claude Code";
                case "get_SupportedAccessLevels": return (IReadOnlyList<string>)[];
                case "get_LastStartErrorCode": return null;
                case "get_CapabilitySlug": return "ai-session";
                case "get_HealthCheckInterval": return TimeSpan.FromSeconds(10);
                case nameof(ISessionProvider.GetSession): return (Info(), new List<UnifiedMessageRecord>());
                case nameof(ISessionProvider.GetPendingQuestions): return (IReadOnlyList<PendingSessionQuestion>)[];
                case nameof(ISessionProvider.GetBackgroundTasks): return (IReadOnlyList<BackgroundTaskInfo>)[];
                case nameof(IProviderUsageSource.GetProviderUsageAsync):
                    return Task.FromResult<ProviderUsageSnapshot?>(new("claude-code", "Claude Code", "max", DateTimeOffset.UtcNow, []));
                case nameof(ISessionProvider.ResumeSessionAsync): return Task.FromResult<UnifiedSessionInfo?>(Info());
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    private sealed class NullJobs : IJobTracker
    {
        public JobRecord CreateJob(JobSubmission submission) => new()
            { CapabilitySlug = submission.CapabilitySlug, ProviderName = submission.ProviderName };
        public void MarkRunning(Guid jobId) { }
        public void MarkCompleted(Guid jobId, string? outputLocation = null, long? outputSizeBytes = null,
            string? contentType = null, string? resultJson = null, double? costUsd = null) { }
        public void MarkFailed(Guid jobId, string errorMessage, string? errorDetails = null, string? resultJson = null) { }
        public void MarkCancelled(Guid jobId) { }
        public void UpdateName(Guid jobId, string name) { }
    }
}
