using System.IO;
using System.Security.Claims;
using RedBamboo.AppHost.Auth;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Antigravity;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

[Collection("Unified session endpoint mapping")]
public sealed partial class AntigravityProviderTests
{
    private const string Model = "gemini-4-neon";
    private const string Owner = "leaf-owner";
    private const string FakeKey = "test-only-google-key";
    private const string Native = "native-antigravity-session";

    [Fact]
    public async Task Api_profile_streams_and_checkpoints_then_resumes_the_same_native_thread()
    {
        using var fixture = new ProbeHarness("antigravity-api");
        var config = Configure(fixture, AntigravityProvider.ApiKey, Replied());
        var jobs = new JobTracker();
        var storage = Path.Combine(fixture.Root, "state");
        string id;
        Guid job;
        await using (var provider = Create(config, jobs, storage))
        {
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var streams = new List<UnifiedStreamEvent>();
            provider.SessionStreamEvent += (_, item) =>
            {
                streams.Add(item);
                if (item.Type == "status" && item.Content == "idle") reply.TrySetResult();
            };
            var started = await Start(provider, fixture.Root, Provenance(), instructions: "Native instructions for this test.");
            Assert.NotNull(started);
            Assert.Equal(Native, started.ProviderSessionId);
            id = started.Id;
            job = started.JobId!.Value;
            Assert.Equal(Model, started.Model);
            Assert.Equal("high", started.Effort);
            Assert.Contains(provider.GetAvailableModels(), item => item.Id == "gemini-4-carbon");

            Assert.Equal(SessionInputDeliveryStatus.Accepted,
                (await provider.TrySendInputAsync(id, [SessionInputPart.TextPart("wire prompt")], null, "turn-1", "display prompt")).Status);
            await reply.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(SessionInputDeliveryStatus.Accepted,
                (await provider.TrySendInputAsync(id, [SessionInputPart.TextPart("wire prompt")], null, "turn-1")).Status);
            var history = provider.GetSession(id).History;
            Assert.Equal(new[] { "text", "thinking", "tool_use", "tool_result", "text" }, history.Select(item => item.EventType));
            Assert.All(history, item => Assert.Equal("turn-1", item.MessageUid));
            Assert.Equal("display prompt", history[0].Content);
            Assert.Equal("finished", history[^1].Content);
            Assert.Equal("tool-1", history[2].MessageId);
            Assert.Equal("tool-1", history[3].MessageId);
            Assert.Contains(streams, item => item.IsPartial && item.MessageId == history[^1].MessageId);
            await provider.ForceKillAsync(id, SessionStopReasons.MaintenanceRestart);
            Assert.Equal(SessionStopReasons.MaintenanceRestart, provider.GetSessionInfo(id)!.StopReason);
            Assert.Null(jobs.Completed);
        }

        await using var reopened = Create(config, jobs, storage);
        var resumed = await reopened.ResumeSessionAsync(id, Provenance());
        Assert.NotNull(resumed);
        Assert.Equal(job, resumed.JobId);
        Assert.Equal(Native, resumed.ProviderSessionId);
        Assert.Equal(5, reopened.GetSession(id).History.Count);
        Assert.Single(jobs.Created);
        await reopened.StopSessionAsync(id);
        Assert.Equal(job, jobs.Completed);
        Assert.Null(await reopened.ResumeSessionAsync(id, Provenance()));
    }

    [Fact]
    public async Task Personal_profile_requires_a_direct_owner_at_start_and_every_turn()
    {
        using var fixture = new ProbeHarness("antigravity-personal");
        var jobs = new JobTracker();
        await using var provider = Create(Configure(fixture, AntigravityProvider.Personal, Replied()), jobs,
            Path.Combine(fixture.Root, "state"));
        Assert.Null(await Start(provider, fixture.Root, Provenance()));
        Assert.Equal("person_required", provider.LastStartErrorCode);
        var direct = SessionPersonInput.Stamp(Provenance(), true);
        var ready = await Start(provider, fixture.Root, direct);
        Assert.NotNull(ready);
        Assert.False(provider.AllowsInput(ready.Id, direct with { Cause = JobCauses.Agent }));
        Assert.False(provider.AllowsInput(ready.Id, SessionPersonInput.Stamp(direct, false)));
        Assert.False(provider.AllowsInput(ready.Id, direct with { OnBehalfOf = new JobBeneficiary("user", "someone-else") }));
        Assert.Equal(SessionInputDeliveryStatus.Rejected,
            (await provider.TrySendInputAsync(ready.Id, [SessionInputPart.TextPart("automation")], messageUid: "denied")).Status);
        Assert.Empty(provider.GetSession(ready.Id).History);
        using (SessionPersonInput.Push(direct))
            Assert.Equal(SessionInputDeliveryStatus.Accepted,
                (await provider.TrySendInputAsync(ready.Id, [SessionInputPart.TextPart("hello")], messageUid: "direct")).Status);
    }

