using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.App.Services.ModelDigest;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// The provider list, the engine table's digest and the quality modes answer from one place, so an
/// extension's ACP agent is in all three with the levels its owner mapped, or in none of them.
/// </summary>
public sealed partial class AntigravityProviderTests
{
    [Fact]
    public async Task An_extension_agent_is_in_the_digest_with_exactly_the_levels_its_owner_mapped()
    {
        await using var engines = await EngineHost.StartAsync();

        var digest = await engines.Digest(Login(Owner));

        Assert.Equal(
        [
            "claude/deep/claude-opus-5-5",
            "deep-only/deep/devstral",
            "many-levels/standard/small", "many-levels/deep/devstral",
        ], digest.Select(Row));
        var entry = digest.Single(e => Text(e, "provider") == "deep-only");
        Assert.Equal("Devstral", Text(entry, "modelLabel"));
        Assert.False(entry.GetProperty("local").GetBoolean());
        foreach (var unknown in new[] { "benchmark", "price", "plan" })
            Assert.Equal(JsonValueKind.Null, entry.GetProperty(unknown).ValueKind);
    }

    [Fact]
    public async Task The_provider_list_the_digest_and_the_quality_modes_agree_on_every_level()
    {
        await using var engines = await EngineHost.StartAsync();

        var digest = (await engines.Digest(Login(Owner))).Select(Row).Order().ToArray();
        var configured = await engines.Get("/ai-session/providers/configured", Login(Owner));
        var modes = (await engines.Get("/ai-session/quality-modes", Login(Owner))).GetProperty("modes");

        Assert.Equal(digest, configured.EnumerateArray().SelectMany(p => p.GetProperty("modes").EnumerateObject()
            .Select(m => $"{Text(p, "slug")}/{m.Name}/{m.Value.GetString()}")).Order());
        Assert.Equal(digest, modes.EnumerateArray().Select(Row).Order());

        // One that is switched off or not tested stays listed, to be set up, with no level to pick.
        foreach (var slug in new[] { "switched-off", "not-tested" })
        {
            var row = configured.EnumerateArray().Single(p => Text(p, "slug") == slug);
            Assert.Empty(row.GetProperty("modes").EnumerateObject());
            Assert.Empty(row.GetProperty("profile").GetProperty("modes").EnumerateObject());
        }
    }

    [Fact]
    public async Task Only_its_owner_sees_an_extension_agent()
    {
        await using var engines = await EngineHost.StartAsync();

        foreach (var other in new[] { Login("someone-else"), Agent("workflow"), new ClaimsPrincipal(new ClaimsIdentity()) })
        {
            Assert.Equal(["claude/deep/claude-opus-5-5"], (await engines.Digest(other)).Select(Row));
            Assert.Equal("claude", Text(Assert.Single((await engines.Get("/ai-session/providers/configured", other)).EnumerateArray()), "slug"));
            Assert.Equal("claude", Text(Assert.Single((await engines.Get("/ai-session/quality-modes", other)).GetProperty("modes").EnumerateArray()), "provider"));
        }
        Assert.Equal(4, (await engines.Digest(Agent("discussion"))).Length);
    }

    private static string? Text(JsonElement row, string property) => row.GetProperty(property).GetString();
    private static string Row(JsonElement row) => $"{Text(row, "provider")}/{Text(row, "qualityTier")}/{Text(row, "model")}";

    private sealed class EngineHost : IAsyncDisposable
    {
        private readonly SessionRecoveryTests.Fixture _recovery = new("maintenance_restart");
        private readonly WebApplication _app = WebApplication.CreateSlimBuilder().Build();
        private readonly WebApplication _digest = WebApplication.CreateSlimBuilder().Build();

        internal static async Task<EngineHost> StartAsync()
        {
            var host = new EngineHost();
            var config = new RedComputeConfig { RedLeafUrl = "http://fixture.invalid" };
            var http = new HttpClient(new EngineLeaf());
            var catalog = new ProviderConfigService(config, (_, _) => { }, http, () => "fixture-service");
            catalog.AttachNamedAcp(new MappedAgents(), "node_fixture");
            await catalog.RefreshAsync();
            var quality = new QualityModeService(config, (_, _) => { }, catalog, http,
                Path.Combine(host._recovery.Root, "tiers.json"), TimeSpan.Zero, TimeSpan.Zero);
            Assert.True(await quality.InitialSyncAsync());

            UnifiedSessionEndpoints.Map(new EndpointRegistry(host._app), new CapabilityRegistry(), new JobTracker(), (_, _) => { }, config,
                quality: quality, providerConfig: catalog, attachmentStore: host._recovery.Attachments, inputQueue: host._recovery.Service());
            // The table's own route, with its public sources unreachable.
            UnifiedSessionEndpoints.MapModelDigest(new EndpointRegistry(host._digest), new CapabilityRegistry(), (_, _) => { },
                () => catalog, () => quality, new ModelDigestService(new EngineLeaf()));
            return host;
        }

