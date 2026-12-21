using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using RedBamboo.AppHost.Discovery;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Data;
using RedCompute.App.Services;
using RedCompute.Core.Jobs;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// The durable, content-free Leaf Voice call record: every way a call ends lands exactly once with its reason, a
/// previous process's open calls close as host_restart, and GET /voice-session/sessions shows a caller only theirs.
/// </summary>
public sealed class VoiceCallRecordTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
    private const string Secret = "do-not-store-this";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "voice-call-records-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- every terminal path, once ----

    [Fact]
    public async Task Client_close_records_admission_connection_delegation_and_one_end()
    {
        var clock = new Clock(T0);
        var (coordinator, provider, records) = NewCall(clock);
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;

        var admitted = records.Single(id);
        Assert.Equal(VoiceCallStatuses.Connecting, admitted.Status);
        Assert.Equal("fake-live", admitted.Provider);
        Assert.Equal("user-1", admitted.UserId);
        Assert.Equal("nova", admitted.OriginApp);
        Assert.Equal("discussion-1", admitted.DiscussionId);
        Assert.Equal("gpt-live-1", admitted.Model);
        Assert.Equal(T0, admitted.CreatedAt);

        clock.Now = T0.AddSeconds(2);
        await provider.Emit(new("session.started", "started-1"));
        var active = records.Last(id);
        Assert.Equal(VoiceCallStatuses.Active, active.Status);
        Assert.Equal(T0.AddSeconds(2), active.ConnectedAt);

        await provider.Emit(new("session.delegation.created", "d-1", DelegationId: "delegation-1"));
        Assert.Equal(1, records.Last(id).DelegationCount);

        clock.Now = T0.AddSeconds(62);
        Assert.True(await coordinator.CloseAsync(id, "user-1", false, default));
        var ended = records.Terminal(id);
        Assert.Equal(VoiceCallStatuses.Closed, ended.Status);
        Assert.Equal(VoiceCallEndReasons.ClientClose, ended.EndReason);
        Assert.Null(ended.ErrorCode);
        Assert.Equal(T0.AddSeconds(62), ended.ClosedAt);
        Assert.Equal(60_000, VoiceCallRecord.From(ended).DurationMs);

        // Closing again, or a late provider close, changes nothing.
        Assert.True(await coordinator.CloseAsync(id, "user-1", false, default));
        await provider.Emit(new("session.closed", "closed-late"));
        Assert.Single(records.Ended(id));
        Assert.All(records.All(id), item => Assert.True(item.Announce));
    }

    [Fact]
    public async Task A_provider_that_reports_closed_while_closing_keeps_the_close_reason()
    {
        var (coordinator, provider, records) = NewCall(new Clock(T0), new FakeVoiceProvider { EmitClosedOnClose = true });
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;
        await provider.Emit(new("session.started", "started-1"));

        await coordinator.CloseAsync(id, "user-1", false, default);

        var ended = Assert.Single(records.Ended(id));
        Assert.Equal(VoiceCallEndReasons.ClientClose, ended.EndReason);
        Assert.Equal(VoiceCallStatuses.Closed, ended.Status);
    }

    [Fact]
    public async Task The_peer_hanging_up_is_peer_closed()
    {
        var clock = new Clock(T0);
        var (coordinator, provider, records) = NewCall(clock);
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;
        await provider.Emit(new("session.started", "started-1"));

        clock.Now = T0.AddSeconds(30);
        await provider.Emit(new("session.closed", "closed-1"));

        var ended = Assert.Single(records.Ended(id));
        Assert.Equal(VoiceCallStatuses.Closed, ended.Status);
        Assert.Equal(VoiceCallEndReasons.PeerClosed, ended.EndReason);
        Assert.Equal(T0.AddSeconds(30), ended.ClosedAt);
        Assert.True(await coordinator.CloseAsync(id, "user-1", false, default));
        Assert.Single(records.Ended(id));
    }

    [Fact]
    public async Task A_provider_error_is_recorded_and_ends_the_call_as_failed_when_the_provider_closes()
    {
        var (coordinator, provider, records) = NewCall(new Clock(T0));
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;
        await provider.Emit(new("session.started", "started-1"));

        await provider.Emit(new("error", "error-1", ErrorCode: "rate_limited", ErrorMessage: Secret));
        var degraded = records.Last(id);
        Assert.Equal(VoiceCallStatuses.Active, degraded.Status);
        Assert.Equal("rate_limited", degraded.ErrorCode);
        Assert.Null(degraded.EndReason);

        await provider.Emit(new("session.closed", "closed-1"));
        var ended = Assert.Single(records.Ended(id));
        Assert.Equal(VoiceCallStatuses.Failed, ended.Status);
        Assert.Equal(VoiceCallEndReasons.ProviderError, ended.EndReason);
        Assert.Equal("rate_limited", ended.ErrorCode);
    }

    [Fact]
    public async Task A_client_close_after_a_provider_error_is_a_closed_call_that_keeps_the_error()
    {
        var (coordinator, provider, records) = NewCall(new Clock(T0));
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;
        await provider.Emit(new("error", "error-1", ErrorCode: "audio_glitch"));

        await coordinator.CloseAsync(id, "user-1", false, default);

        var ended = Assert.Single(records.Ended(id));
        Assert.Equal(VoiceCallStatuses.Closed, ended.Status);
        Assert.Equal(VoiceCallEndReasons.ClientClose, ended.EndReason);
        Assert.Equal("audio_glitch", ended.ErrorCode);
        Assert.Null(ended.ConnectedAt);
        Assert.Null(VoiceCallRecord.From(ended).DurationMs);
    }

    [Theory]
    [InlineData(2, VoiceCallEndReasons.IdleTimeout)]
    [InlineData(16, VoiceCallEndReasons.MaxLifetime)]
    public async Task The_safety_reaper_records_its_reason_without_an_error_code(int minutes, string reason)
    {
        var clock = new Clock(T0);
        var (coordinator, provider, records) = NewCall(clock);
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;
        await provider.Emit(new("session.started", "started-1"));
        if (reason == VoiceCallEndReasons.MaxLifetime)
            for (var minute = 1; minute < minutes; minute++)
            {
                clock.Now = T0.AddMinutes(minute);
                await provider.Emit(new("session.input_transcript.delta", $"in-{minute}", "still here", 0, 10));
            }

        clock.Now = T0.AddMinutes(minutes);
        Assert.True(await coordinator.ExpireIfInactiveAsync(id, clock.Now));

        var ended = Assert.Single(records.Ended(id));
        Assert.Equal(VoiceCallStatuses.Closed, ended.Status);
        Assert.Equal(reason, ended.EndReason);
        Assert.Null(ended.ErrorCode);
        Assert.Equal(T0.AddMinutes(minutes), ended.ClosedAt);
    }

    [Fact]
    public async Task Activity_is_refreshed_quietly_and_never_per_transcript_delta()
    {
        var clock = new Clock(T0);
        var (coordinator, provider, records) = NewCall(clock);
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;
        await provider.Emit(new("session.started", "started-1"));
        var before = records.All(id).Count;

        for (var second = 1; second <= 20; second++)
        {
            clock.Now = T0.AddSeconds(second);
            await provider.Emit(new("session.input_transcript.delta", $"in-{second}", "words", 0, 10));
        }
        Assert.Equal(before, records.All(id).Count);

        Assert.False(await coordinator.ExpireIfInactiveAsync(id, clock.Now));
        var refresh = records.All(id)[^1];
        Assert.False(refresh.Announce);
        Assert.Equal(T0.AddSeconds(20), refresh.Row.LastActivityAt);
        Assert.False(await coordinator.ExpireIfInactiveAsync(id, clock.Now));
        Assert.Equal(before + 1, records.All(id).Count);
    }

    [Fact]
    public async Task A_failed_admission_lands_once_as_failed_with_the_routes_error_code()
    {
        var records = new CapturingRecorder();
        var coordinator = NewCoordinator(new Clock(T0), records);

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.CreateAsync(
            new FakeVoiceProvider { CreateFailure = new InvalidOperationException("boom") }, Start(), default));
        await Assert.ThrowsAsync<VoiceRelayCandidateException>(() => coordinator.CreateAsync(
            new FakeVoiceProvider { CreateFailure = new VoiceRelayCandidateException() }, Start(), default));
        using var abandoned = new CancellationTokenSource();
        abandoned.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => coordinator.CreateAsync(
            new FakeVoiceProvider { CreateFailure = new OperationCanceledException(abandoned.Token) }, Start(), abandoned.Token));

        var calls = records.Rows.Select(item => item.Row.Id).Distinct().ToList();
        Assert.Equal(3, calls.Count);
        var ends = calls.Select(records.Terminal).ToList();
        Assert.All(calls, call => Assert.Single(records.Ended(call)));
        Assert.All(ends, end => Assert.Equal(VoiceCallStatuses.Failed, end.Status));
        Assert.Equal([VoiceCallEndReasons.AdmissionFailed, VoiceCallEndReasons.AdmissionFailed, VoiceCallEndReasons.AdmissionCancelled],
            ends.Select(end => end.EndReason));
        Assert.Equal(["voice_provider_failed", "relay_candidate_unavailable", null], ends.Select(end => end.ErrorCode));
        Assert.All(calls, call => Assert.Equal(VoiceCallStatuses.Connecting, records.All(call)[0].Row.Status));
    }

    [Fact]
    public async Task A_provider_that_fails_to_close_ends_the_record_as_failed_once()
    {
        var (coordinator, provider, records) = NewCall(new Clock(T0), new FakeVoiceProvider { CloseFailure = new IOException("gone") });
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;

        await Assert.ThrowsAsync<IOException>(() => coordinator.CloseAsync(id, "user-1", false, default));
        await provider.Emit(new("session.closed", "closed-late"));

        var ended = Assert.Single(records.Ended(id));
        Assert.Equal(VoiceCallStatuses.Failed, ended.Status);
        Assert.Equal(VoiceCallEndReasons.ClientClose, ended.EndReason);
        Assert.Equal("close_failed", ended.ErrorCode);
    }

    [Fact]
    public async Task Shutdown_closes_open_calls_as_host_shutdown()
    {
        var (coordinator, provider, records) = NewCall(new Clock(T0));
        var open = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;
        var other = new FakeVoiceProvider();
        var closedBefore = (await coordinator.CreateAsync(other, Start(), default)).Session.Id;
        await other.Emit(new("session.closed", "closed-1"));

        await coordinator.StopAllAsync(default);

        Assert.Equal(VoiceCallEndReasons.HostShutdown, Assert.Single(records.Ended(open)).EndReason);
        Assert.Equal(VoiceCallEndReasons.PeerClosed, Assert.Single(records.Ended(closedBefore)).EndReason);
    }

    [Fact]
    public async Task A_failing_watchdog_closes_the_call_as_watchdog_failed()
    {
        var clock = new Clock(T0) { FailNextRead = false };
        var records = new CapturingRecorder();
        var coordinator = new VoiceSessionCoordinator(new HttpClient(new OkHandler()), (_, _) => { },
            "http://127.0.0.1:18804", watchdogInterval: TimeSpan.FromMilliseconds(20), utcNow: clock.Read)
        { Records = records };
        var provider = new FakeVoiceProvider();
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;

        clock.FailNextRead = true;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (records.Ended(id).Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);

        var ended = Assert.Single(records.Ended(id));
        Assert.Equal(VoiceCallEndReasons.WatchdogFailed, ended.EndReason);
        Assert.Equal(VoiceCallStatuses.Closed, ended.Status);
        Assert.Equal(1, provider.CloseCount);
    }

    [Fact]
    public async Task A_recorder_that_throws_never_breaks_the_call()
    {
        var coordinator = NewCoordinator(new Clock(T0), new ThrowingRecorder());
        var provider = new FakeVoiceProvider();
        var id = (await coordinator.CreateAsync(provider, Start(), default)).Session.Id;
        await provider.Emit(new("session.started", "started-1"));
        await provider.Emit(new("session.delegation.created", "d-1", DelegationId: "delegation-1"));
        Assert.True(await coordinator.CloseAsync(id, "user-1", false, default));
        Assert.Equal(1, provider.CloseCount);
    }

    [Fact]
    public async Task The_record_names_the_capability_provider_and_carries_no_call_content()
    {
        var (coordinator, provider, records) = NewCall(new Clock(T0));
        var start = Start() with
        {
            OfferSdp = $"v=0 {Secret}-sdp",
            Instructions = $"{Secret}-instructions",
            InitialHistory = [new("user", $"{Secret}-history")],
            CallbackAccessToken = $"{Secret}-token",
        };
        var id = (await coordinator.CreateAsync(provider, start with { CapabilityProviderName = "pipeline-instance" }, default)).Session.Id;
        await provider.Emit(new("session.started", "started-1"));
        await provider.Emit(new("session.input_transcript.delta", "in-1", $"{Secret}-utterance", 0, 10));
        await provider.Emit(new("session.delegation.created", "d-1", Delta: $"{Secret}-delegation", DelegationId: "delegation-1"));
        await provider.Emit(new("error", "error-1", ErrorCode: "provider_error", ErrorMessage: $"{Secret}-error"));
        await coordinator.CloseAsync(id, "user-1", false, default);

        Assert.All(records.All(id), item => Assert.Equal("pipeline-instance", item.Row.Provider));
        foreach (var (row, _) in records.All(id))
        {
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(row));
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(VoiceCallRecord.From(row)));
        }
    }

    // ---- the store ----

    [Fact]
    public async Task The_store_persists_changes_in_order_announces_them_and_never_reopens_an_ended_call()
    {
        await using var store = NewStore(out _);
        var announced = new List<VoiceCallRecord>();
        store.Changed += record => { lock (announced) announced.Add(record); };
        IVoiceCallRecorder recorder = store;

        recorder.Submit(Row("vs_1", "user-1", T0));
        recorder.Submit(Row("vs_1", "user-1", T0, VoiceCallStatuses.Active, connectedAt: T0.AddSeconds(1)));
        recorder.Submit(Row("vs_1", "user-1", T0, VoiceCallStatuses.Closed, connectedAt: T0.AddSeconds(1),
            closedAt: T0.AddSeconds(11), endReason: VoiceCallEndReasons.ClientClose));
        recorder.Submit(Row("vs_1", "user-1", T0, VoiceCallStatuses.Active, connectedAt: T0.AddSeconds(1)));
        Assert.True(await store.FlushAsync(TimeSpan.FromSeconds(10)));

        var (items, total) = store.List("user-1", everyone: false, since: null, limit: 10);
        Assert.Equal(1, total);
        var record = Assert.Single(items);
        Assert.Equal(VoiceCallStatuses.Closed, record.Status);
        Assert.Equal(VoiceCallEndReasons.ClientClose, record.EndReason);
        Assert.Equal(10_000, record.DurationMs);
        Assert.Equal([VoiceCallStatuses.Connecting, VoiceCallStatuses.Active, VoiceCallStatuses.Closed],
            announced.Select(item => item.Status));
    }

    [Fact]
    public async Task Startup_closes_what_a_previous_process_left_open_at_its_last_activity()
    {
        await using (var previous = NewStore(out _))
        {
            IVoiceCallRecorder recorder = previous;
            recorder.Submit(Row("vs_connecting", "user-1", T0, lastActivityAt: T0.AddSeconds(3)));
            recorder.Submit(Row("vs_active", "user-1", T0, VoiceCallStatuses.Active, connectedAt: T0.AddSeconds(1),
                lastActivityAt: T0.AddMinutes(4)));
            recorder.Submit(Row("vs_done", "user-1", T0, VoiceCallStatuses.Closed, connectedAt: T0.AddSeconds(1),
                closedAt: T0.AddMinutes(2), endReason: VoiceCallEndReasons.PeerClosed, lastActivityAt: T0.AddMinutes(2)));
            Assert.True(await previous.FlushAsync(TimeSpan.FromSeconds(10)));
        }

        await using var store = NewStore(out _);
        Assert.Equal(2, store.ReconcileInterruptedCalls());
        Assert.Equal(0, store.ReconcileInterruptedCalls());

        var byId = store.List(null, everyone: true, since: null, limit: 10).Items.ToDictionary(item => item.Id);
        Assert.Equal(VoiceCallStatuses.Closed, byId["vs_connecting"].Status);
        Assert.Equal(VoiceCallEndReasons.HostRestart, byId["vs_connecting"].EndReason);
        Assert.Equal(T0.AddSeconds(3), byId["vs_connecting"].ClosedAt);
        Assert.Null(byId["vs_connecting"].DurationMs);
        Assert.Equal(VoiceCallEndReasons.HostRestart, byId["vs_active"].EndReason);
        Assert.Equal(T0.AddMinutes(4), byId["vs_active"].ClosedAt);
        Assert.Equal(239_000, byId["vs_active"].DurationMs);
        Assert.Equal(VoiceCallEndReasons.PeerClosed, byId["vs_done"].EndReason);
        Assert.Equal(T0.AddMinutes(2), byId["vs_done"].ClosedAt);
    }

    [Fact]
    public async Task The_list_is_scoped_ordered_limited_and_filtered_by_since()
    {
        await using var store = NewStore(out _);
        IVoiceCallRecorder recorder = store;
        for (var index = 0; index < 5; index++)
            recorder.Submit(Row($"vs_mine_{index}", "user-1", T0.AddMinutes(index)));
        recorder.Submit(Row("vs_theirs", "user-2", T0.AddMinutes(10)));
        Assert.True(await store.FlushAsync(TimeSpan.FromSeconds(10)));

        var mine = store.List("user-1", everyone: false, since: null, limit: 3);
        Assert.Equal(5, mine.Total);
        Assert.Equal(["vs_mine_4", "vs_mine_3", "vs_mine_2"], mine.Items.Select(item => item.Id));

        var recent = store.List("user-1", everyone: false, since: T0.AddMinutes(3), limit: 200);
        Assert.Equal(2, recent.Total);
        Assert.Equal(["vs_mine_4", "vs_mine_3"], recent.Items.Select(item => item.Id));

        // An offset other than UTC means the same instant.
        var offset = store.List("user-1", everyone: false, since: T0.AddMinutes(3).ToOffset(TimeSpan.FromHours(2)), limit: 200);
        Assert.Equal(2, offset.Total);

        Assert.Equal(["vs_theirs"], store.List("user-2", everyone: false, since: null, limit: 200).Items.Select(item => item.Id));
        Assert.Empty(store.List(null, everyone: false, since: null, limit: 200).Items);
        Assert.Equal(6, store.List(null, everyone: true, since: null, limit: 200).Total);
    }

    [Fact]
    public void The_serialized_record_has_exactly_the_contract_members_nulls_included()
    {
        var record = VoiceCallRecord.From(Row("vs_1", "user-1", T0));
        foreach (var options in new[]
        {
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            },
            new JsonSerializerOptions(),
        })
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(record, options));
            Assert.Equal(
                ["id", "provider", "model", "isRoom", "discussionId", "originApp", "status", "createdAt", "connectedAt",
                    "closedAt", "durationMs", "endReason", "errorCode", "delegationCount"],
                json.RootElement.EnumerateObject().Select(property => property.Name));
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("closedAt").ValueKind);
            Assert.EndsWith("+00:00", json.RootElement.GetProperty("createdAt").GetString());
        }
    }

    [Fact]
    public void A_fresh_and_a_migrated_database_have_the_same_call_table()
    {
        var fresh = Path.Combine(_directory, "fresh.db");
        using (var db = new RedComputeDbContext(fresh))
        {
            db.Database.EnsureCreated();
            db.MigrateSchema();
        }
        var migrated = Path.Combine(_directory, "migrated.db");
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={migrated}"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = "CREATE TABLE Jobs (Id TEXT PRIMARY KEY, CapabilitySlug TEXT NOT NULL DEFAULT '', ProviderName TEXT NOT NULL DEFAULT '', Status TEXT NOT NULL DEFAULT 'Queued', QueuedAt TEXT NOT NULL DEFAULT '', StartedAt TEXT, CompletedAt TEXT, InputJson TEXT)";
            create.ExecuteNonQuery();
        }
        using (var db = new RedComputeDbContext(migrated)) db.MigrateSchema();

        Assert.Equal(Columns(fresh), Columns(migrated));
        Assert.Contains("LastActivityAt:TEXT:1", Columns(migrated));

        static List<string> Columns(string path)
        {
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name || ':' || type || ':' || \"notnull\" FROM pragma_table_info('VoiceCalls') ORDER BY name";
            using var reader = command.ExecuteReader();
            var columns = new List<string>();
            while (reader.Read()) columns.Add(reader.GetString(0));
            return columns;
        }
    }

    // ---- the route ----

    [Fact]
    public async Task The_list_route_sits_beside_the_existing_voice_routes_and_scopes_to_the_caller()
    {
        await using var store = NewStore(out _);
        IVoiceCallRecorder recorder = store;
        recorder.Submit(Row("vs_mine_old", "user-1", T0));
        recorder.Submit(Row("vs_mine_new", "user-1", T0.AddMinutes(1)));
        recorder.Submit(Row("vs_theirs", "user-2", T0.AddMinutes(2)));
        Assert.True(await store.FlushAsync(TimeSpan.FromSeconds(10)));

        var builder = WebApplication.CreateSlimBuilder();
        await using var app = builder.Build();
        var endpoints = new EndpointRegistry(app);
        VoiceSessionEndpoints.Map(endpoints, new CapabilityRegistry(), NewCoordinator(new Clock(T0), null), callRecords: store);

        var described = endpoints.GetEndpoints().Where(endpoint => endpoint.Path.StartsWith("/voice-session/")).ToList();
        var list = described.Single(endpoint => endpoint.Method == "GET" && endpoint.Path == "/voice-session/sessions");
        Assert.Contains("newest first", list.Description);
        Assert.Contains(described, endpoint => endpoint.Method == "POST" && endpoint.Path == "/voice-session/sessions");
        Assert.Contains(described, endpoint => endpoint.Method == "GET" && endpoint.Path == "/voice-session/sessions/{id}");
        Assert.Contains(described, endpoint => endpoint.Method == "POST" && endpoint.Path == "/voice-session/sessions/{id}/close");
        Assert.Single(RouteEndpoints(app, "/voice-session/sessions", "POST"));
        Assert.Single(RouteEndpoints(app, "/voice-session/sessions", "GET"));
        Assert.Single(RouteEndpoints(app, "/voice-session/sessions/{id}", "GET"));
        // The literal route outranks the capability's ANY /voice-session/{**path} passthrough.
        var get = Assert.Single(RouteEndpoints(app, "/voice-session/sessions", "GET"));
        Assert.True(get.RoutePattern.PathSegments.Count == 2 && get.RoutePattern.Parameters.Count == 0);

        var (status, body) = await Invoke(app, "", User("user-1"));
        Assert.Equal(200, status);
        using (var json = JsonDocument.Parse(body))
        {
            Assert.Equal(2, json.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(["vs_mine_new", "vs_mine_old"],
                json.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()));
        }

        (status, body) = await Invoke(app, "?limit=1&since=2026-12-21T09:00:00Z", User("user-1"));
        using (var json = JsonDocument.Parse(body))
        {
            Assert.Equal(2, json.RootElement.GetProperty("total").GetInt32());
            Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
        }

        (status, body) = await Invoke(app, "", User("user-2"));
        Assert.Contains("vs_theirs", body);
        Assert.DoesNotContain("vs_mine", body);

        (status, body) = await Invoke(app, "", new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "service:redleaf"), new Claim("client_id", "redleaf"), new Claim("compute_provenance", "true")], "signed")));
        using (var json = JsonDocument.Parse(body)) Assert.Equal(3, json.RootElement.GetProperty("total").GetInt32());

        Assert.Equal(400, (await Invoke(app, "?limit=0", User("user-1"))).Status);
        Assert.Equal(400, (await Invoke(app, "?since=yesterday", User("user-1"))).Status);
    }

    [Fact]
    public async Task Without_a_store_the_list_route_says_so()
    {
        var builder = WebApplication.CreateSlimBuilder();
        await using var app = builder.Build();
        VoiceSessionEndpoints.Map(new EndpointRegistry(app), new CapabilityRegistry(), NewCoordinator(new Clock(T0), null));
        Assert.Equal(503, (await Invoke(app, "", User("user-1"))).Status);
    }

    // ---- helpers ----

    private static ClaimsPrincipal User(string id) => new(new ClaimsIdentity([new Claim("sub", id)], "signed"));

    private static IEnumerable<RouteEndpoint> RouteEndpoints(WebApplication app, string pattern, string method)
        => ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText == pattern
                && endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(method) == true);

    private static async Task<(int Status, string Body)> Invoke(WebApplication app, string query, ClaimsPrincipal user)
    {
        var endpoint = RouteEndpoints(app, "/voice-session/sessions", "GET").Single();
        var context = new DefaultHttpContext { RequestServices = app.Services, User = user };
        context.SetEndpoint(endpoint);
        context.Request.Method = "GET";
        context.Request.QueryString = new QueryString(query);
        context.Request.Query = new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query));
        var response = new MemoryStream();
        context.Response.Body = response;
        await endpoint.RequestDelegate!(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
    }

    private VoiceCallRecordStore NewStore(out string database)
    {
        Directory.CreateDirectory(_directory);
        database = Path.Combine(_directory, "jobs.db");
        using (var db = new RedComputeDbContext(database))
        {
            db.Database.EnsureCreated();
            db.MigrateSchema();
        }
        var path = database;
        return new VoiceCallRecordStore(() => new RedComputeDbContext(path), _ => { });
    }

    private static VoiceCallRow Row(string id, string? userId, DateTimeOffset createdAt,
        string status = VoiceCallStatuses.Connecting, DateTimeOffset? connectedAt = null, DateTimeOffset? closedAt = null,
        string? endReason = null, DateTimeOffset? lastActivityAt = null) => new()
    {
        Id = id,
        UserId = userId,
        Provider = "voice-pipeline",
        Model = "fixture-model",
        DiscussionId = "discussion-1",
        OriginApp = "nova",
        Status = status,
        CreatedAt = createdAt,
        ConnectedAt = connectedAt,
        ClosedAt = closedAt,
        LastActivityAt = lastActivityAt ?? closedAt ?? connectedAt ?? createdAt,
        EndReason = endReason,
    };

    private static (VoiceSessionCoordinator, FakeVoiceProvider, CapturingRecorder) NewCall(Clock clock,
        FakeVoiceProvider? provider = null)
    {
        var records = new CapturingRecorder();
        return (NewCoordinator(clock, records), provider ?? new FakeVoiceProvider(), records);
    }

    private static VoiceSessionCoordinator NewCoordinator(Clock clock, IVoiceCallRecorder? records)
        => new(new HttpClient(new OkHandler()), (_, _) => { }, "http://127.0.0.1:18804",
            watchdogInterval: TimeSpan.FromHours(1), utcNow: clock.Read)
        { Records = records };

    private static VoiceSessionStart Start() => new(
        "offer", "gpt-live-1", "marin", "Be Nova.", "discussion-1", "ai-session-1",
        new JobProvenance(
            JobProvenance.CurrentSchemaVersion,
            new JobOrigin("redleaf", new JobAppReference("app", "nova", null, "Nova"),
                new JobEntrypoint("http", "/voice", "POST")),
            new JobActor("agent", "Nova", EntityId: "agent-1"),
            new JobBeneficiary("user", "user-1", "Laurent"),
            [new JobContextReference("discussion", "discussion-1")],
            new JobTrace(), JobProvenanceAssurance.Verified, T0));

    private sealed class Clock(DateTimeOffset now)
    {
        public DateTimeOffset Now { get; set; } = now;
        public bool FailNextRead { get; set; }

        public DateTimeOffset Read()
        {
            if (FailNextRead)
            {
                FailNextRead = false;
                throw new InvalidOperationException("simulated watchdog failure");
            }
            return Now;
        }
    }

    internal sealed class CapturingRecorder : IVoiceCallRecorder
    {
        public List<(VoiceCallRow Row, bool Announce)> Rows { get; } = [];

        public void Submit(VoiceCallRow row, bool announce)
        {
            lock (Rows) Rows.Add((row, announce));
        }

        public List<(VoiceCallRow Row, bool Announce)> All(string id)
        {
            lock (Rows) return Rows.Where(item => item.Row.Id == id).ToList();
        }

        public VoiceCallRow Single(string id) => Assert.Single(All(id)).Row;
        public VoiceCallRow Last(string id) => All(id)[^1].Row;
        public List<VoiceCallRow> Ended(string id)
            => All(id).Select(item => item.Row).Where(row => VoiceCallStatuses.IsTerminal(row.Status)).ToList();
        public VoiceCallRow Terminal(string id) => Assert.Single(Ended(id));
    }

    private sealed class ThrowingRecorder : IVoiceCallRecorder
    {
        public void Submit(VoiceCallRow row, bool announce) => throw new InvalidOperationException("recorder down");
    }

    private sealed class FakeVoiceProvider : IVoiceSessionProvider
    {
        private Func<VoiceProviderEvent, Task>? _events;
        public string VoiceProviderId => "fake-live";
        public string DefaultModel => "fake-model";
        public string DefaultVoice => "fake-voice";
        public Exception? CreateFailure { get; init; }
        public Exception? CloseFailure { get; init; }
        public bool EmitClosedOnClose { get; init; }
        public int CloseCount { get; private set; }

        public Task<VoiceSessionCreateResult> CreateVoiceSessionAsync(VoiceSessionCreateRequest request,
            Func<VoiceProviderEvent, Task> onEvent, CancellationToken ct)
        {
            if (CreateFailure is not null) throw CreateFailure;
            _events = onEvent;
            return Task.FromResult(new VoiceSessionCreateResult("provider-1", "answer"));
        }

        public Task SendDelegationUpdateAsync(string providerSessionId, string delegationId,
            VoiceDelegationUpdate update, CancellationToken ct) => Task.CompletedTask;

        public async Task CloseVoiceSessionAsync(string providerSessionId, CancellationToken ct)
        {
            CloseCount++;
            if (CloseFailure is not null) throw CloseFailure;
            if (EmitClosedOnClose) await Emit(new("session.closed", "closed-on-close"));
        }

        public Task Emit(VoiceProviderEvent evt) => _events!(evt);
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