    [Fact]
    public async Task Invalid_vault_origin_cannot_launch_or_fall_back_to_a_personal_account()
    {
        using var fixture = new ProbeHarness("antigravity-invalid-origin");
        var config = Configure(fixture, AntigravityProvider.ApiKey, Replied());
        config.KeyBinding = new ProviderKeyBinding(FakeKey, "https://example.com:443");
        await using var provider = Create(config, new JobTracker(), Path.Combine(fixture.Root, "state"));
        Assert.Null(await Start(provider, fixture.Root, Provenance()));
        Assert.Equal("antigravity_auth_required", provider.LastStartErrorCode);
    }

    [Fact]
    public async Task Concurrent_turn_is_busy_and_restart_retains_its_first_input()
    {
        using var fixture = new ProbeHarness("antigravity-busy");
        var script = Replied();
        script["rpc"]!["silent"] = new JsonArray("session/prompt");
        var jobs = new JobTracker();
        var config = Configure(fixture, AntigravityProvider.ApiKey, script);
        var storage = Path.Combine(fixture.Root, "state");
        await using var provider = Create(config, jobs, storage);
        var ready = await Start(provider, fixture.Root, Provenance());
        Assert.NotNull(ready);
        var input = new[] { SessionInputPart.TextPart("first") };
        Assert.Equal(SessionInputDeliveryStatus.Accepted, (await provider.TrySendInputAsync(ready.Id, input, messageUid: "accepted")).Status);
        Assert.Equal(SessionInputDeliveryStatus.Busy, (await provider.TrySendInputAsync(ready.Id, input, messageUid: "new")).Status);
        Assert.Equal(InterruptResult.Interrupted, provider.InterruptSession(ready.Id));
        await provider.ForceKillAsync(ready.Id, SessionStopReasons.MaintenanceRestart);
        var history = provider.GetSession(ready.Id).History;
        Assert.Equal(new[] { "text", "error" }, history.Select(item => item.EventType));
        Assert.All(history, item => Assert.Equal("accepted", item.MessageUid));
    }

    public static IEnumerable<object[]> CredentialCases()
    {
        foreach (var direct in new[] { false, true })
        foreach (var unattended in new[] { false, true })
        foreach (var instructions in new[] { false, true })
        foreach (var key in new[] { false, true })
        foreach (var google in new[] { false, true })
            yield return [direct, unattended, instructions, key, google];
    }

    [Theory]
    [MemberData(nameof(CredentialCases))]
    public async Task Automatic_routing_uses_only_the_credential_allowed_for_the_admission(
        bool direct, bool unattended, bool instructions, bool key, bool google)
    {
        using var fixture = new ProbeHarness("antigravity-routing");
        var config = Configure(fixture, AntigravityProvider.ApiKey, Replied());
        config.Extra!["credential_routing"] = "unified";
        if (!key) config.KeyBinding = null;
        var storage = Path.Combine(fixture.Root, "state");
        var bearer = SessionPersonInput.Stamp(Provenance(), true);

        if (google)
        {
            config.Extra["connection"] = AntigravityProvider.Personal;
            await using var signIn = Create(config, new JobTracker(), storage);
            var initial = await Start(signIn, fixture.Root, bearer);
            Assert.NotNull(initial);
            await signIn.StopSessionAsync(initial.Id);
            config.Extra.Remove("connection");
        }

        await using var provider = Create(config, new JobTracker(), storage);
        using var access = SessionAccessScope.Push(new SessionAccessState(SessionAccessLevels.Ask, Unattended: unattended));
        var provenance = direct ? bearer : bearer with { Cause = JobCauses.Agent, Actor = new JobActor("agent", "Fixture Agent") };
        var started = await Start(provider, fixture.Root, provenance, instructions ? "Developer instructions" : null);

        var person = direct && !unattended && !instructions;
        if (!person && !key)
        {
            Assert.Null(started);
            Assert.Equal(AntigravityProvider.KeyRequired, provider.LastStartError);
            return;
        }

        Assert.NotNull(started);
        var options = await provider.GetInferenceOptionsAsync(started.Id, default);
        Assert.Equal(person && (google || !key) ? "Google sign-in" : "Gemini API key", options.CredentialLabel);
    }

