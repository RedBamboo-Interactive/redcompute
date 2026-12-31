using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Antigravity;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

public sealed partial class AntigravityProviderTests
{
    [Fact]
    public async Task NamedAcp_setup_picker_and_session_share_one_runtime_with_no_global_modes()
    {
        using var cli = new ProbeHarness("named-acp");
        var script = Replied();
        var results = script["rpc"]!["results"]!;
        var carbon = results["session/new"]!["configOptions"]![0]!.DeepClone();
        carbon["currentValue"] = "gemini-4-carbon";
        results["session/set_config_option"] = new JsonObject { ["configOptions"] = new JsonArray(carbon) };
        cli.Install("fixture-one", script);
        using var recovery = new SessionRecoveryTests.Fixture("maintenance_restart");
        var jobs = new JobTracker();
        var storage = Path.Combine(cli.Root, "state");
        var executionHost = new ProbePathHost(cli.CliDirectory);
        await using var host = new AcpProvider("ai-session", jobs, (_, _) => { }, executionHost, storage, "node_fixture");
        using var leaf = new NamedLeaf();
        using var http = new HttpClient(leaf);
        var config = new RedComputeConfig { RedLeafUrl = "http://fixture.invalid" };
        var catalog = new ProviderConfigService(config, (_, _) => { }, http, () => leaf.Token);
        catalog.AttachAcp(host);
        catalog.AttachNamedAcp(host, "node_fixture");
        using var qualityHttp = new HttpClient(new QualityModeServiceTests.CatalogHandler(modesJson: "[]", tiersJson: """
            {"items":[{"id":"t1","slug":"standard","data":{"label":"Standard","sort_order":1}},{"id":"t2","slug":"deep","data":{"label":"Deep","sort_order":2}}]}
            """));
        var quality = new QualityModeService(config, (_, _) => { }, catalog, qualityHttp,
            Path.Combine(cli.Root, "tiers.json"), TimeSpan.Zero, TimeSpan.Zero);
        Assert.True(await quality.InitialSyncAsync());
        Assert.Equal(["standard", "deep"], quality.GetTiers().Select(tier => tier.Slug));
        Assert.Empty(quality.GetAll());

        var registry = new CapabilityRegistry();
        registry.Register("ai-session", new CapabilityDefinition { Slug = "ai-session", DisplayName = "AI Session" },
            new CapabilityConfig(), new Dictionary<string, IBackendProvider> { ["acp"] = host }, "acp");
        await using var app = WebApplication.CreateSlimBuilder().Build();
        var endpoints = new EndpointRegistry(app);
        NamedAcpEndpoints.Map(endpoints, catalog);
        UnifiedSessionEndpoints.Map(endpoints, registry, jobs, (_, _) => { }, config,
            quality: quality, providerConfig: catalog, attachmentStore: recovery.Attachments, inputQueue: recovery.Service());

        async Task<(int Status, JsonElement Body)> Call(string route, string? action = null, object? request = null,
            ClaimsPrincipal? principal = null, string provider = "fixture-one")
        {
            var method = request == null ? "GET" : "POST";
            if (action is not null) route += "/" + action;
            var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
                .Single(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
            var ctx = new DefaultHttpContext { RequestServices = app.Services, User = principal ?? Login(Owner) };
            ctx.SetEndpoint(endpoint);
            ctx.Request.Method = method;
            ctx.Request.RouteValues["provider"] = provider;
            if (request is not null)
            {
                var body = JsonSerializer.SerializeToUtf8Bytes(request);
                ctx.Request.Body = new MemoryStream(body);
                ctx.Request.ContentLength = body.Length;
                ctx.Request.ContentType = "application/json";
            }
            using var response = new MemoryStream();
            ctx.Response.Body = response;
            await endpoint.RequestDelegate!(ctx);
            return (ctx.Response.StatusCode, response.Length == 0 ? default : JsonDocument.Parse(response.ToArray()).RootElement.Clone());
        }

        const string setup = "/ai-session/acp-agents";
        const string edit = setup + "/{provider}";
        const string picker = "/ai-session/providers/configured";
        Assert.Equal(403, (await Call(setup, principal: Login("someone-else"))).Status);
        Assert.Equal(403, (await Call(setup, principal: Login("local-user", "LocalDefault"))).Status);
        Assert.Equal(403, (await Call(setup, principal: Agent("workflow"))).Status);
        var setupRows = (await Call(setup, principal: Agent("discussion"))).Body.EnumerateArray().ToArray();
        Assert.Equal(2, setupRows.Length);
        Assert.All(setupRows, row => Assert.Equal("untested", row.GetProperty("state").GetString()));
        Assert.Empty((await Call(picker, principal: Login("someone-else"))).Body.EnumerateArray());
        var rows = (await Call(picker)).Body.EnumerateArray().ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal("fixture-one", rows[0].GetProperty("profile").GetProperty("extensionId").GetString());
        Assert.Empty(rows[0].GetProperty("profile").GetProperty("modes").EnumerateObject());
        Assert.DoesNotContain("executable", rows[0].GetRawText(), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(400, (await Call(edit, "probe", new { executable = "other" })).Status);
        var first = (await Call(edit, "probe", new { })).Body;
        Assert.Equal("ready", first.GetProperty("state").GetString());
        Assert.False(first.GetProperty("canRestore").GetBoolean());
        Assert.Equal(2, first.GetProperty("models").GetArrayLength());
        var firstDirectory = Assert.IsType<string>(executionHost.LastWorkingDirectory);
        Assert.False(Directory.Exists(firstDirectory));
        var failed = (await Call(edit, "probe", new { }, provider: "fixture-two")).Body;
        Assert.Equal("missing", failed.GetProperty("state").GetString());
        Assert.Empty(failed.GetProperty("models").EnumerateArray());
        cli.Install("fixture-two", Replied());
        var second = (await Call(edit, "probe", new { }, provider: "fixture-two")).Body;
        Assert.Equal("ready", second.GetProperty("state").GetString());
        var secondDirectory = Assert.IsType<string>(executionHost.LastWorkingDirectory);
        Assert.NotEqual(firstDirectory, secondDirectory);
        Assert.False(Directory.Exists(secondDirectory));
        var secondConfigured = await Call(edit, "configure", new
        {
            version = second.GetProperty("version").GetInt64(), enabled = false, modes = new { deep = "gemini-4-carbon" },
        }, provider: "fixture-two");
        Assert.Equal(200, secondConfigured.Status);
        Assert.Equal(200, (await Call(edit, "configure", new
        {
            version = secondConfigured.Body.GetProperty("version").GetInt64(), enabled = false, modes = new { deep = Model },
        }, provider: "fixture-two")).Status);
        var reduced = Replied();
        var choices = (JsonArray)reduced["rpc"]!["results"]!["session/new"]!["configOptions"]![0]!["options"]!;
        choices.RemoveAt(1);
        File.WriteAllText(Path.Combine(cli.CliDirectory, "fixture-two.probe.json"), reduced.ToJsonString());
        var reducedProbe = (await Call(edit, "probe", new { }, provider: "fixture-two")).Body;
        Assert.Equal("ready", reducedProbe.GetProperty("state").GetString());
        Assert.False(reducedProbe.GetProperty("canRestore").GetBoolean());
        Assert.Equal(400, (await Call(edit, "restore", new { version = reducedProbe.GetProperty("version").GetInt64() },
            provider: "fixture-two")).Status);
        Assert.Empty(jobs.Created);
        var launch = Assert.Single((await catalog.RefreshNamedAcpAsync(default))!.Agents, a => a.Launch.Provider == "fixture-one").Launch;
        var launches = executionHost.Starts;
        var version = first.GetProperty("version").GetInt64();
        Assert.Equal(400, (await Call(edit, "configure", new { version, enabled = true, modes = new { deep = "made-up" } })).Status);
        var configured = await Call(edit, "configure", new { version, enabled = true, modes = new { standard = "gemini-4-carbon", deep = Model } });
        Assert.Equal(200, configured.Status);
        Assert.True(configured.Body.GetProperty("canRestore").GetBoolean());
        Assert.Equal(409, (await Call(edit, "restore", new { version })).Status);
        var mapped = (await Call(picker)).Body[0].GetProperty("profile");
        Assert.Equal(Model, mapped.GetProperty("modes").GetProperty("deep").GetString());
        Assert.Equal(launches, executionHost.Starts);
        Assert.True(host.GetSettings(launch).Enabled);

        // Each level its owner mapped starts on exactly that level's model.
        var standard = await Call("/ai-session/sessions", request: new { provider = "fixture-one", qualityTier = "standard", projectPath = cli.Root, accessLevel = "ask" });
        Assert.True(standard.Status == 200, standard.Body.GetRawText());
        var standardId = standard.Body.GetProperty("id").GetString()!;
        Assert.Equal("gemini-4-carbon", host.GetSessionInfo(standardId)!.Model);
        await host.StopSessionAsync(standardId);
        jobs.Created.Clear();
        var start = await Call("/ai-session/sessions", request: new { provider = "fixture-one", qualityTier = "deep", projectPath = cli.Root, accessLevel = "ask" });
        Assert.True(start.Status == 200, start.Body.GetRawText());
        var session = host.GetSessionInfo(start.Body.GetProperty("id").GetString()!)!;
        Assert.Equal("acp", session.Provider);
        Assert.Equal("fixture-one", session.ProviderEntity);
        Assert.Equal(Model, session.Model);
        Assert.Equal(Native, session.ProviderSessionId);
        var owner = SessionPersonInput.Stamp(Provenance(), true);
        leaf.Token = null;
        var requests = leaf.AgentRequests;
        Assert.Null(await host.ResumeSessionAsync(session.Id, owner));
        Assert.Null(await host.StartSessionAsync(cli.Root, Model, Owner, null, null, null, null, null,
            null, "deep", "fixture-one", null, owner));
        Assert.Equal(requests, leaf.AgentRequests);
        Assert.Null(catalog.NamedAcpSnapshot);
        leaf.Token = NamedLeaf.ServiceToken;
        Assert.NotNull(await catalog.RefreshNamedAcpAsync(default));
        leaf.Status = HttpStatusCode.ServiceUnavailable;
        Assert.Null(await host.ResumeSessionAsync(session.Id, owner));
        Assert.NotNull(catalog.NamedAcpSnapshot);
        leaf.Status = HttpStatusCode.OK;
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SessionStreamEvent += (_, item) => { if (item.Type == "status" && item.Content == "idle") reply.TrySetResult(); };
        using (SessionPersonInput.Push(owner))
            Assert.Equal(SessionInputDeliveryStatus.Accepted,
                (await host.TrySendInputAsync(session.Id, [SessionInputPart.TextPart("hello")], messageUid: "named-turn")).Status);
        await reply.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(host.GetSession(session.Id).History, item => Assert.Equal("named-turn", item.MessageUid));
        Assert.Equal("finished", host.GetSession(session.Id).History[^1].Content);
        await host.ForceKillAsync(session.Id, SessionStopReasons.MaintenanceRestart);

        launches = executionHost.Starts;
        var updated = host.Configure(launch, host.GetSettings(launch).Version, true, new() { ["deep"] = "gemini-4-carbon" });
        var restored = host.Restore(launch, updated.Version);
        Assert.Equal(Model, restored.Modes["deep"]);
        host.Configure(launch, restored.Version, true, new() { ["deep"] = "gemini-4-carbon" });
        Assert.Equal(launches, executionHost.Starts);
        leaf.Status = HttpStatusCode.ServiceUnavailable;
        Assert.Null(await host.ResumeSessionAsync(session.Id, owner));
        Assert.Equal(launches, executionHost.Starts);
        leaf.Status = HttpStatusCode.OK;
        var current = host.GetSettings(launch);
        var disabled = host.Configure(launch, current.Version, false, current.Modes);
        Assert.Null(await host.ResumeSessionAsync(session.Id, owner));
        Assert.Equal(launches, executionHost.Starts);
        host.Restore(launch, disabled.Version);
        leaf.Revision = "replacement";
        Assert.Null(await host.ResumeSessionAsync(session.Id, owner));
        var replacement = (await catalog.RefreshNamedAcpAsync(default))!.Agents[0].Launch;
        Assert.Equal("untested", host.GetSettings(replacement).State);
        Assert.Throws<InvalidOperationException>(() => host.Configure(replacement, version, false, []));
        leaf.Revision = "initial";
        Assert.Null(await host.ResumeSessionAsync(session.Id, Provenance()));
        var resumed = await host.ResumeSessionAsync(session.Id, owner);
        Assert.NotNull(resumed);
        Assert.Equal(session.JobId, resumed.JobId);
        Assert.Equal(Native, resumed.ProviderSessionId);
        Assert.Equal(Model, resumed.Model);
        Assert.Single(jobs.Created);
    }

    private static ClaimsPrincipal Login(string user, string authentication = "signed") =>
        new(new ClaimsIdentity([new Claim("sub", user)], authentication));

    private static ClaimsPrincipal Agent(string context)
    {
        var principal = Login(Owner);
        var identity = (ClaimsIdentity)principal.Identity!;
        identity.AddClaim(new Claim("token_use", "execution"));
        identity.AddClaim(new Claim("execution_identity", JsonSerializer.Serialize(new
        {
            schemaVersion = 1, executionId = Guid.NewGuid(), app = new { id = "nova", name = "Nova" },
            actor = new { kind = "agent", id = "agent", name = "Agent", entityId = "agent-id" },
            beneficiary = new { kind = "user", id = Owner }, context = new[] { new { kind = context, id = "scope" } },
        })));
        return principal;
    }

    private sealed class NamedLeaf : HttpMessageHandler
    {
        internal const string ServiceToken = "fixture-compute-service";
        internal string? Token { get; set; } = ServiceToken;
        internal int AgentRequests { get; private set; }
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        internal string Revision { get; set; } = "initial";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath != "/api/internal/compute/acp-agents")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
            AgentRequests++;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(ServiceToken, request.Headers.Authorization?.Parameter);
            var payload = new
            {
                installationId = "fixture-install", ownerId = Owner,
                agents = new[] { "fixture-one", "fixture-two", "acp-manual" }.Select(provider => new
                {
                    extensionId = provider, provider, name = provider,
                    executable = provider,
                    arguments = Array.Empty<string>(), revision = Revision,
                }),
            };
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") });
        }
    }

