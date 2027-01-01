using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RedBamboo.AppHost.Auth;
using RedBamboo.AppHost.WebSockets;
using RedCompute.App.Services;
using RedCompute.App.Services.CacheKeepWarm;
using RedCompute.App.Services.Jobs;
using RedCompute.App.Data;
using Microsoft.EntityFrameworkCore;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class SessionRecoveryTests
{
    [Theory]
    [InlineData("maintenance_restart")]
    [InlineData("orphaned_on_restart")]
    [InlineData("idle_timeout")]
    [InlineData("idle_ttl_expired")]
    public async Task Accepted_pending_input_survives_reopen_and_delivers_once_without_second_message(string reason)
    {
        using var f = new Fixture(reason);
        var accepted = await f.Store.EnqueueAsync(f.Submission());
        f.Store = new(f.Config, f.Attachments);
        var queue = f.Service();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => queue.ProcessSessionAsync("session", default)));
        await queue.ProcessSessionAsync("session", default);
        Assert.Equal(1, f.Runtime.Resumes); Assert.Equal(1, f.Runtime.Deliveries);
        Assert.Equal(2, f.AuthorityReads);
        Assert.True(f.Runtime.ResumeHadFreshIdentity); Assert.True(f.Runtime.DeliveryHadFreshIdentity);
        var item = await f.Store.GetAsync("session", accepted.Item.Id, "owner");
        Assert.Equal(SessionInputQueueState.Delivered, item!.State);
        Assert.Equal("prompt", item.DeliveredMessageUid);
        Assert.Null(SessionScratch.Environment(null));
    }

    [Theory]
    [InlineData("user_stopped")]
    [InlineData("usage_limit")]
    [InlineData("terminated")]
    public async Task Other_stops_never_auto_resume(string reason)
    {
        using var f = new Fixture(reason); await f.Store.EnqueueAsync(f.Submission());
        await f.Service().ProcessSessionAsync("session", default);
        Assert.Equal(0, f.Runtime.Resumes); Assert.Equal(0, f.AuthorityReads);
    }

    [Theory]
    [InlineData("recovery_owner_changed", false)]
    [InlineData("recovery_agent_revoked", false)]
    [InlineData("recovery_permission_revoked", false)]
    [InlineData("recovery_host_not_ready", true)]
    public async Task Authority_blocks_are_visible_durable_and_back_off_without_provider_attempts(string error, bool transient)
    {
        using var f = new Fixture("maintenance_restart");
        var item = (await f.Store.EnqueueAsync(f.Submission())).Item;
        f.Authority = (_, _, _) => Task.FromResult(new SessionRecoveryAuthority(null, error, transient));
        var service = f.Service();
        await service.ProcessSessionAsync("session", default); await service.ProcessSessionAsync("session", default);
        var pending = (await f.Store.GetAsync("session", item.Id, "owner"))!;
        Assert.Equal(SessionInputQueueState.Pending, pending.State); Assert.Equal(0, pending.AttemptCount);
        Assert.Equal(error, (await service.GetSummaryAsync("session", "owner")).ErrorCode);
        Assert.True(pending.NextAttemptAt > DateTimeOffset.UtcNow);
        Assert.Equal(0, f.Runtime.Resumes); Assert.Equal(0, f.Runtime.Deliveries);
    }

    [Fact]
    public async Task A_cache_refresh_runs_with_the_authority_of_the_input_the_session_last_ran_for()
    {
        using var f = new Fixture("idle_timeout");
        var service = f.Service();
        ICacheKeepWarmSessions sessions = service;
        Assert.Null(await sessions.ReadAuthorityAsync("session", default)); // It never ran for anybody.

        var item = (await f.Store.EnqueueAsync(f.Submission())).Item;
        Assert.True(await sessions.IsClaimedAsync("session", default));
        Assert.Null(await sessions.ReadAuthorityAsync("session", default));
        await service.ProcessSessionAsync("session", default);
        Assert.False(await sessions.IsClaimedAsync("session", default));

        var asked = new List<string>();
        var fresh = f.Fresh(); // Every call mints another token.
        f.Authority = (_, queued, _) => { asked.Add(queued.Id); return Task.FromResult(fresh); };
        var authority = await sessions.ReadAuthorityAsync("session", default);
        Assert.Equal([item.Id], asked);
        Assert.Equal(fresh.AccessToken, authority!.Token);
        Assert.Contains(authority.Provenance.Context, reference => reference.Kind == "accepted-input" && reference.Id == item.Id);

        // Refused today, whatever it was then: no refresh.
        f.Authority = (_, _, _) => Task.FromResult(new SessionRecoveryAuthority(null, "recovery_permission_revoked", false));
        Assert.Null(await sessions.ReadAuthorityAsync("session", default));

        f.Paused = true;
        Assert.True(sessions.IsDeliveryPaused);
        await service.StopSessionAsync("session", () => Task.CompletedTask, default);
        Assert.True(await sessions.IsClaimedAsync("session", default));
    }

    [Fact]
    public async Task Maintenance_pause_and_concurrent_manual_stop_win_before_resume()
    {
        using var f = new Fixture("maintenance_restart"); await f.Store.EnqueueAsync(f.Submission());
        f.Paused = true; var service = f.Service();
        await service.ProcessSessionAsync("session", default); Assert.Equal(0, f.AuthorityReads);
        f.Paused = false;
        var entered = new TaskCompletionSource(); var release = new TaskCompletionSource();
        f.Authority = async (_, _, _) => { entered.SetResult(); await release.Task; return f.Fresh(); };
        var processing = service.ProcessSessionAsync("session", default); await entered.Task;
        var stopping = service.StopSessionAsync("session", () => { f.Runtime.Info.StopReason = "user_stopped"; return Task.CompletedTask; }, default);
        release.SetResult(); await Task.WhenAll(processing, stopping);
        Assert.Equal(0, f.Runtime.Resumes); Assert.Equal(0, f.Runtime.Deliveries);
    }

    [Fact]
    public async Task Revocation_after_startup_keeps_accepted_input_pending()
    {
        using var f = new Fixture("maintenance_restart"); await f.Store.EnqueueAsync(f.Submission());
        var calls = 0;
        f.Authority = (_, _, _) => Task.FromResult(++calls == 1 ? f.Fresh() : new(null, "recovery_permission_revoked", false));
        await f.Service().ProcessSessionAsync("session", default);
        Assert.Equal(1, f.Runtime.Resumes); Assert.Equal(0, f.Runtime.Deliveries);
        Assert.Equal("recovery_permission_revoked", (await f.Store.GetHeadAsync("session"))!.ErrorCode);
    }

    [Fact]
    public async Task Busy_retry_keeps_recovery_authorization_requirement_across_reopen()
    {
        using var f = new Fixture("maintenance_restart");
        var item = (await f.Store.EnqueueAsync(f.Submission())).Item;
        f.Runtime.Result = SessionInputDeliveryResult.Busy();
        var service = f.Service();
        await service.ProcessSessionAsync("session", default);
        f.Store = new(f.Config, f.Attachments);
        Assert.True(await f.Store.RequiresRecoveryAsync(item.Id, default));
        f.Runtime.Info.Status = SessionStatus.Idle;
        f.Authority = (_, _, _) => Task.FromResult(new SessionRecoveryAuthority(null, "recovery_permission_revoked", false));
        await f.Service().ProcessSessionAsync("session", default);
        Assert.Equal(1, f.Runtime.Deliveries);
        Assert.Equal("recovery_permission_revoked", (await f.Store.GetHeadAsync("session"))!.ErrorCode);
    }

    [Theory]
    [InlineData(SessionStatus.Idle)]
    [InlineData(SessionStatus.Starting)]
    public async Task Provider_resume_and_later_delivery_start_only_one_real_job_invocation(SessionStatus resumedStatus)
    {
        using var f = new Fixture("maintenance_restart");
        var dbPath = Path.Combine(f.Root, "jobs.db");
        RedComputeDbContext Db() => new(dbPath);
        using (var db = Db()) db.Database.EnsureCreated();
        var jobs = new JobTrackingService(Db);
        var submission = f.Submission();
        var job = jobs.CreateJob(new JobSubmission("ai-session", "test", "{}", submission.Provenance));
        f.Jobs = jobs; f.Runtime.Info.JobId = job.Id; f.Runtime.ResumedStatus = resumedStatus;
        f.Runtime.OnResume = p => jobs.StartInvocation(job.Id, p, JobEventKind.Resumed);
        await f.Store.EnqueueAsync(submission);
        var service = f.Service(); await service.ProcessSessionAsync("session", default);
        if (resumedStatus == SessionStatus.Starting) { f.Runtime.Info.Status = SessionStatus.Idle; await service.ProcessSessionAsync("session", default); }
        Assert.Single(jobs.GetJobEvents(job.Id), e => e.Kind == JobEventKind.Resumed);
        Assert.Equal(1, f.Runtime.Deliveries);
    }

    [Fact]
    public async Task Busy_batch_retains_recovery_requirement_when_original_head_is_cancelled()
    {
        using var f = new Fixture("maintenance_restart");
        var first = (await f.Store.EnqueueAsync(f.Submission())).Item;
        var second = (await f.Store.EnqueueAsync(f.Submission("second"))).Item;
        f.Runtime.Result = SessionInputDeliveryResult.Busy();
        var service = f.Service();
        await service.ProcessSessionAsync("session", default);
        Assert.True(await f.Store.RequiresRecoveryAsync(second.Id, default));
        await service.CancelAsync("session", first.Id, "owner", default);
        f.Runtime.Info.Status = SessionStatus.Idle;
        f.Authority = (_, _, _) => Task.FromResult(new SessionRecoveryAuthority(null, "recovery_permission_revoked", false));
        await service.ProcessSessionAsync("session", default);
        Assert.Equal(1, f.Runtime.Deliveries);
        Assert.Equal("recovery_permission_revoked", (await f.Store.GetHeadAsync("session"))!.ErrorCode);
    }

    [Theory]
    [InlineData("valid", null)]
    [InlineData("wrong_owner", "recovery_identity_invalid")]
    [InlineData("wrong_item", "recovery_identity_invalid")]
    [InlineData("wrong_actor", "recovery_identity_invalid")]
    [InlineData("unsigned", "recovery_identity_invalid")]
    [InlineData("external", "recovery_host_untrusted")]
    public async Task Recovery_transport_accepts_only_signed_exact_child_from_loopback(string variant, string? error)
    {
        using var f = new Fixture("maintenance_restart");
        var actorId = Guid.NewGuid().ToString();
        var submission = f.Submission();
        submission = submission with { Provenance = submission.Provenance with { Actor = submission.Provenance.Actor with { EntityId = actorId } } };
        var item = (await f.Store.EnqueueAsync(submission)).Item;
        var options = new JwtOptions { SigningKey = "recovery-transport-test-secret-1234567890123456789" };
        var jwt = new JwtService(options);
        var identity = new ExecutionIdentity(1, Guid.NewGuid().ToString(), new("nova", "Nova"),
            new("agent", "nova", "Nova", variant == "wrong_actor" ? Guid.NewGuid().ToString() : actorId),
            new("user", variant == "wrong_owner" ? "other" : "owner"),
            [new("accepted-input-recovery", variant == "wrong_item" ? "other" : item.Id, Route: item.MessageUid), new("ai-session", "session")]);
        var token = variant == "unsigned" ? "invalid" : new ExecutionTokenIssuer(jwt, options)
            .Issue(identity, new ExecutionPrincipal(identity.Beneficiary.Id!, "owner@test", "Owner", ["operator"])).AccessToken;
        var handler = new RecoveryHandler(token);
        using var http = new HttpClient(handler) { BaseAddress = new Uri(variant == "external" ? "https://example.com/" : "http://127.0.0.1:1234/") };
        var reader = new RedLeafSessionReader(http, null!, jwt);
        var authority = await reader.RecoverAuthorityAsync(f.Runtime.Info, item, default);
        Assert.Equal(error, authority.ErrorCode);
        Assert.Equal(error is null, authority.AccessToken is not null);
        Assert.Equal(variant == "external" ? 0 : 1, handler.Calls);
    }

    [Theory]
    [InlineData("discussion", true)]
    [InlineData("different-discussion", false)]
    public async Task Native_plan_renewal_derives_only_the_same_scoped_Claude_child(string returnedDiscussion, bool allowed)
    {
        using var f = new Fixture("maintenance_restart");
        var session = new UnifiedSessionInfo
        {
            Id = f.Runtime.Info.Id, Provider = "claude-code", ProjectName = "Test", ProjectPath = ".", UserId = "owner",
        };
        var agent = Guid.NewGuid().ToString();
        var submission = f.Submission();
        submission = submission with { Provenance = submission.Provenance with
        {
            Actor = submission.Provenance.Actor with { EntityId = agent },
            Context = [new("discussion", "discussion")],
        } };
        var item = (await f.Store.EnqueueAsync(submission)).Item;
        var options = new JwtOptions { SigningKey = "native-claude-recovery-test-secret-1234567890123456789" };
        var jwt = new JwtService(options);
        var issuer = new ExecutionTokenIssuer(jwt, options);
        var parent = new ExecutionIdentity(1, Guid.NewGuid().ToString(), new("nova", "Nova"),
            new("agent", "nova", "Nova", agent), new("user", "owner"),
            [new("discussion", returnedDiscussion), new("session", "previous"),
                new("ai-session", item.SessionId), new("accepted-input-recovery", item.Id, Route: item.MessageUid)]);
        var signed = issuer.Issue(parent, new ExecutionPrincipal("owner", "owner@test", "Owner", ["operator"]));
        using var http = new HttpClient(new RecoveryHandler(signed.AccessToken)) { BaseAddress = new Uri("http://127.0.0.1:1234/") };
        var reader = new RedLeafSessionReader(http, null!, jwt);
        var result = await reader.RecoverNativeMcpAuthorityAsync(session, item, issuer, TimeSpan.FromMinutes(5), default);
        if (!allowed)
        {
            Assert.Null(result.AccessToken);
            Assert.Equal("native_mcp_recovery_scope_invalid", result.ErrorCode);
            return;
        }
        var principal = jwt.ValidateToken(result.AccessToken!);
        Assert.True(ExecutionIdentityClaims.TryRead(principal!, out var child, out _));
        Assert.NotNull(child);
        Assert.Equal(parent.ExecutionId, child.ParentExecutionId);
        Assert.Equal(parent.App, child.App);
        Assert.Equal(parent.Actor, child.Actor);
        Assert.Equal(parent.Beneficiary, child.Beneficiary);
        Assert.Equal(new[] { "operator" }, ExecutionIdentityClaims.ReadRoles(principal!));
        Assert.Equal("session", Assert.Single(child.Context, r => r.Kind == "session").Id);
        Assert.Equal("claude-code", child.Context.Last(r => r.Kind == "ai-session-provider").Id);
        Assert.Equal(item.Id, Assert.Single(child.Context, r => r.Kind == "accepted-input-recovery").Id);
    }

    // Replay of q_1d499357f4c748029cca53d41c6eca35 (2026-11-16): input the owner typed into Code's
    // composer is stored with the Code app as actor. Its recovery identity is that same app actor.
    [Theory]
    [InlineData("valid", null)]
    [InlineData("agent_minted_for_app_input", "recovery_identity_invalid")]
    [InlineData("other_app_actor", "recovery_identity_invalid")]
    [InlineData("wrong_entity", "recovery_identity_invalid")]
    [InlineData("user_actor", "recovery_identity_invalid")]
    public async Task Recovery_transport_accepts_the_app_actor_that_queued_owner_typed_input(string variant, string? error)
    {
        using var f = new Fixture("maintenance_restart");
        var codeId = Guid.NewGuid().ToString();
        var submission = f.Submission();
        submission = submission with { Provenance = submission.Provenance with {
            Origin = submission.Provenance.Origin with { App = new("app", "codered", codeId, "Code") },
            Actor = new("app", "Code", codeId, "codered"),
            Context = [new("browser"), new("execution", Guid.NewGuid().ToString())],
            Cause = "beneficiary" } };
        var item = (await f.Store.EnqueueAsync(submission)).Item;
        var options = new JwtOptions { SigningKey = "recovery-transport-test-secret-1234567890123456789" };
        var jwt = new JwtService(options);
        ExecutionActorIdentity actor = variant switch
        {
            "agent_minted_for_app_input" => new("agent", "nova", "Nova", codeId),
            "other_app_actor" => new("app", "nova", "Nova", codeId),
            "wrong_entity" => new("app", "codered", "Code", Guid.NewGuid().ToString()),
            "user_actor" => new("user", "owner", "Owner", codeId),
            _ => new("app", "codered", "Code", codeId),
        };
        var identity = new ExecutionIdentity(1, Guid.NewGuid().ToString(), new("codered", "Code", codeId), actor,
            new("user", "owner"),
            [new("browser"), new("accepted-input-recovery", item.Id, Route: item.MessageUid), new("ai-session", "session")],
            item.Provenance.Context.First(c => c.Kind == "execution").Id);
        var token = new ExecutionTokenIssuer(jwt, options)
            .Issue(identity, new ExecutionPrincipal("owner", "owner@test", "Owner", ["operator"])).AccessToken;
        using var http = new HttpClient(new RecoveryHandler(token)) { BaseAddress = new Uri("http://127.0.0.1:1234/") };
        var authority = await new RedLeafSessionReader(http, null!, jwt).RecoverAuthorityAsync(f.Runtime.Info, item, default);
        Assert.Equal(error, authority.ErrorCode);
        Assert.Equal(error is null, authority.AccessToken is not null);
    }

    private sealed class RecoveryHandler(string token) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("/api/auth/session-recovery-token", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(new { accessToken = token })) });
        }
    }

    [Fact]
    public async Task Later_fifo_scope_still_requires_current_authority_after_first_recovery()
    {
        using var f = new Fixture("maintenance_restart");
        await f.Store.EnqueueAsync(f.Submission());
        var later = f.Submission("later");
        later = later with { Provenance = later.Provenance with { Actor = later.Provenance.Actor with { EntityId = Guid.NewGuid().ToString() } } };
        var second = (await f.Store.EnqueueAsync(later)).Item;
        var service = f.Service(); await service.ProcessSessionAsync("session", default);
        Assert.True(await f.Store.RequiresRecoveryAsync(second.Id, default));
        f.Runtime.Info.Status = SessionStatus.Idle;
        f.Authority = (_, _, _) => Task.FromResult(new SessionRecoveryAuthority(null, "recovery_agent_revoked", false));
        await service.ProcessSessionAsync("session", default);
        Assert.Equal(1, f.Runtime.Deliveries);
        Assert.Equal("recovery_agent_revoked", (await f.Store.GetHeadAsync("session"))!.ErrorCode);
    }

    // Events from one caller now share a scope, so a caller admitting the next event recovers and
    // authorizes the events it queued before the restart, exactly as it does for ordinary messages.
    [Fact]
    public async Task Caller_recovery_matches_queued_events_by_their_shared_scope()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var earlier = (await f.Store.EnqueueAsync(f.EventSubmission("event-1"))).Item;
        var service = f.Service();

        var admitted = await service.AdmitWithCallerAsync(f.EventSubmission("event-2"), f.Fresh().AccessToken!, default);

        Assert.Equal(0, f.AuthorityReads);
        Assert.Equal(1, f.Runtime.Resumes); Assert.Equal(1, f.Runtime.Deliveries);
        Assert.Equal("delivered", admitted.Disposition);
        foreach (var id in new[] { earlier.Id, admitted.Item.Id })
        {
            var item = await f.Store.GetAsync("session", id, "owner");
            Assert.Equal(SessionInputQueueState.Delivered, item!.State);
            Assert.Equal("event-1", item.DeliveredMessageUid);
        }
    }

    [Fact]
    public async Task Event_caller_does_not_recover_an_ordinary_message_queued_ahead_of_it()
    {
        using var f = new SessionRecoveryTests.Fixture("maintenance_restart");
        var message = (await f.Store.EnqueueAsync(f.Submission("message-1"))).Item;
        var service = f.Service();

        var admitted = await service.AdmitWithCallerAsync(f.EventSubmission("event-1"), f.Fresh().AccessToken!, default);

        // Different scope: the head needs its own recovery authority and delivers alone.
        Assert.True(f.AuthorityReads > 0);
        Assert.Equal(1, f.Runtime.Deliveries);
        Assert.Equal(SessionInputQueueState.Delivered, (await f.Store.GetAsync("session", message.Id, "owner"))!.State);
        Assert.Equal(SessionInputQueueState.Pending, (await f.Store.GetAsync("session", admitted.Item.Id, "owner"))!.State);
    }

    [Fact]
    public async Task Expired_uncertain_delivery_lease_is_never_resumed_or_replayed()
    {
        using var f = new Fixture("orphaned_on_restart"); await f.Store.EnqueueAsync(f.Submission());
        await f.Store.ClaimBatchAsync("session", "dead-process", TimeSpan.FromSeconds(-1));
        await f.Store.RecoverExpiredLeasesAsync();
        await f.Service().ProcessSessionAsync("session", default);
        var head = await f.Store.GetHeadAsync("session");
        Assert.Equal("delivery_outcome_unknown", head!.ErrorCode);
        Assert.Equal(0, f.Runtime.Resumes); Assert.Equal(0, f.Runtime.Deliveries);
    }

    [Theory]
    [InlineData("unknown", "deployment_target_unknown")]
    [InlineData("pending", "deployment_target_pending")]
    [InlineData("failed", "deployment_target_failed")]
    public async Task Exact_deployment_target_gates_recovery(string state, string error)
    {
        using var f = new Fixture("maintenance_restart");
        var target = new DeploymentVerificationTarget("redleaf", "run-one");
        await f.Store.EnqueueAsync(f.Submission() with { MetadataJson = DeploymentVerificationTarget.WithMetadata(null, target) });
        f.TargetState = new(state, error);
        await f.Service().ProcessSessionAsync("session", default);
        Assert.Equal(0, f.Runtime.Resumes); Assert.Equal(0, f.AuthorityReads);
        var head = await f.Store.GetHeadAsync("session");
        Assert.Equal(0, head!.AttemptCount); Assert.Equal(error, head.ErrorCode);
    }

    [Fact]
    public async Task Explicit_supersession_preserves_audit_and_rejects_ordinary_or_attempted_input()
    {
        using var f = new Fixture("maintenance_restart");
        var target = new DeploymentVerificationTarget("redleaf", "run-one");
        var replacement = new DeploymentVerificationTarget("redleaf", "run-two");
        var input = (await f.Store.EnqueueAsync(f.Submission() with { MetadataJson = DeploymentVerificationTarget.WithMetadata(null, target) })).Item;
        var service = f.Service();
        Assert.Null(await service.SupersedeVerificationAsync("session", input.Id, "other-owner", target, replacement, default));
        var cancelled = await service.SupersedeVerificationAsync("session", input.Id, "owner", target, replacement, default);
        Assert.Equal(SessionInputQueueState.Cancelled, cancelled!.State);
        Assert.Equal("deployment_target_superseded", cancelled.ErrorCode); Assert.Contains("run-two", cancelled.ErrorMessage);
        Assert.Equal(target, DeploymentVerificationTarget.FromMetadata(cancelled.MetadataJson));
        await f.Store.CleanupTerminalAsync(TimeSpan.FromSeconds(-1));
        Assert.Equal("deployment_target_superseded", (await f.Store.GetAsync("session", input.Id, "owner"))!.ErrorCode);
        var ordinary = (await f.Store.EnqueueAsync(f.Submission("ordinary"))).Item;
        await Assert.ThrowsAsync<SessionInputQueueStoreException>(() => service.SupersedeVerificationAsync("session", ordinary.Id, "owner", target, replacement, default));
        await f.Store.CancelAsync("session", ordinary.Id, "owner");
        var attempted = (await f.Store.EnqueueAsync(f.Submission("attempted") with { MetadataJson = DeploymentVerificationTarget.WithMetadata(null, target) })).Item;
        var batch = await f.Store.ClaimBatchAsync("session", "provider", TimeSpan.FromMinutes(1));
        await f.Store.RequeueBusyAsync(batch);
        await Assert.ThrowsAsync<SessionInputQueueStoreException>(() => service.SupersedeVerificationAsync("session", attempted.Id, "owner", target, replacement, default));
    }

    [Theory]
    [InlineData("maintenance_restart")]
    [InlineData("orphaned_on_restart")]
    [InlineData("idle_timeout")]
    public async Task An_empty_queue_on_a_checkpointed_session_reports_nothing_blocked(string reason)
    {
        using var f = new Fixture(reason);
        var service = f.Service();

        var idle = await service.GetSummaryAsync("session", "owner");
        Assert.Equal("empty", idle.State);
        Assert.Null(idle.BlockedReason);

        // Waiting input still names what it waits for.
        await f.Store.EnqueueAsync(f.Submission());
        var waiting = await service.GetSummaryAsync("session", "owner");
        Assert.Equal("waiting_for_session", waiting.State);
        Assert.Equal(reason, waiting.BlockedReason);
    }

    [Theory]
    [InlineData("user_stopped")]
    [InlineData("project_path_missing")]
    public async Task An_empty_queue_on_a_session_that_will_not_resume_keeps_its_stop_reason(string reason)
    {
        using var f = new Fixture(reason);

        var summary = await f.Service().GetSummaryAsync("session", "owner");

        Assert.Equal("empty", summary.State);
        Assert.Equal(reason, summary.BlockedReason);
    }

    [Fact]
    public async Task Cancelled_or_failed_stop_does_not_leave_hidden_intent_and_failed_resume_retains_real_stop()
    {
        using var f = new Fixture("maintenance_restart");
        f.Runtime.Info.Status = SessionStatus.Idle;
        await f.Store.EnqueueAsync(f.Submission());
        var service = f.Service();
        var entered = new TaskCompletionSource(); var release = new TaskCompletionSource();
        var held = service.WithSessionLockAsync("session", async () => { entered.SetResult(); await release.Task; });
        await entered.Task;
        using var cancel = new CancellationTokenSource();
        var stopping = service.StopSessionAsync("session", () => Task.CompletedTask, cancel.Token);
        cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping);
        release.SetResult(); await held;
        Assert.Equal("ready", (await service.GetSummaryAsync("session", "owner")).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopSessionAsync("session", () => throw new InvalidOperationException(), default));
        Assert.Equal("ready", (await service.GetSummaryAsync("session", "owner")).State);
        await service.StopSessionAsync("session", () => Task.CompletedTask, default);
        Assert.False(await service.ExplicitResumeAsync("session", () => Task.FromResult(false), default));
        Assert.Equal("user_stopped", (await service.GetSummaryAsync("session", "owner")).BlockedReason);
        await service.ProcessSessionAsync("session", default); Assert.Equal(0, f.Runtime.Deliveries);
        Assert.True(await service.ExplicitResumeAsync("session", () => Task.FromResult(true), default));
        await service.ProcessSessionAsync("session", default); Assert.Equal(1, f.Runtime.Deliveries);
    }

    [Fact]
    public async Task Recovery_refreshes_expired_startup_service_header_for_each_request()
    {
        using var f = new Fixture("maintenance_restart");
        var item = (await f.Store.EnqueueAsync(f.Submission())).Item;
        const string key = "recovery-service-refresh-secret-1234567890123456789";
        var options = new JwtOptions { SigningKey = key, ClockSkew = TimeSpan.Zero };
        var jwt = new JwtService(options);
        var credentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(key)), Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);
        var expired = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
            options.Issuer, options.Audience, [new System.Security.Claims.Claim("sub", "service:redcompute"), new System.Security.Claims.Claim("client_id", "redcompute")],
            DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow.AddMinutes(-1), credentials));
        Assert.Null(jwt.ValidateToken(expired));
        var identity = new ExecutionIdentity(1, Guid.NewGuid().ToString(), new("nova", "Nova"), new("agent", "nova", "Nova"), new("user", "owner"),
            [new("accepted-input-recovery", item.Id, Route: item.MessageUid), new("ai-session", "session")]);
        var child = new ExecutionTokenIssuer(jwt, options).Issue(identity, new ExecutionPrincipal("owner", "owner@test", "Owner", ["operator"])).AccessToken;
        var calls = 0;
        using var http = new HttpClient(new TransportHandler(request => {
            var token = request.Headers.Authorization!.Parameter;
            Assert.True(token != expired); var service = jwt.ValidateToken(token!); Assert.NotNull(service);
            Assert.Equal("service:redcompute", service!.FindFirst("sub")!.Value); Assert.Equal("redcompute", service.FindFirst("client_id")!.Value);
            calls++; return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { accessToken = child })) });
        })) { BaseAddress = new Uri("http://127.0.0.1:1234/") };
        http.DefaultRequestHeaders.Authorization = new("Bearer", expired);
        var reader = new RedLeafSessionReader(http, null!, jwt);
        Assert.Null((await reader.RecoverAuthorityAsync(f.Runtime.Info, item, default)).ErrorCode);
        Assert.Null((await reader.RecoverAuthorityAsync(f.Runtime.Info, item, default)).ErrorCode);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Production_recovery_http_rejects_redirect_instead_of_following_credentials()
    {
        using var f = new Fixture("maintenance_restart"); var item = (await f.Store.EnqueueAsync(f.Submission())).Item;
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start(); var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () => {
            using var connection = await listener.AcceptTcpClientAsync();
            using var stream = connection.GetStream();
            // The request is a POST: take its whole body before answering. Closing a socket that still holds unread
            // request bytes resets the connection on Windows, and the reset can discard the 302 before the client reads it.
            var head = new List<byte>(); var one = new byte[1];
            while (!(head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
                if (await stream.ReadAsync(one) == 0) break; else head.Add(one[0]);
            var match = System.Text.RegularExpressions.Regex.Match(System.Text.Encoding.ASCII.GetString([.. head]), @"(?im)^content-length:\s*(\d+)");
            for (var left = match.Success ? int.Parse(match.Groups[1].Value) : 0; left > 0;)
            {
                var read = await stream.ReadAsync(new byte[Math.Min(left, 4096)]);
                if (read == 0) break; left -= read;
            }
            var response = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: https://example.com/credential-trap\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response); await stream.FlushAsync();
        });
        var jwt = new JwtService(new JwtOptions { SigningKey = "recovery-no-redirect-secret-1234567890123456789" });
        var reader = new RedLeafSessionReader($"http://127.0.0.1:{port}", jwt, null!, Step.Backstop);
        var authority = await Step.Await(reader.RecoverAuthorityAsync(f.Runtime.Info, item, default),
            $"RecoverAuthorityAsync to answer the 302 the stub server on port {port} sends");
        Assert.Equal("recovery_host_redirect", authority.ErrorCode); Assert.Null(authority.AccessToken);
        await server; listener.Stop();
    }
    private sealed class TransportHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    internal sealed class Fixture : IDisposable
    {
        internal readonly string Root = Path.Combine(Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(), "Nova", "46682c5a", "recovery-prevention", "test-data", Guid.NewGuid().ToString("N"));
        internal readonly RedComputeConfig Config = new();
        internal readonly InputAttachmentStore Attachments;
        internal SessionInputQueueStore Store;
        internal readonly RuntimeProvider Runtime;
        internal readonly CapabilityRegistry Registry = new();
        internal bool Paused;
        internal int AuthorityReads;
        internal IJobTracker? Jobs;
        internal DeploymentVerificationState TargetState = new("succeeded");
        internal Func<UnifiedSessionInfo, SessionInputQueueItem, CancellationToken, Task<SessionRecoveryAuthority>> Authority;
        internal Fixture(string reason)
        {
            Directory.CreateDirectory(Root);
            Attachments = new(Config, Path.Combine(Root, "bytes"), Path.Combine(Root, "input.db")); Store = new(Config, Attachments);
            var provider = DispatchProxy.Create<ITestProvider, RuntimeProvider>(); Runtime = (RuntimeProvider)(object)provider;
            Runtime.Info.StopReason = reason;
            Registry.Register("ai-session", new CapabilityDefinition { Slug = "ai-session", DisplayName = "Test" }, new CapabilityConfig(), new Dictionary<string, IBackendProvider> { ["test"] = provider }, "test");
            Authority = (_, _, _) => { AuthorityReads++; return Task.FromResult(Fresh()); };
        }
        internal SessionRecoveryAuthority Fresh()
        {
            var options = new JwtOptions { SigningKey = "recovery-provider-test-secret-1234567890123456789" };
            var identity = new ExecutionIdentity(1, Guid.NewGuid().ToString(), new("nova", "Nova"), new("agent", "nova", "Nova"), new("user", "owner"), [new("accepted-input-recovery", "q_fixture")]);
            return new(new ExecutionTokenIssuer(new(options), options).Issue(identity, new ExecutionPrincipal("owner", "owner@test", "Owner", ["operator"])).AccessToken, null, false);
        }
        internal SessionInputQueueService Service() => new(Store, Attachments, Registry, Jobs!, new WebSocketBroadcaster(), (_, _) => { },
            deliveryPaused: () => Paused, recoverAuthority: (s, q, ct) => Authority(s, q, ct), deploymentTarget: _ => TargetState);
        internal SessionInputQueueSubmission Submission(string uid = "prompt") => new("session", "owner", [new("text", uid)], uid, null,
            new(1, new("redcompute", new("app", "nova", null, "Nova"), new("http", "/accepted", "POST")), new("agent", "Nova", Id: "nova"), new("user", "owner"), [], new(), JobProvenanceAssurance.Verified, DateTimeOffset.UtcNow), SessionInputDeliveryPolicy.AfterCurrent, uid, [], uid);
        // A Nova discussion event: its own event ID and execution, the shared event route.
        internal SessionInputQueueSubmission EventSubmission(string uid)
        {
            var submission = Submission(uid);
            return submission with
            {
                IdempotencyKey = $"nova-event:{uid}",
                Provenance = submission.Provenance with
                {
                    Context =
                    [
                        new("discussion", "discussion"), new("session", "session"), new("event", uid),
                        new("origin-entrypoint", Route: "/api/apps/nova/discussions/discussion/event"),
                        new("execution", Guid.NewGuid().ToString()),
                    ],
                },
            };
        }
        public void Dispose()
        {
            ScratchDirectory.Delete(Root);
        }
    }
    public interface ITestProvider : ISessionProvider, IBackendProvider, ISessionInferenceSettings { }
    public class RuntimeProvider : DispatchProxy
    {
        internal UnifiedSessionInfo Info = new() { Id = "session", Provider = "test", ProjectName = "Test", ProjectPath = ".", UserId = "owner", Status = SessionStatus.Stopped, StoppedAt = DateTimeOffset.UtcNow };
        internal int Resumes, Deliveries, Restores, InferenceWrites, TierWrites;
        internal bool FailTierWrite;
        internal SessionCapabilities ExtraCapabilities;
        internal bool RestoreResult = true, Missing, InferenceRequiresIdle, InferenceRequiresResident;
        internal string? NativeDefaultEffort;
        internal SessionStatus ResumedStatus = SessionStatus.Idle;
        internal SessionInputDeliveryResult Result = SessionInputDeliveryResult.Accepted();
        internal Action<JobProvenance>? OnResume;
        internal Action? OnDelivery;
        internal bool ResumeHadFreshIdentity, DeliveryHadFreshIdentity;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => SessionProviderProxy.Route(method, args, InvokeProvider);

        private object? InvokeProvider(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Capabilities": return SessionCapabilities.Resume | SessionCapabilities.SendMessage | ExtraCapabilities;
                case "get_ProviderId": return Info.Provider;
                case "get_ProviderDisplayName": return Info.Provider == "test" ? "Test" : Info.Provider;
                case "get_SupportedAccessLevels": return (IReadOnlyList<string>)[SessionAccessLevels.Ask];
                case nameof(ISessionProvider.GetAvailableModels):
                    return new List<ModelInfo> { new() { Id = Info.Model ?? "model-a", Name = Info.Provider } };
                case nameof(ISessionProvider.GetSession): return Missing ? ((UnifiedSessionInfo?)null, (List<UnifiedMessageRecord>?)null) : (Info, new List<UnifiedMessageRecord>());
                case "get_RequiresIdleForInferenceChanges": return InferenceRequiresIdle;
                case "get_RequiresResidentForInferenceChanges": return InferenceRequiresResident;
                case nameof(ISessionInferenceSettings.GetInferenceOptionsAsync):
                    return Task.FromResult(new SessionInferenceOptions(Info.Model, Info.Effort, [
                        new("model-a", "Model A", "low", ["low", "high"]),
                        new("model-b", "Model B", NativeDefaultEffort is null ? "medium" : null, ["medium", "high"]),
                    ]));
                case nameof(ISessionInferenceSettings.TrySetInferenceSettingsAsync):
                    InferenceWrites++;
                    Info.Model = (string?)args![1];
                    Info.Effort = (string?)args[2] ?? NativeDefaultEffort;
                    return Task.FromResult(true);
                case nameof(ISessionInferenceSettings.TryRecordMissingQualityTier):
                    if (FailTierWrite) throw new IOException("disk");
                    TierWrites++; Info.QualityTier = (string)args![1]!; return true;
                case nameof(ISessionProvider.RestoreSession):
                    Restores++; if (RestoreResult) Info.Dismissed = false; return RestoreResult;
                case nameof(ISessionProvider.GetBackgroundTasks): return (IReadOnlyList<BackgroundTaskInfo>)[];
                case nameof(ISessionProvider.ResumeSessionAsync):
                    Resumes++; ResumeHadFreshIdentity = SessionScratch.Environment(null)?.ContainsKey("REDLEAF_EXECUTION_TOKEN") == true;
                    OnResume?.Invoke((JobProvenance)args![1]!);
                    Info.Status = ResumedStatus; Info.StopReason = null; return Task.FromResult<UnifiedSessionInfo?>(Info);
                case nameof(ISessionProvider.TrySendInputAsync):
                    Deliveries++; DeliveryHadFreshIdentity = SessionScratch.Environment(null)?.ContainsKey("REDLEAF_EXECUTION_TOKEN") == true;
                    OnDelivery?.Invoke();
                    Info.Status = SessionStatus.Active; return Task.FromResult(Result);
                default: throw new NotSupportedException(method.Name);
            }
        }
    }
}