    [Fact]
    public async Task Another_person_and_a_confidential_session_cannot_use_the_bound_Google_account()
    {
        using var fixture = new ProbeHarness("antigravity-owner");
        var config = Configure(fixture, AntigravityProvider.ApiKey, Replied());
        config.Extra!["credential_routing"] = "unified";
        config.Extra["connection"] = AntigravityProvider.Personal;
        await using var provider = Create(config, new JobTracker(), Path.Combine(fixture.Root, "state"));
        var direct = SessionPersonInput.Stamp(Provenance(), true);

        var personal = await Start(provider, fixture.Root, direct);
        Assert.NotNull(personal);
        var other = direct with { OnBehalfOf = new JobBeneficiary("user", "other-user") };
        var otherSession = await Start(provider, fixture.Root, other, userId: "other-user");
        var confidential = await Start(provider, fixture.Root, direct, confidential: true);

        Assert.NotNull(otherSession);
        Assert.NotNull(confidential);
        Assert.Equal("Gemini API key", (await provider.GetInferenceOptionsAsync(otherSession.Id, default)).CredentialLabel);
        Assert.Equal("Gemini API key", (await provider.GetInferenceOptionsAsync(confidential.Id, default)).CredentialLabel);
        Assert.False(provider.AllowsInput(personal.Id, other));
        Assert.False(provider.AllowsInput(personal.Id, direct with { Actor = new JobActor("agent", "Fixture Agent") }));
    }

    [Fact]
    public async Task Unified_provider_reopens_sessions_from_both_old_databases_and_keeps_their_credentials()
    {
        using var fixture = new ProbeHarness("antigravity-upgrade");
        var storage = Path.Combine(fixture.Root, "state");
        var jobs = new JobTracker();
        var direct = SessionPersonInput.Stamp(Provenance(), true);
        var oldApi = Configure(fixture, AntigravityProvider.ApiKey, Replied());
        var oldGoogle = Configure(fixture, AntigravityProvider.Personal, Replied());
        var api = await ParkSessionAsync(oldApi, Provenance());
        var google = await ParkSessionAsync(oldGoogle, direct);
        oldApi.Extra!["credential_routing"] = "unified";
        oldApi.Extra["legacy_google_owner"] = Owner;

        await using var unified = Create(oldApi, jobs, storage);
        Assert.Null(await unified.ResumeSessionAsync(google.Id, Provenance()));
        Assert.Equal("person_required", unified.LastStartErrorCode);
        foreach (var (prior, label) in new[] { (api, "Gemini API key"), (google, "Google sign-in") })
        {
            var resumed = await unified.ResumeSessionAsync(prior.Id, direct);
            Assert.NotNull(resumed);
            Assert.Equal(prior.JobId, resumed.JobId);
            Assert.Equal(prior.ProviderSessionId, resumed.ProviderSessionId);
            Assert.Equal("existing", unified.GetSession(prior.Id).History.First().MessageUid);
            Assert.Equal(label, (await unified.GetInferenceOptionsAsync(prior.Id, default)).CredentialLabel);
        }
        Assert.Equal(2, jobs.Created.Count);

        async Task<UnifiedSessionInfo> ParkSessionAsync(ProviderConfig config, JobProvenance caller)
        {
            await using var legacy = Create(config, jobs, storage);
            var session = await Start(legacy, fixture.Root, caller);
            Assert.NotNull(session);
            using (SessionPersonInput.Push(caller))
                Assert.Equal(SessionInputDeliveryStatus.Accepted,
                    (await legacy.TrySendInputAsync(session.Id, [SessionInputPart.TextPart("history")], messageUid: "existing")).Status);
            await legacy.ForceKillAsync(session.Id, SessionStopReasons.MaintenanceRestart);
            return session;
        }
    }