        internal async Task<JsonElement[]> Digest(ClaimsPrincipal caller)
            => [.. (await Get(_digest, "/ai-session/model-digest", caller)).GetProperty("entries").EnumerateArray()];

        internal Task<JsonElement> Get(string route, ClaimsPrincipal caller) => Get(_app, route, caller);

        private static async Task<JsonElement> Get(WebApplication app, string route, ClaimsPrincipal caller)
        {
            var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
                .Single(e => e.RoutePattern.RawText == route);
            using var response = new MemoryStream();
            var ctx = new DefaultHttpContext { RequestServices = app.Services, User = caller };
            ctx.SetEndpoint(endpoint);
            ctx.Request.Method = "GET";
            ctx.Response.Body = response;
            await endpoint.RequestDelegate!(ctx);
            Assert.Equal(200, ctx.Response.StatusCode);
            return JsonDocument.Parse(response.ToArray()).RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            await _digest.DisposeAsync();
            _recovery.Dispose();
        }
    }

    /// <summary>What each owner set up: the levels, whether it is on, and what its last test found.</summary>
    private sealed class MappedAgents : INamedAcpAgents
    {
        private static readonly AcpModel[] Models = [new("small", "Small"), new("devstral", "Devstral")];

        public Func<string, CancellationToken, Task<NamedAcpLaunch?>> ResolveLaunchAsync { set { } }

        public NamedAcpSettings GetSettings(NamedAcpLaunch launch) => launch.Provider switch
        {
            "deep-only" => new(1, true, new() { ["deep"] = "devstral" }, "ready", Models),
            // "research" maps to a model the agent no longer offers, "retired" to a level that is gone.
            "many-levels" => new(1, true, new() { ["standard"] = "small", ["deep"] = "devstral", ["research"] = "gone", ["retired"] = "small" }, "ready", Models),
            "switched-off" => new(1, false, new() { ["deep"] = "devstral" }, "ready", Models),
            _ => new(1, true, new() { ["deep"] = "devstral" }, "untested", []),
        };

        public Task<NamedAcpSettings> ProbeAsync(NamedAcpLaunch launch, CancellationToken ct) => throw new NotSupportedException();
        public NamedAcpSettings Configure(NamedAcpLaunch launch, long version, bool enabled, Dictionary<string, string> modes) => throw new NotSupportedException();
        public NamedAcpSettings Restore(NamedAcpLaunch launch, long version) => throw new NotSupportedException();
    }

    private sealed class EngineLeaf : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host != "fixture.invalid") throw new HttpRequestException("No public source in tests.");
            var query = request.RequestUri.Query;
            var json = request.RequestUri.AbsolutePath == "/api/internal/compute/acp-agents"
                ? JsonSerializer.Serialize(new
                {
                    installationId = "fixture-install", ownerId = Owner,
                    agents = new[] { "deep-only", "many-levels", "switched-off", "not-tested" }.Select(provider => new
                    { extensionId = provider, provider, name = provider, executable = provider, arguments = Array.Empty<string>(), revision = "initial" }),
                })
                : query.Contains("type=quality-tier", StringComparison.Ordinal) ? """
                    {"items":[
                      {"id":"t1","slug":"standard","name":"Standard","data":{"label":"Standard","sort_order":1}},
                      {"id":"t2","slug":"deep","name":"Deep","data":{"label":"Deep","sort_order":2}},
                      {"id":"t3","slug":"research","name":"Research","data":{"label":"Research","sort_order":3}}]}
                    """
                : query.Contains("type=quality-mode", StringComparison.Ordinal) ? """
                    {"items":[{"id":"m1","slug":"deep-claude","data":{"quality_tier":"t2","provider":"claude","model":"claude-opus-5-5","is_default":true}}]}
                    """
                : query.Contains("type=provider", StringComparison.Ordinal) ? """
                    {"items":[{"id":"p1","slug":"claude","name":"Claude","data":{"backend":"claude-code","provider_type":"ClaudeCode","status":"active","capabilities":["ai-inference"]}}]}
                    """
                : """{"items":[]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
