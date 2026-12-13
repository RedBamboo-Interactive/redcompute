using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.Discovery;
using RedBamboo.AppHost.Extensions;
using RedBamboo.AppHost.Streams;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Data;
using RedCompute.App.Services;
using RedCompute.App.Services.Jobs;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Plugin.Suno;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class MusicSourceAudioAdmissionTests : IAsyncLifetime
{
    private const string User = "synthetic-music-owner";
    private const string OtherUser = "synthetic-other-user";
    private const string ProviderToken = "test-provider-key-never-leaf";
    private const string AssetId = "f05ee7ba-aab3-4572-b940-c7549712c815.wav";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"music-source-{Guid.NewGuid():N}");
    private readonly byte[] _audio = MakeAudio();
    private readonly JwtOptions _options = new() { SigningKey = "synthetic-music-test-signing-key-from-test-code-only" };
    private WebApplication _app = null!;
    private WebApplication _leaf = null!;
    private HttpClient _client = null!;
    private HttpClient _assetHttp = null!;
    private HttpClient _providerHttp = null!;
    private HttpClient _outputHttp = null!;
    private SunoProvider _provider = null!;
    private JobTrackingService _jobs = null!;
    private string _bearer = null!;
    private string _otherBearer = null!;
    private string _assetOwner = User;
    private string _storageKind = "regular";
    private string _recordContentType = "audio/wav";
    private long? _recordSize;
    private byte[]? _storedBytes;
    private HttpStatusCode _recordStatus = HttpStatusCode.OK;
    private bool _failUpload;
    private bool _failProvider;
    private int _uploads;
    private int _jobsBeforeUpload;
    private int _recordReads;
    private int _byteReads;
    private int _providerCalls;
    private readonly List<byte[]> _providerUploads = [];
    private readonly List<string> _projections = [];
    private string Hash => Convert.ToHexStringLower(SHA256.HashData(_audio));

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        using (var db = OpenDb()) db.Database.EnsureCreated();
        _jobs = new JobTrackingService(OpenDb);
        var jwt = new JwtService(_options);
        _bearer = ExecutionBearer(jwt, User);
        _otherBearer = ExecutionBearer(jwt, OtherUser, ["admin"]);

        var leafBuilder = CreateBuilder();
        _leaf = leafBuilder.Build();
        _leaf.MapPost("/api/assets/upload", async (HttpContext context) =>
        {
            Interlocked.Increment(ref _uploads);
            AssertCaller(context, jwt);
            Assert.Equal(_jobsBeforeUpload, OpenDbAndReadJobs().Length);
            if (_failUpload) return Results.StatusCode(503);
            var form = await context.Request.ReadFormAsync();
            var file = Assert.Single(form.Files);
            Assert.Equal("music-source.wav", file.FileName);
            await using var bytes = new MemoryStream();
            await file.CopyToAsync(bytes);
            Assert.Equal(_audio, bytes.ToArray());
            return Results.Json(Record());
        });
        _leaf.MapGet($"/api/assets/{AssetId}/record", (HttpContext context) =>
        {
            Interlocked.Increment(ref _recordReads);
            AssertCaller(context, jwt);
            return _recordStatus == HttpStatusCode.OK ? Results.Json(Record()) : Results.StatusCode((int)_recordStatus);
        });
        _leaf.MapGet($"/api/assets/{AssetId}", (HttpContext context) =>
        {
            Interlocked.Increment(ref _byteReads);
            AssertCaller(context, jwt);
            return Results.Bytes(_storedBytes ?? _audio, "audio/wav");
        });
        _leaf.MapGet("/api/entity-types/{slug}", (string slug) => Results.Ok(new { }));
        _leaf.MapGet("/api/entities/{slug}", (string slug) => Results.Ok(new { id = Guid.NewGuid() }));
        _leaf.MapPut("/api/entities/by-slug/{slug}", (string slug, JsonElement body) =>
        {
            Assert.StartsWith("compute-job-", slug);
            _projections.Add(body.GetProperty("data").GetProperty("inputJson").GetString()!);
            return Results.Ok(new { id = Guid.NewGuid() });
        });
        _leaf.MapPost("/api/streams/{stream}/records", (string stream) => Results.Ok(new { }));
        await _leaf.StartAsync();

        _assetHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        _providerHttp = new HttpClient(new Handler(ProviderResponseAsync));
        _outputHttp = new HttpClient(new Handler(request =>
        {
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } },
            });
        }));
        await StartComputeAsync();
    }

    private async Task StartComputeAsync()
    {
        var config = new ProviderConfig { Type = "Suno", ApiKey = ProviderToken, KeyBinding = new(ProviderToken, "https://api.sunoapi.org:443") };
        _provider = new SunoProvider(config, "music-gen", _ => { }, _providerHttp, _outputHttp,
            new SunoProviderTiming(TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(2)));
        Assert.True(await _provider.StartAsync());
        var alternate = new AlternateProvider();
        var registry = new CapabilityRegistry();
        registry.Register("music-gen", new CapabilityDefinition { Slug = "music-gen", DisplayName = "Music" },
            new CapabilityConfig { Providers = { ["suno"] = config, ["alternate"] = new() { Type = "alternate" } } },
            new Dictionary<string, IBackendProvider> { ["suno"] = _provider, ["alternate"] = alternate }, "suno");
        var builder = CreateBuilder();
        builder.Services.AddAppHostAuth(new AuthOptions { Jwt = _options, Mode = AuthMode.LocalDefault });
        LoopbackDefaults.ReplaceKernelDefault(builder.Services);
        builder.Services.AddSingleton(new LeafMusicSourceAssets(_assetHttp, () => _leaf.Urls.Single()));
        _app = builder.Build();
        _app.UseAppHostJwtAuth();
        var endpoints = new EndpointRegistry(_app);
        GenericCapabilityEndpoints.Map(_app, endpoints, registry, _jobs, (_, _) => { }, outputDirectory: Path.Combine(_root, "out"));
        GlobalEndpoints.Map(endpoints, registry, _jobs, null!);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    private async Task StopComputeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            try
            {
                await _app.StopAsync();
                // The progress endpoint can report completion before RecordJobCost closes its context.
                Guid[] jobIds;
                using (var db = OpenDb()) jobIds = db.Jobs.Select(job => job.Id).ToArray();
                var elapsed = Stopwatch.StartNew();
                while (jobIds.Any(_jobs.HasActiveExecution))
                {
                    if (elapsed.Elapsed >= TimeSpan.FromSeconds(10))
                        throw new TimeoutException($"Music job workers still active: {string.Join(", ", jobIds.Where(_jobs.HasActiveExecution))}");
                    await Task.Delay(20);
                }
            }
            finally
            {
                await _app.DisposeAsync();
            }
        }
        if (_provider is not null) await _provider.DisposeAsync();
    }

    private async Task RestartComputeAsync()
    {
        await StopComputeAsync();
        _jobs = new JobTrackingService(OpenDb);
        Assert.Equal(1, _jobs.RecoverOrphanedJobs());
        await StartComputeAsync();
    }

    private static string ExecutionBearer(JwtService jwt, string user, string[]? roles = null)
    {
        var identity = new ExecutionIdentity(ExecutionIdentity.CurrentSchemaVersion, Guid.NewGuid().ToString(),
            new ExecutionAppIdentity("synthetic-music", "Synthetic music"),
            new ExecutionActorIdentity("agent", Guid.NewGuid().ToString(), "Synthetic agent"),
            new ExecutionBeneficiaryIdentity("user", user), []);
        return jwt.GenerateExecutionToken(identity, new ExecutionPrincipal(user, "user@example.test", "Synthetic user", roles ?? []),
            DateTimeOffset.UtcNow.AddMinutes(5));
    }

    [Fact]
    public async Task Failed_upload_admits_nothing_and_same_key_is_safe_to_retry_concurrently()
    {
        var request = Inline();
        _failUpload = true;
        using (var failed = await PostAsync(request, "one-intent"))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Empty(OpenDbAndReadJobs());
        using (var db = OpenDb()) Assert.Empty(db.JobOutbox);
        Assert.Empty(_providerUploads);

        _failUpload = false;
        var responses = await Task.WhenAll(PostAsync(request, "one-intent"), PostAsync(request, "one-intent"));
        var jobs = OpenDbAndReadJobs();
        var job = Assert.Single(jobs);
        foreach (var response in responses)
        {
            using (response) Assert.Equal(job.Id, await JobIdAsync(response));
        }
        await WaitForTerminalAsync(job.Id, "Completed");
        Assert.Equal(2, _uploads); // failed attempt plus one stored asset
        Assert.Equal(_audio, Assert.Single(_providerUploads));
        using var conflict = await PostAsync(new(request) { ["title"] = "different cover" }, "one-intent");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(2, _uploads);
        await AssertCompactMirrorsAsync([job.Id]);
    }

    [Fact]
    public async Task Catalog_caller_and_id_only_replay_share_one_verified_job()
    {
        var caller = Inline(AssetId);
        caller["provider"] = "suno";
        using var first = await PostAsync(caller, "catalog-intent");
        var id = await JobIdAsync(first);
        await WaitForTerminalAsync(id, "Completed");
        caller.Remove(MusicSourceAudio.LegacyBase64);
        using var replay = await PostAsync(caller, "catalog-intent");
        Assert.Equal(id, await JobIdAsync(replay));
        Assert.Equal(0, _uploads);
        Assert.Equal(_audio, Assert.Single(_providerUploads));
        await AssertCompactMirrorsAsync([id]);
    }

    [Fact]
    public async Task Legacy_rerun_reuses_verified_lineage_and_reference_rerun_reauthorizes_it()
    {
        var legacy = new JobRecord { CapabilitySlug = "music-gen", ProviderName = "Suno", InputJson = JsonSerializer.Serialize(Inline(AssetId)),
            UserId = User, Status = JobStatus.Completed, QueuedAt = DateTimeOffset.UtcNow };
        using (var db = OpenDb()) { db.Jobs.Add(legacy); db.SaveChanges(); }

        _failProvider = true;
        using var first = await RerunAsync(legacy.Id);
        var failed = await JobIdAsync(first);
        await WaitForTerminalAsync(failed, "Failed");
        _failProvider = false;

        _recordStatus = HttpStatusCode.NotFound;
        using var refused = await RerunAsync(failed);
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        _recordStatus = HttpStatusCode.OK;
        using var retry = await RerunAsync(failed);
        var completed = await JobIdAsync(retry);
        await WaitForTerminalAsync(completed, "Completed");

        Assert.Equal(3, _recordReads);
        Assert.Equal(2, _byteReads);
        Assert.Equal(0, _uploads);
        Assert.Equal(2, _providerUploads.Count);
        Assert.All(_providerUploads, bytes => Assert.Equal(_audio, bytes));
        Assert.Equal(legacy.InputJson, _jobs.GetJob(legacy.Id)!.InputJson);
        await AssertCompactMirrorsAsync([failed, completed]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stored_source_rerun_requires_the_original_user_even_for_another_signed_admin(bool inlineOnly)
    {
        var input = Inline(inlineOnly ? null : AssetId);
        if (!inlineOnly)
        {
            input.Remove(MusicSourceAudio.LegacyBase64);
            input[MusicSourceAudio.SizeBytes] = _audio.Length;
        }
        // The inline-only row predates provenance. The reference row uses verified creation
        // provenance alone so both historical and current beneficiary evidence are exercised.
        var original = new JobRecord
        {
            CapabilitySlug = "music-gen", ProviderName = "Suno", Status = JobStatus.Completed,
            UserId = inlineOnly ? User : null,
            CreationProvenance = inlineOnly ? null : StoredProvenance(User, JobProvenanceAssurance.Verified),
            InputJson = JsonSerializer.Serialize(input),
        };
        using (var db = OpenDb()) { db.Jobs.Add(original); db.SaveChanges(); }
        _jobsBeforeUpload = 1;

        using (var denied = await RerunAsync(original.Id, executionBearer: _otherBearer))
            await AssertRerunDeniedAsync(original.Id, denied, "source_audio_beneficiary_mismatch");

        using var accepted = await RerunAsync(original.Id);
        var childId = await JobIdAsync(accepted);
        await WaitForTerminalAsync(childId, "Completed");
        var child = _jobs.GetJob(childId)!;
        Assert.Equal(original.Id, child.ParentJobId);
        Assert.Equal(User, child.CreationProvenance!.OnBehalfOf.Id);
        Assert.Equal(inlineOnly ? 1 : 0, _uploads);
        Assert.Equal(inlineOnly ? 0 : 1, _recordReads);
        Assert.Equal(inlineOnly ? 0 : 1, _byteReads);
        Assert.Equal(_audio, Assert.Single(_providerUploads));
        Assert.Equal(original.InputJson, _jobs.GetJob(original.Id)!.InputJson);
        await AssertCompactMirrorsAsync([childId]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("local-default")]
    [InlineData("asserted")]
    [InlineData("inferred")]
    [InlineData("conflicting")]
    [InlineData("malformed")]
    public async Task Legacy_inline_rerun_refuses_unverifiable_original_beneficiary(string evidence)
    {
        var original = new JobRecord
        {
            CapabilitySlug = "music-gen", ProviderName = "Suno", Status = JobStatus.Completed,
            InputJson = JsonSerializer.Serialize(Inline()),
        };
        switch (evidence)
        {
            case "local-default": original.UserId = "local-user"; break;
            case "asserted":
            case "inferred":
                original.UserId = User;
                original.CreationProvenance = StoredProvenance(User, evidence == "asserted"
                    ? JobProvenanceAssurance.Asserted : JobProvenanceAssurance.BackfilledInferred);
                break;
            case "conflicting":
                original.UserId = User;
                original.CreationProvenance = StoredProvenance(OtherUser, JobProvenanceAssurance.Verified);
                break;
            case "malformed": original.UserId = User; original.CreationProvenanceJson = "{"; break;
        }
        using (var db = OpenDb()) { db.Jobs.Add(original); db.SaveChanges(); }

        using var response = await RerunAsync(original.Id);
        await AssertRerunDeniedAsync(original.Id, response, "source_audio_beneficiary_unverifiable");
    }

    [Fact]
    public async Task Lineage_only_asset_id_does_not_require_the_original_user_for_a_url_cover_rerun()
    {
        var original = new JobRecord
        {
            CapabilitySlug = "music-gen", ProviderName = "Suno", Status = JobStatus.Completed, UserId = User,
            InputJson = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["operation"] = "upload_cover", ["uploadUrl"] = "https://files.example.test/source.wav",
                [MusicSourceAudio.AssetId] = AssetId,
            }),
        };
        using (var db = OpenDb()) { db.Jobs.Add(original); db.SaveChanges(); }

        using var response = await RerunAsync(original.Id, executionBearer: _otherBearer);
        var childId = await JobIdAsync(response);
        await WaitForTerminalAsync(childId, "Completed");
        Assert.Equal(OtherUser, _jobs.GetJob(childId)!.CreationProvenance!.OnBehalfOf.Id);
        Assert.Equal(0, _recordReads);
        Assert.Equal(0, _byteReads);
        Assert.Equal(0, _uploads);
        Assert.Empty(_providerUploads);
    }

    private static JobProvenance StoredProvenance(string user, JobProvenanceAssurance assurance)
        => JobProvenance.DirectRedCompute("POST", "/music-gen/generate", new JobBeneficiary("user", user),
            requestId: null, correlationId: null) with { Assurance = assurance };

    private async Task AssertRerunDeniedAsync(Guid originalId, HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(originalId, Assert.Single(OpenDbAndReadJobs()).Id);
        using var db = OpenDb();
        Assert.Empty(db.JobOutbox);
        Assert.Equal(0, _uploads);
        Assert.Equal(0, _recordReads);
        Assert.Equal(0, _byteReads);
        Assert.Equal(0, _providerCalls);
    }

    [Theory]
    [InlineData(false, "admitted")]
    [InlineData(false, "waiting")]
    [InlineData(false, "executing")]
    [InlineData(true, "admitted")]
    [InlineData(true, "waiting")]
    [InlineData(true, "executing")]
    public async Task Startup_marks_interrupted_music_failed_and_signed_rerun_admits_it_again(bool inline, string stage)
    {
        var input = Inline(AssetId);
        if (!inline)
        {
            input.Remove(MusicSourceAudio.LegacyBase64);
            input[MusicSourceAudio.SizeBytes] = _audio.Length;
        }
        var now = DateTimeOffset.UtcNow;
        var job = new JobRecord
        {
            CapabilitySlug = "music-gen", ProviderName = "Suno", UserId = User,
            InputJson = JsonSerializer.Serialize(input), QueuedAt = now,
            Status = stage == "admitted" ? JobStatus.Queued : JobStatus.Running,
            StartedAt = stage == "admitted" ? null : now,
            ProviderStartedAt = stage == "executing" ? now : null,
        };
        using (var db = OpenDb()) { db.Jobs.Add(job); db.SaveChanges(); }
        Assert.Equal(stage, (await GetJobJsonAsync($"/jobs/{job.Id}")).GetProperty("stage").GetString());

        await RestartComputeAsync();
        var afterRestart = await GetJobJsonAsync($"/jobs/{job.Id}");
        Assert.Equal("Failed", afterRestart.GetProperty("status").GetString());
        Assert.Equal("Interrupted by application restart", afterRestart.GetProperty("errorMessage").GetString());
        Assert.Equal(job.InputJson, afterRestart.GetProperty("input").GetString());
        var lifecycle = await GetJobJsonAsync($"/jobs/{job.Id}/lifecycle-events");
        var failure = Assert.Single(lifecycle.GetProperty("items").EnumerateArray());
        Assert.Equal("job.failed", failure.GetProperty("kind").GetString());
        Assert.Equal("application-restart", failure.GetProperty("data").GetProperty("reason").GetString());
        Assert.Empty(_providerUploads);
        Assert.Equal(0, _recordReads);
        Assert.Equal(0, _providerCalls);

        using (var noIdentity = await RerunAsync(job.Id, bearer: false))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noIdentity.StatusCode);
            var error = await noIdentity.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("source_audio_identity_required", error.GetProperty("error").GetString());
        }
        Assert.Equal(0, _recordReads);

        _recordStatus = HttpStatusCode.NotFound;
        using (var revoked = await RerunAsync(job.Id)) Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        Assert.Empty(_providerUploads);
        Assert.Single(OpenDbAndReadJobs());
        Assert.Equal(0, _providerCalls);

        _recordStatus = HttpStatusCode.OK;
        using var signed = await RerunAsync(job.Id);
        var rerunId = await JobIdAsync(signed);
        await WaitForTerminalAsync(rerunId, "Completed");
        Assert.NotEqual(job.Id, rerunId);
        Assert.Equal(0, _uploads);
        Assert.Equal(_audio, Assert.Single(_providerUploads));
        var rerun = _jobs.GetJob(rerunId)!;
        Assert.Equal(job.Id, rerun.ParentJobId);
        Assert.DoesNotContain(MusicSourceAudio.LegacyBase64, rerun.InputJson);
        Assert.Equal(job.InputJson, _jobs.GetJob(job.Id)!.InputJson);
    }

    [Fact]
    public async Task Same_key_retry_after_startup_returns_failed_job_without_resubmitting()
    {
        var input = Inline(AssetId);
        input.Remove(MusicSourceAudio.LegacyBase64);
        using var first = await PostAsync(input, "interrupted-intent");
        var jobId = await JobIdAsync(first);
        await WaitForTerminalAsync(jobId, "Completed");
        var firstProviderCalls = _providerCalls;
        using (var db = OpenDb())
        {
            // Keep the real admission's input and idempotency receipt. Model its state at process loss.
            var interrupted = db.Jobs.Single();
            interrupted.Status = JobStatus.Running;
            interrupted.CompletedAt = null;
            db.SaveChanges();
        }
        _providerUploads.Clear();
        await RestartComputeAsync();
        using var retry = await PostAsync(input, "interrupted-intent");
        Assert.Equal(jobId, await JobIdAsync(retry));
        Assert.Equal(JobStatus.Failed, _jobs.GetJob(jobId)!.Status);
        Assert.Equal(firstProviderCalls, _providerCalls);
        Assert.Empty(_providerUploads);
        Assert.Single(OpenDbAndReadJobs());
        await AssertCompactMirrorsAsync([jobId]);
    }

    [Fact]
    public async Task Provider_refuses_an_unadmitted_asset_reference_before_contacting_Suno()
    {
        var input = Inline(AssetId);
        input.Remove(MusicSourceAudio.LegacyBase64);
        var result = await _provider.ExecuteAsync(new JobRequest { CapabilitySlug = "music-gen", Parameters = input });
        Assert.NotNull(result);
        Assert.False(result.Success);
        Assert.Equal("source_audio_readmission_required", result.ErrorCode);
        Assert.Equal(0, _providerCalls);
        Assert.Empty(_providerUploads);
        Assert.Empty(OpenDbAndReadJobs());
    }

    [Theory]
    [InlineData("forbidden", HttpStatusCode.NotFound, 0)]
    [InlineData("forbidden-with-inline", HttpStatusCode.NotFound, 0)]
    [InlineData("other-owner", HttpStatusCode.NotFound, 0)]
    [InlineData("oversize", HttpStatusCode.UnprocessableEntity, 0)]
    [InlineData("different-format", HttpStatusCode.UnprocessableEntity, 0)]
    [InlineData("scratch", HttpStatusCode.UnprocessableEntity, 0)]
    [InlineData("mismatched-hash", HttpStatusCode.UnprocessableEntity, 0)]
    [InlineData("corrupt-bytes", HttpStatusCode.UnprocessableEntity, 1)]
    [InlineData("wrong-length", HttpStatusCode.UnprocessableEntity, 1)]
    [InlineData("traversal", HttpStatusCode.UnprocessableEntity, 0)]
    [InlineData("no-bearer", HttpStatusCode.Forbidden, 0)]
    [InlineData("alternate-provider", HttpStatusCode.UnprocessableEntity, 0)]
    public async Task Invalid_sources_are_rejected_before_writing_or_calling_provider(string issue, HttpStatusCode expected, int byteReads)
    {
        var body = new Dictionary<string, object?> { ["operation"] = "upload_cover", [MusicSourceAudio.AssetId] = AssetId };
        switch (issue)
        {
            case "forbidden": _recordStatus = HttpStatusCode.Forbidden; break;
            case "forbidden-with-inline": _recordStatus = HttpStatusCode.Forbidden; body = Inline(AssetId); break;
            case "other-owner": _assetOwner = "someone-else"; break;
            case "oversize": _recordSize = MusicSourceAudio.MaxBytes + 1L; break;
            case "different-format": _recordContentType = "audio/mpeg"; break;
            case "scratch": _storageKind = "scratch"; break;
            case "mismatched-hash": body[MusicSourceAudio.Sha256] = new string('0', 64); break;
            case "corrupt-bytes": _storedBytes = _audio.ToArray(); _storedBytes[^1] ^= 1; break;
            case "wrong-length": _storedBytes = _audio[..^1]; break;
            case "traversal": body[MusicSourceAudio.AssetId] = "../track.wav"; break;
            case "alternate-provider": body["provider"] = "alternate"; break;
        }
        using var response = await PostAsync(body, bearer: issue != "no-bearer");
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(byteReads, _byteReads);
        Assert.Equal(0, _uploads);
        Assert.Empty(_providerUploads);
        Assert.Empty(OpenDbAndReadJobs());
        using var db = OpenDb();
        Assert.Empty(db.JobOutbox);
    }

    [Fact]
    public async Task External_writer_cannot_store_an_inline_music_source()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/jobs/external")
        {
            Content = JsonContent.Create(new { capability = "music-gen", provider = "Suno", input = new { parameters = Inline() } }),
        };
        request.Headers.Authorization = new("Bearer", _bearer);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("inline_music_source_not_allowed", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Empty(OpenDbAndReadJobs());
        using var db = OpenDb();
        Assert.Empty(db.JobOutbox);
    }

    private async Task AssertCompactMirrorsAsync(Guid[] ids)
    {
        void InspectInput(string input)
        {
            Assert.True(input.Length < 1024);
            Assert.DoesNotContain(_bearer, input);
            using var document = JsonDocument.Parse(input);
            var body = document.RootElement;
            Assert.False(body.TryGetProperty(MusicSourceAudio.LegacyBase64, out _));
            Assert.Equal(AssetId, body.GetProperty(MusicSourceAudio.AssetId).GetString());
            Assert.Equal("wav", body.GetProperty(MusicSourceAudio.Format).GetString());
            Assert.Equal(Hash, body.GetProperty(MusicSourceAudio.Sha256).GetString());
            Assert.Equal(_audio.Length, body.GetProperty(MusicSourceAudio.SizeBytes).GetInt32());
        }

        foreach (var id in ids) InspectInput(_jobs.GetJob(id)!.InputJson);
        using var db = OpenDb();
        var outbox = db.JobOutbox.ToArray();
        Assert.NotEmpty(outbox);
        foreach (var row in outbox)
        {
            Assert.Contains(row.JobId, ids);
            Assert.DoesNotContain(_bearer, row.PayloadJson);
            Assert.DoesNotContain(MusicSourceAudio.LegacyBase64, row.PayloadJson);
            if (row.Kind != JobOutboxKind.JobProjection) continue;
            using var document = JsonDocument.Parse(row.PayloadJson);
            InspectInput(document.RootElement.GetProperty("inputJson").GetString()!);
        }
        await using var leaf = new RedLeafStreamClient(_leaf.Urls.Single(), "music-admission-test", new JwtService(_options));
        var worker = new JobAuditOutboxService(leaf, (_, _) => { }, OpenDb);
        await worker.ProcessBatchAsync(CancellationToken.None);
        Assert.NotEmpty(_projections);
        Assert.All(_projections, InspectInput);
    }

    private async Task<HttpResponseMessage> PostAsync(Dictionary<string, object?> body, string? key = null, bool bearer = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/music-gen/generate?async=true") { Content = JsonContent.Create(body) };
        if (bearer) request.Headers.Authorization = new("Bearer", _bearer);
        else request.Headers.Add("X-System-Reason", "synthetic anonymous source admission");
        if (key is not null) request.Headers.Add("X-Idempotency-Key", key);
        return await _client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> RerunAsync(Guid id, bool bearer = true, string? executionBearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/jobs/{id}/rerun");
        if (bearer) request.Headers.Authorization = new("Bearer", executionBearer ?? _bearer);
        else request.Headers.Add("X-System-Reason", "synthetic unsigned rerun");
        return await _client.SendAsync(request);
    }

    private async Task<JsonElement> GetJobJsonAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new("Bearer", _bearer);
        using var response = await _client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<Guid> JobIdAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid();
    }

    private async Task WaitForTerminalAsync(Guid id, string status)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/music-gen/jobs/{id}/progress?waitSeconds=5");
        request.Headers.Authorization = new("Bearer", _bearer);
        using var response = await _client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(status, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
    }

    private Dictionary<string, object?> Inline(string? lineage = null)
    {
        var body = new Dictionary<string, object?> { ["operation"] = "upload_cover", [MusicSourceAudio.Format] = "wav",
            [MusicSourceAudio.LegacyBase64] = Convert.ToBase64String(_audio), [MusicSourceAudio.Sha256] = Hash };
        if (lineage is not null) body[MusicSourceAudio.AssetId] = lineage;
        return body;
    }

    private object Record() => new
    {
        assetId = AssetId, present = true, recorded = true,
        record = new { assetId = AssetId, contentType = _recordContentType, storageKind = _storageKind, sha256 = Hash,
            sizeBytes = _recordSize ?? _audio.Length, provenance = new { assurance = "verified", onBehalfOf = new { kind = "user", id = _assetOwner } } },
    };

    private static void AssertCaller(HttpContext context, JwtService jwt)
    {
        Assert.True(AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var authorization));
        Assert.Equal("Bearer", authorization.Scheme);
        Assert.Equal(User, jwt.ValidateToken(authorization.Parameter!)?.FindFirst("sub")?.Value);
    }

    private async Task<HttpResponseMessage> ProviderResponseAsync(HttpRequestMessage request)
    {
        Interlocked.Increment(ref _providerCalls);
        Assert.Equal(ProviderToken, request.Headers.Authorization?.Parameter);
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/file-stream-upload")
        {
            Assert.Equal("sunoapiorg.redpandaai.co", request.RequestUri.Host);
            var file = Assert.IsType<MultipartFormDataContent>(request.Content)
                .Single(part => part.Headers.ContentDisposition?.Name?.Trim('"') == "file");
            _providerUploads.Add(await file.ReadAsByteArrayAsync());
            return _failProvider ? new(HttpStatusCode.ServiceUnavailable)
                : Json("""{"code":200,"data":{"downloadUrl":"https://files.example.test/source.wav"}}""");
        }
        Assert.Equal("api.sunoapi.org", request.RequestUri.Host);
        if (path.EndsWith("/credit")) return Json("""{"code":200,"data":100}""");
        if (request.Method == HttpMethod.Post)
        {
            var body = await request.Content!.ReadAsStringAsync();
            Assert.DoesNotContain(MusicSourceAudio.LegacyBase64, body);
            Assert.DoesNotContain(MusicSourceAudio.AssetId, body);
            Assert.DoesNotContain(_bearer, body);
            Assert.Contains("https://files.example.test/source.wav", body);
            return Json("""{"code":200,"data":{"taskId":"synthetic-task"}}""");
        }
        return Json("""{"code":200,"data":{"status":"SUCCESS","response":{"sunoData":[{"id":"clip","audioUrl":"https://1.1.1.1/test.mp3"}]}}}""");
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    private RedComputeDbContext OpenDb() => new(Path.Combine(_root, "jobs.db"));
    private JobRecord[] OpenDbAndReadJobs() { using var db = OpenDb(); return db.Jobs.ToArray(); }

    private static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        return builder;
    }

    private static byte[] MakeAudio()
    {
        var bytes = new byte[1024 * 1024 + 44];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), 44100);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), 88200);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), bytes.Length - 44);
        new Random(12).NextBytes(bytes.AsSpan(44));
        return bytes;
    }

    public async Task DisposeAsync()
    {
        await StopComputeAsync();
        if (_leaf is not null) await _leaf.DisposeAsync();
        _providerHttp?.Dispose();
        _outputHttp?.Dispose();
        _assetHttp?.Dispose();
        ScratchDirectory.Delete(_root);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class AlternateProvider : IBackendProvider
    {
        public string Name => "alternate";
        public string CapabilitySlug => "music-gen";
        public TimeSpan HealthCheckInterval => TimeSpan.FromMinutes(1);
        public Task<bool> StartAsync(CancellationToken ct) => Task.FromResult(true);
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<BackendStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(BackendStatus.Running);
        public string? GetProxyTargetUrl() => null;
        public Task<JobResult?> ExecuteAsync(JobRequest request, CancellationToken ct) => throw new InvalidOperationException("Unexpected alternate provider call");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