    [Fact]
    public async Task Prompt_usage_adds_up_per_session_survives_a_reopen_and_reaches_the_snapshot()
    {
        using var fixture = new ProbeHarness("antigravity-usage");
        var script = Replied();
        // The shape agy acp answers session/prompt with (ACP token-usage RFD): input includes cached.
        script["rpc"]!["results"]!["session/prompt"] = JsonNode.Parse("""
            { "stopReason": "end_turn", "usage": { "inputTokens": 1200, "outputTokens": 80, "totalTokens": 1280,
              "cachedReadTokens": 1000, "cachedWriteTokens": 0, "thoughtTokens": 30 } }
            """);
        var config = Configure(fixture, AntigravityProvider.ApiKey, script);
        var jobs = new JobTracker();
        var storage = Path.Combine(fixture.Root, "state");
        string id;
        await using (var provider = Create(config, jobs, storage))
        {
            var started = await Start(provider, fixture.Root, Provenance());
            Assert.NotNull(started);
            id = started.Id;
            Assert.Null(provider.GetSessionInfo(id)!.InputTokens);
            foreach (var uid in new[] { "turn-1", "turn-2" })
            {
                var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnStream(string _, UnifiedStreamEvent item)
                {
                    if (item is { Type: "status", Content: "idle" } && item.MessageUid == uid) idle.TrySetResult();
                }
                provider.SessionStreamEvent += OnStream;
                Assert.Equal(SessionInputDeliveryStatus.Accepted,
                    (await provider.TrySendInputAsync(id, [SessionInputPart.TextPart("hi")], null, uid)).Status);
                await idle.Task.WaitAsync(TimeSpan.FromSeconds(10));
                provider.SessionStreamEvent -= OnStream;
            }
            await provider.ForceKillAsync(id, SessionStopReasons.MaintenanceRestart);
        }

        await using var reopened = Create(config, jobs, storage);
        var info = reopened.GetSessionInfo(id)!;
        Assert.Equal((2400, 2000, 160), (info.InputTokens, info.CachedInputTokens, info.OutputTokens));
        var snapshot = AntigravitySessionStore.Snapshot(info);
        Assert.Equal((2400, 2000, 160), (snapshot.InputTokens, snapshot.CacheReadInputTokens, snapshot.OutputTokens));
        Assert.Equal(Model, snapshot.Model);
    }

    [Fact]
    public void A_turn_without_usage_leaves_the_totals_unknown()
    {
        var info = new UnifiedSessionInfo { Id = "s", Provider = AntigravityProvider.Id, ProjectName = "p", ProjectPath = "p" };
        AntigravityProvider.AddUsage(info, default);
        Assert.Equal((null, null, null), (info.InputTokens, info.CachedInputTokens, info.OutputTokens));
        AntigravityProvider.AddUsage(info, JsonDocument.Parse("""{ "inputTokens": 5, "outputTokens": 2, "totalTokens": 7 }""").RootElement);
        Assert.Equal((5, null, 2), (info.InputTokens, info.CachedInputTokens, info.OutputTokens));
    }

    private static ProviderConfig Configure(ProbeHarness fixture, string mode, JsonObject script) => new()
    {
        Type = AntigravityProvider.ProviderTypeName,
        RuntimeBinding = "dedicated",
        EntitySlug = mode == AntigravityProvider.Personal ? AntigravityProvider.LegacyPersonalEntity : AntigravityProvider.DefaultEntity,
        KeyBinding = mode == AntigravityProvider.ApiKey ? new ProviderKeyBinding(FakeKey, "https://generativelanguage.googleapis.com:443") : null,
        Extra = new()
        {
            ["auth_mode"] = mode,
            ["owner_user_id"] = Owner,
            ["cli_path"] = fixture.Install("agy", script),
        },
    };

    private static AntigravityProvider Create(ProviderConfig config, JobTracker jobs, string storage)
        => new(config, "ai-session", jobs, (_, _) => { }, LocalExecutionHost.Shared, storage);

    private static Task<UnifiedSessionInfo?> Start(AntigravityProvider provider, string cwd, JobProvenance provenance,
        string? instructions = null, string userId = Owner, bool confidential = false)
        => provider.StartSessionAsync(cwd, Model, userId, null, null, "high", null, null,
            null, null, null, null, provenance, null, confidential, instructions);

    private static JobProvenance Provenance()
        => JobProvenance.DirectRedCompute("POST", "/ai-session/sessions", new JobBeneficiary("user", Owner), null, null);

