using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RedBamboo.AppHost.Auth;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Data;
using RedCompute.App.Services.Jobs;
using RedCompute.Core.Jobs;
using RedCompute.Core.Storage;
using Xunit;

namespace RedCompute.App.Tests;

public sealed partial class JobApiContractTests
{
    private const string OriginalInput = "{ \"letter\": \"é\", \"letter\": \"\\u00e9\", \"value\": 1e+02\r\n}";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData(" { \"message\": \"🪴\", \"octets\": \"\\u0061\" }\r\n")]
    public async Task Job_detail_and_restored_snapshot_preserve_the_exact_mirror_bodies(string? resultJson)
    {
        using var agent = CreateClient(_app, AgentToken("user-1", "agent-1"));
        var id = await AdmitBodyJobAsync(agent, confidential: true);
        var path = ExactDetailPath(id);
        var queued = await agent.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("Queued", queued.GetProperty("status").GetString());
        AssertBodies(queued, OriginalInput, null);

        using var claim = await agent.PostAsJsonAsync($"/jobs/{id}/claim", new { workerId = "synthetic-worker" });
        claim.EnsureSuccessStatusCode();
        var lease = (await claim.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("leaseToken").GetString();
        agent.DefaultRequestHeaders.Add("X-Job-Lease", lease);
        using var retry = await agent.PostAsJsonAsync($"/jobs/{id}/retry", new { retryNumber = 1, delaySeconds = 0 });
        retry.EnsureSuccessStatusCode();
        var running = await agent.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("Running", running.GetProperty("status").GetString());
        AssertBodies(running, OriginalInput, null);

        var waiting = agent.GetFromJsonAsync<JsonElement>(path + "&waitSeconds=10");
        Assert.True(SpinWait.SpinUntil(() => _jobs.ActiveTerminalWaiterCount == 1, TimeSpan.FromSeconds(5)));
        using var completed = await agent.PostAsJsonAsync($"/jobs/{id}/complete", new { resultJson });
        completed.EnsureSuccessStatusCode();
        var finished = await waiting;
        Assert.Equal("Completed", finished.GetProperty("status").GetString());
        AssertBodies(finished, OriginalInput, resultJson);
        Assert.Equal(queued.GetProperty("creationProvenance").GetRawText(),
            finished.GetProperty("creationProvenance").GetRawText());

        var originalProjection = ReadLatestProjection(_storage, id);
        Assert.Equal(OriginalInput, originalProjection.GetProperty("inputJson").GetString());
        if (resultJson is null)
            Assert.False(originalProjection.TryGetProperty("resultJson", out _));
        else
            Assert.Equal(resultJson, originalProjection.GetProperty("resultJson").GetString());

        using var kernel = CreateClient(_app, KernelToken());
        using var backup = await kernel.PostAsync(BackupEndpoints.JobDatabasePath, null);
        backup.EnsureSuccessStatusCode();
        var receipt = await backup.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", receipt.GetProperty("quickCheck").GetString());
        var restoredRoot = Directory.CreateDirectory(Path.Combine(_directory, "restored")).FullName;
        var restored = new ComputeStorage(restoredRoot, Path.Combine(restoredRoot, "suite"), isRelocated: true);
        File.Copy(receipt.GetProperty("path").GetString()!, restored.Database);
        Assert.Equal(receipt.GetProperty("sha256").GetString(),
            Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(restored.Database))));

        var restoredJobs = new JobTrackingService(() => new RedComputeDbContext(restored.Database));
        var (restoredApp, _) = await StartApiAsync(restoredJobs, restored);
        await using var restoredHost = restoredApp;
        using var restoredAgent = CreateClient(restoredApp, AgentToken("user-1", "agent-1"));
        using var restoredOutsider = CreateClient(restoredApp, HumanToken("user-2"));
        var recovered = await restoredAgent.GetFromJsonAsync<JsonElement>(path);
        AssertBodies(recovered, OriginalInput, resultJson);
        Assert.Equal(finished.GetProperty("bodyDigests").GetRawText(), recovered.GetProperty("bodyDigests").GetRawText());
        Assert.Equal(originalProjection.GetRawText(), ReadLatestProjection(restored, id).GetRawText());
        using var denied = await restoredOutsider.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_detail_enforces_beneficiary_and_confidential_actor_access(bool confidential)
    {
        using var ownerAgent = CreateClient(_app, AgentToken("user-1", "agent-1"));
        var id = await AdmitBodyJobAsync(ownerAgent, confidential);
        const string result = """{"streamOutput":"{\"type\":\"text\",\"text\":\"synthetic\"}"}""";
        _jobs.MarkCompleted(id, resultJson: result);

        var path = ExactDetailPath(id);
        var detail = await ownerAgent.GetFromJsonAsync<JsonElement>(path);
        AssertBodies(detail, OriginalInput, result);
        AssertBodies(await _client.GetFromJsonAsync<JsonElement>(path), OriginalInput, result);
        using var sameUserOtherAgent = CreateClient(_app, AgentToken("user-1", "agent-2"));
        using var otherAgent = await sameUserOtherAgent.GetAsync(path);
        Assert.Equal(confidential ? HttpStatusCode.NotFound : HttpStatusCode.OK, otherAgent.StatusCode);

        using var matchingAgentForOtherUser = CreateClient(_app, AgentToken("user-2", "agent-1"));
        using var wrongUser = await matchingAgentForOtherUser.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, wrongUser.StatusCode);

        using var local = CreateClient(_app);
        using var anonymous = await local.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, anonymous.StatusCode);

        using var outsider = CreateClient(_app, HumanToken("user-2"));
        outsider.DefaultRequestHeaders.Add("X-User-Id", "user-1");
        using var missing = await outsider.GetAsync(ExactDetailPath(Guid.NewGuid()));
        var missingBody = await missing.Content.ReadAsStringAsync();
        using var denied = await outsider.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(missingBody, await denied.Content.ReadAsStringAsync());
        Assert.True(denied.Headers.CacheControl?.NoStore);

        // The normal detail, progress and event routes keep their existing sharing policy.
        var legacyStatus = confidential ? HttpStatusCode.NotFound : HttpStatusCode.OK;
        using var legacyDetail = await outsider.GetAsync($"/jobs/{id}");
        using var legacyProgress = await outsider.GetAsync($"/image-gen/jobs/{id}/progress");
        using var legacyEvents = await outsider.GetAsync($"/jobs/{id}/events");
        Assert.Equal(legacyStatus, legacyDetail.StatusCode);
        Assert.Equal(legacyStatus, legacyProgress.StatusCode);
        Assert.Equal(legacyStatus, legacyEvents.StatusCode);
        if (!confidential)
        {
            var normalDetail = await legacyDetail.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(result, normalDetail.GetProperty("resultJson").GetString());
            Assert.False(normalDetail.TryGetProperty("bodyDigests", out _));
            var normalEvents = await legacyEvents.Content.ReadFromJsonAsync<JsonElement>();
            var evt = Assert.Single(normalEvents.GetProperty("events").EnumerateArray());
            Assert.Equal("text", evt.GetProperty("eventType").GetString());
            Assert.Equal("synthetic", evt.GetProperty("content").GetString());
        }
        using var output = await ownerAgent.GetAsync($"/image-gen/jobs/{id}/output");
        Assert.Equal(result, await output.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_detail_applies_existing_signed_service_browser_and_delegation_authority(bool confidential)
    {
        using var agent = CreateClient(_app, AgentToken("user-1", "agent-1"));
        var id = await AdmitBodyJobAsync(agent, confidential);
        var path = ExactDetailPath(id);
        using var kernel = CreateClient(_app, KernelToken());
        AssertBodies(await kernel.GetFromJsonAsync<JsonElement>(path), OriginalInput, null);
        using var ownerApp = CreateClient(_app, BrowserToken("synthetic"));
        AssertBodies(await ownerApp.GetFromJsonAsync<JsonElement>(path), OriginalInput, null);
        using var otherApp = CreateClient(_app, BrowserToken("other-app"));
        using var otherAppResponse = await otherApp.GetAsync(path);
        Assert.Equal(confidential ? HttpStatusCode.NotFound : HttpStatusCode.OK, otherAppResponse.StatusCode);

        using var delegateService = CreateClient(_app, _jwt.GenerateServiceAccessToken("redleaf", computeDelegateUser: true));
        delegateService.DefaultRequestHeaders.Add("X-User-Id", "user-1");
        using var delegated = await delegateService.GetAsync(path);
        Assert.Equal(confidential ? HttpStatusCode.NotFound : HttpStatusCode.OK, delegated.StatusCode);
        delegateService.DefaultRequestHeaders.Remove("X-User-Id");
        delegateService.DefaultRequestHeaders.Add("X-User-Id", "user-2");
        using var wrongDelegation = await delegateService.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, wrongDelegation.StatusCode);

        using var otherService = CreateClient(_app, _jwt.GenerateServiceAccessToken("other", computeDelegateUser: true));
        otherService.DefaultRequestHeaders.Add("X-User-Id", "user-1");
        using var spoofed = await otherService.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, spoofed.StatusCode);
        using var legacy = await otherService.GetAsync($"/jobs/{id}");
        Assert.Equal(confidential ? HttpStatusCode.NotFound : HttpStatusCode.OK, legacy.StatusCode);
    }

    [Fact]
    public async Task Long_poll_rechecks_body_access_after_confidentiality_changes()
    {
        using var ownerAgent = CreateClient(_app, AgentToken("user-1", "agent-1"));
        var id = await AdmitBodyJobAsync(ownerAgent, confidential: false);
        using var otherAgent = CreateClient(_app, AgentToken("user-1", "agent-2"));
        var waiting = otherAgent.GetAsync(ExactDetailPath(id) + "&waitSeconds=10");
        Assert.True(SpinWait.SpinUntil(() => _jobs.ActiveTerminalWaiterCount == 1, TimeSpan.FromSeconds(5)));
        _jobs.SetConfidential(id);
        _jobs.MarkCompleted(id, resultJson: "synthetic");
        using var denied = await waiting;
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [Fact]
    public async Task Detail_handles_legacy_empty_input_and_a_source_removed_by_retention()
    {
        var legacy = new JobRecord
        {
            CapabilitySlug = "image-gen",
            ProviderName = "synthetic",
            UserId = "user-1",
            QueuedAt = DateTimeOffset.UtcNow.AddDays(-60),
            Status = JobStatus.Completed,
            InputJson = "",
            ResultJson = "",
        };
        using (var db = new RedComputeDbContext(_storage.Database))
        {
            db.Jobs.Add(legacy);
            db.SaveChanges();
        }

        var path = ExactDetailPath(legacy.Id);
        AssertBodies(await _client.GetFromJsonAsync<JsonElement>(path), "", "");
        _jobs.CleanupOldJobs(30);
        using var expired = await _client.GetAsync(path);
        using var missing = await _client.GetAsync(ExactDetailPath(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await expired.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Ownerless_legacy_detail_remains_readable_and_only_the_kernel_gets_digests()
    {
        var legacy = _jobs.CreateJob(new JobSubmission("image-gen", "synthetic", "", Provenance() with
        {
            OnBehalfOf = new JobBeneficiary("system", Reason: "Synthetic legacy job"),
        }));
        var path = $"/jobs/{legacy.Id}";
        using var local = CreateClient(_app);
        foreach (var reader in new[] { local, _client })
        {
            var detail = await reader.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal("", detail.GetProperty("input").GetString());
            Assert.False(detail.TryGetProperty("bodyDigests", out _));
            using var denied = await reader.GetAsync(ExactDetailPath(legacy.Id));
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        using var kernel = CreateClient(_app, KernelToken());
        AssertBodies(await kernel.GetFromJsonAsync<JsonElement>(ExactDetailPath(legacy.Id)), "", null);
    }

    private async Task<Guid> AdmitBodyJobAsync(HttpClient actor, bool confidential)
    {
        using var request = new StringContent($$"""
            { "capability": "image-gen", "input": {{OriginalInput}}, "confidential": {{(confidential ? "true" : "false")}} }
            """, Encoding.UTF8, "application/json");
        using var response = await actor.PostAsync("/jobs/external", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid();
    }

    private string AgentToken(string userId, string agentId)
    {
        var identity = new ExecutionIdentity(ExecutionIdentity.CurrentSchemaVersion,
            Guid.NewGuid().ToString(), new ExecutionAppIdentity("synthetic", "Synthetic"),
            new ExecutionActorIdentity("agent", agentId, "Synthetic agent", EntityId: agentId),
            new ExecutionBeneficiaryIdentity("user", userId, "Synthetic user"), []);
        return new ExecutionTokenIssuer(_jwt, _jwtOptions).Issue(identity,
            new ExecutionPrincipal(userId, "synthetic@example.test", "Synthetic user", ["admin"])).AccessToken;
    }

    private string BrowserToken(string appId)
    {
        var identity = new ExecutionIdentity(ExecutionIdentity.CurrentSchemaVersion,
            Guid.NewGuid().ToString(), new ExecutionAppIdentity(appId, "Synthetic"),
            new ExecutionActorIdentity("app", appId, "Synthetic"),
            new ExecutionBeneficiaryIdentity("user", "user-1", "Synthetic user"),
            [new ExecutionContextReference("browser", Route: "/synthetic")]);
        return new ExecutionTokenIssuer(_jwt, _jwtOptions).Issue(identity,
            new ExecutionPrincipal("user-1", "synthetic@example.test", "Synthetic user", ["admin"])).AccessToken;
    }

    private static string ExactDetailPath(Guid id) => $"/jobs/{id}?includeBodyDigests=true";

    private static void AssertBodies(JsonElement detail, string input, string? result)
    {
        Assert.Equal(Encoding.UTF8.GetBytes(input), Encoding.UTF8.GetBytes(detail.GetProperty("input").GetString()!));
        var storedResult = detail.GetProperty("resultJson");
        var digests = detail.GetProperty("bodyDigests");
        Assert.Equal(Sha256(input), digests.GetProperty("inputSha256").GetString());
        if (result is null)
        {
            Assert.Equal(JsonValueKind.Null, storedResult.ValueKind);
            Assert.Equal(JsonValueKind.Null, digests.GetProperty("resultSha256").ValueKind);
        }
        else
        {
            Assert.Equal(Encoding.UTF8.GetBytes(result), Encoding.UTF8.GetBytes(storedResult.GetString()!));
            Assert.Equal(Sha256(result), digests.GetProperty("resultSha256").GetString());
        }
    }

    private static string Sha256(string body)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    private static JsonElement ReadLatestProjection(ComputeStorage storage, Guid id)
    {
        using var db = new RedComputeDbContext(storage.Database);
        var payload = db.JobOutbox.AsNoTracking()
            .Where(row => row.JobId == id && row.Kind == JobOutboxKind.JobProjection)
            .OrderByDescending(row => row.Id).Select(row => row.PayloadJson).First();
        return JsonSerializer.Deserialize<JsonElement>(payload);
    }
}