    private sealed class ProbePathHost : IExecutionHost
    {
        private readonly LocalExecutionHost _local = new("node_fixture");
        internal ProbePathHost(string path)
        {
            Platform = new ProbePlatform(_local.Platform, path);
            _local.StartProcess = (start, _, _) =>
            {
                Starts++;
                LastWorkingDirectory = start.WorkingDirectory;
                return System.Diagnostics.Process.Start(start);
            };
        }
        internal int Starts { get; private set; }
        internal string? LastWorkingDirectory { get; private set; }
        public string NodeId => _local.NodeId;
        public HostPath Path(string value) => _local.Path(value);
        public IHostPathRules PathRules => _local.PathRules;
        public IHostProcesses Processes => _local.Processes;
        public IHostContainment Containment => _local.Containment;
        public IHostFileSystem Files => _local.Files;
        public IHostNetwork Network => _local.Network;
        public IHostPlatform Platform { get; }
        public IHostHardware Hardware => _local.Hardware;
        public IHostQueries Queries => _local.Queries;
        public IHostRuntimes Runtimes => _local.Runtimes;
    }

    private sealed class ProbePlatform(IHostPlatform inner, string path) : IHostPlatform
    {
        public HostPlatformInfo Info => inner.Info;
        public bool IsWindows => inner.IsWindows;
        public bool IsLinux => inner.IsLinux;
        public bool CanLaunchLocalBackends => inner.CanLaunchLocalBackends;
        public string? GetEnvironmentVariable(string name) => name == "PATH" ? path : inner.GetEnvironmentVariable(name);
        public string GetFolderPath(Environment.SpecialFolder folder) => inner.GetFolderPath(folder);
        public string ComputeDataRoot => inner.ComputeDataRoot;
    }
}