    [Fact]
    public async Task AcpProfile_pins_each_local_launch_and_enforces_owner_across_restart()
    {
        using var fixture = new ProbeHarness("local-acp");
        var results = Replied();
        var responses = results["rpc"]!["results"]!;
        var options = responses["session/new"]!["configOptions"]!;
        options[2] = JsonNode.Parse("""{"id":"mode","category":"mode","currentValue":"ask","options":[{"value":"ask"}]}""");
        responses["initialize"]!["authMethods"] = new JsonArray();
        responses["session/resume"] = responses["session/new"]!.DeepClone();
        var launch = new AcpLaunch(fixture.Install("vibe-acp", results), [], new() { ["VIBE_HOME"] = fixture.Root });
        var jobs = new JobTracker();
        var storage = Path.Combine(fixture.Root, "profiles");
        var extension = new ProviderConfigServiceTests.EntityHandler(
            ProviderConfigServiceTests.AcpSeed, """{"items":[]}""");
        using var providerHttp = new System.Net.Http.HttpClient(extension);
        var catalog = new Services.ProviderConfigService(
            new RedComputeConfig { RedLeafUrl = "http://fixture.invalid" }, (_, _) => { }, providerHttp);
        await catalog.RefreshAsync();
        AcpProvider CreateHost()
        {
            var host = new AcpProvider("ai-session", jobs, (_, _) => { }, LocalExecutionHost.Shared, storage);
            catalog.AttachAcp(host);
            return host;
        }
        var user = Provenance() with { Assurance = JobProvenanceAssurance.Verified };
        var draft = new AcpProfile("", "Vibe", 0, true, launch, new() { ["deep"] = Model }, [], "");
        string id;
        string slug;
        Guid job;
        await using (var host = CreateHost())
        {
            var one = await host.SaveAsync(draft, Owner, false, default);
            var two = await host.SaveAsync(draft with { Name = "Work" }, Owner, false, default);
            slug = one.Slug;
            Assert.NotEqual(slug, two.Slug);
            Assert.Equal(2, one.Models.Length);
            Assert.Empty(jobs.Created);
            using var http = new System.Net.Http.HttpClient(new QualityModeServiceTests.CatalogHandler());
            var modes = new Services.QualityModeService(new RedComputeConfig(), (_, _) => { }, catalog,
                http, Path.Combine(storage, "quality.json"), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(2));
            await modes.RefreshAsync();
            Assert.Equal("acp", catalog.Resolve(slug).Backend);
            Assert.DoesNotContain(catalog.GetAll(), p => p.Slug == "acp");
            extension.PluginTimeout = true;
            Assert.False(await catalog.CheckAcpExtensionAsync(default));
            Assert.Contains("retry", (await host.ProbeAsync(launch, default)).Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, catalog.GetAll().Count);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.CheckAcpExtensionAsync(cancelled.Token));
            }
            Assert.Null(await Open(user, "deep"));
            Assert.Equal("acp_extension_unavailable", host.LastStartErrorCode);
            Assert.Empty(jobs.Created);
            Assert.NotNull(catalog.FindAcp(slug));

            extension.PluginTimeout = false;
            extension.PluginForbidden = true;
            Assert.False(await catalog.CheckAcpExtensionAsync(default));
            Assert.Empty(catalog.GetAll());
            extension.PluginForbidden = false;
            Assert.True(await catalog.CheckAcpExtensionAsync(default));
            extension.Disabled = true;
            Assert.NotNull((await host.ProbeAsync(launch, default)).Error);
            Assert.Null(catalog.FindAcp(slug));
            Assert.Empty(catalog.GetAll());
            extension.Disabled = false;
            extension.PluginTimeout = true;
            Assert.False(await catalog.CheckAcpExtensionAsync(default));
            Assert.Empty(catalog.GetAll());
            extension.PluginTimeout = false;
            Assert.True(await catalog.CheckAcpExtensionAsync(default));
            Assert.Equal(2, catalog.GetAll().Count);
            Assert.Equal(Model, modes.Resolve("deep", slug).Model);
            Assert.Null(modes.Resolve("research", slug).Model);
            Assert.Equal(2, modes.GetAll().Count(m => m.Provider == slug || m.Provider == two.Slug));
            Assert.True(modes.TryResolveRequested("deep", slug, out var deep, out _));
            Assert.Equal(Model, deep!.Model);
            Task<UnifiedSessionInfo?> Open(JobProvenance actor, string tier) => host.StartSessionAsync(fixture.Root,
                Model, Owner, null, null, null, null, null, null, tier, slug, null, actor);
            Assert.Null(await Open(Provenance(), "deep"));
            Assert.Null(await Open(user, "research"));
            Assert.Null(await Open(user with { OnBehalfOf = new JobBeneficiary("user", "other") }, "deep"));
            var started = await Open(user, "deep");
            Assert.NotNull(started);
            id = started.Id;
            job = started.JobId!.Value;
            Assert.Equal("acp", started.Provider);
            Assert.Equal(slug, started.ProviderEntity);
            Assert.False(host.AllowsInput(id, Provenance()));
            using var scope = SessionPersonInput.Push(user);
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.SessionStreamEvent += (_, item) => { if (item.Type == "status" && item.Content == "idle") reply.TrySetResult(); };
            var input = new[] { SessionInputPart.TextPart("test") };
            await host.TrySendInputAsync(id, input, null, "one");
            await reply.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await host.TrySendInputAsync(id, input, null, "one");
            var history = host.GetSession(id).History;
            Assert.Equal(5, history.Count);
            Assert.Equal("tool-1", history[2].MessageId);
            Assert.All(history, record => Assert.Equal("one", record.MessageUid));
            var second = await host.SaveAsync(one with { Name = "New name", Enabled = false }, Owner, false, default);
            Assert.Null(await Open(user, "deep"));
            Assert.Single(catalog.GetAll());
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.SaveAsync(one, Owner, false, default));
            Assert.Equal("Vibe", (await host.SaveAsync(second, Owner, true, default)).Name);
            await host.ForceKillAsync(id, SessionStopReasons.MaintenanceRestart);
        }
        await using var restored = CreateHost();
        Assert.Equal(2, restored.Profiles.Count);
        Assert.Null(await restored.ResumeSessionAsync(id, Provenance()));
        extension.PluginTimeout = true;
        Assert.Null(await restored.ResumeSessionAsync(id, user));
        Assert.NotNull(catalog.FindAcp(slug));
        extension.PluginTimeout = false;
        extension.Disabled = true;
        Assert.Null(await restored.ResumeSessionAsync(id, user));
        extension.Disabled = false;
        Assert.Equal(job, (await restored.ResumeSessionAsync(id, user))!.JobId);
        Assert.Equal("Vibe · v1", (await restored.GetInferenceOptionsAsync(id, default)).CredentialLabel);
        Assert.Equal(5, restored.GetSession(id).History.Count);
        Assert.Single(jobs.Created);
        await restored.StopSessionAsync(id);
        Assert.Null(await restored.ResumeSessionAsync(id, user));
    }

    [Fact]
    public void AcpProfile_management_requires_a_person_even_for_an_agent_acting_for_an_admin()
    {
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var login = new ClaimsIdentity([new Claim("sub", Owner)], "test");
        ctx.User = new ClaimsPrincipal(login);
        Assert.False(Api.Endpoints.SettingsEndpoints.CanEditAcp(ctx));
        login.AddClaim(new Claim("roles", "admin"));
        Assert.True(Api.Endpoints.SettingsEndpoints.CanEditAcp(ctx));
        login.AddClaim(new Claim(ExecutionIdentityClaims.TokenUseClaim, ExecutionIdentityClaims.TokenUse));
        ctx.Items[ExecutionIdentityClaims.HttpContextItemKey] = new ExecutionIdentity(
            ExecutionIdentity.CurrentSchemaVersion, Guid.NewGuid().ToString(),
            new ExecutionAppIdentity("nova", "Nova"),
            new ExecutionActorIdentity("agent", "nova", "Nova", "agent-test"),
            new ExecutionBeneficiaryIdentity("user", Owner), []);
        Assert.False(Api.Endpoints.SettingsEndpoints.CanEditAcp(ctx));
    }

    [Fact]
    public async Task AcpProfile_retries_startup_and_only_marks_explicit_sign_in_failures()
    {
        using var fixture = new ProbeHarness("acp-retry");
        var script = Replied();
        var launch = new AcpLaunch(fixture.Install("retry", script), [], []);
        var jobs = new JobTracker();
        await using var host = new AcpProvider("ai-session", jobs, (_, _) => { }, LocalExecutionHost.Shared, fixture.Root)
            { CanLaunchAsync = _ => Task.FromResult(true) };
        var profile = await host.SaveAsync(new AcpProfile("", "Vibe", 0, true, launch,
            new() { ["deep"] = Model }, [], ""), Owner, false, default);
        var actor = Provenance() with { Assurance = JobProvenanceAssurance.Verified, Actor = new JobActor("agent", "Test Agent") };
        Task<UnifiedSessionInfo?> Open() => host.StartSessionAsync(fixture.Root, Model, Owner, null, null,
            null, null, null, null, "deep", profile.Slug, null, actor);
        var path = Path.Combine(fixture.CliDirectory, "retry.probe.json");
        void Fail(int code)
        {
            var failed = Replied();
            failed["rpc"]!["beforeResults"]!["initialize"] = new JsonArray(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1,
                ["error"] = new JsonObject { ["code"] = code, ["message"] = "private details" }
            });
            File.WriteAllText(path, failed.ToJsonString());
        }
        Assert.Null(await host.StartSessionAsync(fixture.Root, Model, Owner, null, null,
            null, null, null, null, "deep", profile.Slug, null, actor, confidential: true));
        Fail(-32603);
        Assert.Null(await Open());
        Assert.Null(Assert.Single(host.Profiles).ConnectionError);
        Assert.DoesNotContain("private details", host.LastStartError);
        Fail(-32000);
        Assert.Null(await Open());
        Assert.Contains("Sign in", Assert.Single(host.Profiles).ConnectionError);
        Assert.Empty(jobs.Created);
        File.WriteAllText(path, script.ToJsonString());
        var started = await Open();
        Assert.NotNull(started);
        Assert.Null(Assert.Single(host.Profiles).ConnectionError);
        Assert.Single(jobs.Created);
        await host.StopSessionAsync(started.Id);
    }

    [Fact]
    public async Task AcpProfile_probe_does_not_block_open_or_replace_its_error()
    {
        using var fixture = new ProbeHarness("acp-concurrent");
        var launch = new AcpLaunch(fixture.Install("test", Replied()), [], []);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        await using var host = new AcpProvider("ai-session", new JobTracker(), (_, _) => { }, LocalExecutionHost.Shared, fixture.Root)
            { CanLaunchAsync = _ => ++checks == 2 ? gate.Task : Task.FromResult(true) };
        var profile = await host.SaveAsync(new AcpProfile("", "Work", 0, true, launch,
            new() { ["deep"] = Model }, [], ""), Owner, false, default);
        var pending = host.ProbeAsync(launch, default);
        try
        {
            Assert.False(pending.IsCompleted);
            var actor = Provenance() with { Assurance = JobProvenanceAssurance.Verified };
            var started = await host.StartSessionAsync(fixture.Root, Model, Owner, null, null, null, null, null,
                null, "deep", profile.Slug, null, actor).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(started);
            await host.StopSessionAsync(started.Id);
        }
        finally { gate.TrySetResult(false); }
        Assert.NotNull((await pending).Error);
        Assert.Null(host.LastStartError);
    }

    [Fact]
    public async Task AcpProfile_rejects_unsafe_launch_and_unsupported_agent_before_job_creation()
    {
        using var fixture = new ProbeHarness("acp-invalid");
        var jobs = new JobTracker();
        await using var host = new AcpProvider("ai-session", jobs, (_, _) => { }, LocalExecutionHost.Shared, fixture.Root)
            { CanLaunchAsync = _ => Task.FromResult(true) };
        var script = Replied();
        script["rpc"]!["results"]!["initialize"]!["agentCapabilities"] = new JsonObject();
        var launch = new AcpLaunch(fixture.Install("vibe-acp", script), [], []);
        foreach (var arg in new[] { "--api-key", "--token", "--api-token", "--max-tokens=secret", "--max-tokens" })
            await Assert.ThrowsAsync<ArgumentException>(() => host.ProbeAsync(launch with { Arguments = [arg] }, default));
        foreach (string[] args in new string[][] { ["--max-tokens", "100"], ["--max-tokens=100"] })
            Assert.NotNull((await host.ProbeAsync(launch with { Arguments = args }, default)).Error);
        await Assert.ThrowsAsync<ArgumentException>(() => host.ProbeAsync(launch with { Environment = new() { ["PATH"] = fixture.Root } }, default));
        Assert.NotNull((await host.ProbeAsync(launch, default)).Error);
        Assert.Empty(host.Profiles);
        Assert.Empty(jobs.Created);
        Assert.False(Api.Endpoints.SettingsEndpoints.CanEditAcp(new Microsoft.AspNetCore.Http.DefaultHttpContext()));
    }

    [Fact]
    public async Task AcpProfile_confirms_model_alias_before_prompt_and_ignores_load_replay()
    {
        using var fixture = new ProbeHarness("local-acp-load");
        var script = Replied();
        var rpc = script["rpc"]!;
        var results = rpc["results"]!;
        var opened = results["session/new"]!;
        results["initialize"]!["agentCapabilities"] = JsonNode.Parse("""{"loadSession":true}""");
        results["session/load"] = opened.DeepClone();
        rpc["beforeResults"]!["session/load"] = rpc["beforeResults"]!["session/prompt"]!.DeepClone();
        var model = opened["configOptions"]![0]!.DeepClone();
        model["currentValue"] = "gemini-4-carbon";
        results["session/set_config_option"] = new JsonObject { ["configOptions"] = new JsonArray(model) };
        var command = fixture.Install("acp-test", script);
        var jobs = new JobTracker();
        await using var host = new AcpProvider("ai-session", jobs, (_, _) => { }, LocalExecutionHost.Shared, fixture.Root)
            { CanLaunchAsync = _ => Task.FromResult(true) };
        var profile = await host.SaveAsync(new AcpProfile("", "Local", 0, true, new(command, [], []),
            new() { ["deep"] = "gemini-4-carbon" }, [], ""), Owner, false, default);
        var user = Provenance() with { Assurance = JobProvenanceAssurance.Verified };
        var started = await host.StartSessionAsync(fixture.Root, "gemini-4-carbon", Owner, null, null, null, null, null,
            null, "deep", profile.Slug, null, user);
        Assert.NotNull(started);
        Assert.Equal("gemini-4-carbon", started.Model);
        await host.ForceKillAsync(started.Id, SessionStopReasons.MaintenanceRestart);
        var resumed = await host.ResumeSessionAsync(started.Id, user);
        Assert.NotNull(resumed);
        Assert.Equal(started.JobId, resumed.JobId);
        Assert.Empty(host.GetSession(started.Id).History);
        Assert.Single(jobs.Created);
    }

    private static JsonObject Replied() => JsonNode.Parse("""
        {
          "hold": false,
          "rpc": {
            "results": {
              "initialize": {
                "protocolVersion": 1,
                "agentCapabilities": {
                  "sessionCapabilities": { "resume": {} },
                  "_meta": { "antigravity": { "systemPrompt": { "append": true } } }
                },
                "authMethods": [{ "id": "oauth-personal" }, { "id": "gemini-api-key" }, { "id": "agent-platform" }]
              },
              "authenticate": {},
              "session/new": {
                "sessionId": "native-antigravity-session",
                "configOptions": [
                  { "id": "model", "category": "model", "currentValue": "gemini-4-neon", "options": [
                    { "value": "gemini-4-neon", "name": "Gemini 4 Neon" },
                    { "value": "gemini-4-carbon", "name": "Gemini 4 Carbon" }
                  ]},
                  { "id": "thought_level", "category": "thought_level", "currentValue": "high", "options": [{ "value": "high" }] },
                  { "id": "mode", "category": "mode", "currentValue": "default", "options": [{ "value": "default" }] }
                ]
              },
              "session/prompt": { "stopReason": "end_turn" }
            },
            "beforeResults": {
              "session/prompt": [
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "agent_thought_chunk", "content": { "type": "text", "text": "thinking" } } } },
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "tool_call", "toolCallId": "tool-1", "title": "Read", "rawInput": { "path": "app.cs" } } } },
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "tool_call_update", "toolCallId": "tool-1", "status": "completed", "rawOutput": "tool text" } } },
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "agent_message_chunk", "content": { "type": "text", "text": "fin" } } } },
                { "jsonrpc": "2.0", "method": "session/update", "params": { "sessionId": "native-antigravity-session", "update": { "sessionUpdate": "agent_message_chunk", "content": { "type": "text", "text": "ished" } } } }
              ]
            }
          }
        }
        """)!.AsObject().WithResume();

    private sealed class JobTracker : IJobTracker
    {
        internal List<JobRecord> Created { get; } = [];
        internal Guid? Completed { get; private set; }
        public JobRecord CreateJob(JobSubmission submission)
        {
            var job = new JobRecord { Id = Guid.NewGuid(), CapabilitySlug = submission.CapabilitySlug, ProviderName = submission.ProviderName, InputJson = submission.InputJson };
            Created.Add(job);
            return job;
        }

        public void MarkRunning(Guid jobId) { }
        public JobRecord? GetJob(Guid jobId) => Created.FirstOrDefault(job => job.Id == jobId);
        public void MarkCompleted(Guid jobId, string? outputLocation = null, long? outputSizeBytes = null,
            string? contentType = null, string? resultJson = null, double? costUsd = null) => Completed = jobId;
        public void MarkFailed(Guid jobId, string errorMessage, string? errorDetails = null, string? resultJson = null) { }
        public void MarkCancelled(Guid jobId) { }
        public void UpdateName(Guid jobId, string name) { }
    }
}

internal static class AntigravityFixtureExtensions
{
    internal static JsonObject WithResume(this JsonObject script)
    {
        var results = script["rpc"]!["results"]!;
        results["session/resume"] = results["session/new"]!.DeepClone();
        return script;
    }
}
