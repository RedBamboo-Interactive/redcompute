using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using RedBamboo.AppHost.WebSockets;
using RedCompute.App.Services;
using RedCompute.App.Services.SessionBindings;
using RedCompute.App.Services.Placement;
using RedCompute.Core.Providers;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Core.Storage;
using RedCompute.Node;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Noise;
using RedCompute.NodeLink.Workspaces;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class RemoteSessionLifecycleRuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redcompute-remote-runtime-" + Guid.NewGuid().ToString("N"));
    private readonly RedComputeConfig _config = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Approval_is_live_thread_state_and_the_worker_replays_only_the_original_decision()
    {
        Directory.CreateDirectory(_root);
        using var signer = NoiseKeyPair.Generate();
        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)provider;
        var scope = new SessionRuntimeScope("node", "sessions", "logical", 0, "owner", "workspace");
        var clock = new ScratchTestClock();
        var queue = new SessionInputQueueStore(_config,
            new InputAttachmentStore(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db")));
        var runtime = new RemoteSessionLifecycleRuntime(queue, () => new("node", "sessions", signer.PublicKey),
            (_, _, _) => Task.FromResult<RemoteSessionRuntimeWorkspace?>(new("owner", "workspace", "rev", _root,
                "probe", provider, new SessionAccessState(SessionAccessLevels.Ask, SessionAccessLevels.Ask, false))), clock);
        var request = new RemoteSessionLifecycleRequest("rev", "probe");
        var started = await Apply(SessionRuntimeOperation.Start, "start", request, scope);
        Assert.Equal(201, started.Status);
        var thread = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(started.Body, Json)!;
        var target = request with { RuntimeSessionId = thread.RuntimeSessionId, NativeThreadId = thread.NativeThreadId };
        var pages = target with { AfterSeq = 0, Limit = 8 };
        var input = JsonSerializer.SerializeToElement(new { command = "echo fixture" });
        var parked = new PendingSessionQuestion
        {
            RequestId = "first", Kind = PendingSessionQuestion.PermissionKind, ToolName = "Bash",
            Permission = new() { ToolName = "Bash", Input = input, Summary = "echo fixture" },
            Input = input, Questions = JsonSerializer.SerializeToElement(Array.Empty<object>()),
            AskedAt = clock.Now, ExpiresAt = clock.Now.AddMinutes(1),
        };
        probe.Pending.Add(parked);
        probe.Pending.Add(parked with { RequestId = "old", ExpiresAt = clock.Now });
        probe.Pending.Add(parked with { RequestId = "question", Kind = PendingSessionQuestion.QuestionKind, Permission = null });
        var read = await Apply(SessionRuntimeOperation.ReadEvents, "poll", pages, scope);
        var page = JsonSerializer.Deserialize<RemoteSessionEventPage>(read.Body, Json)!;
        Assert.Empty(page.Events);
        Assert.Equal(0, page.LastSequence);
        Assert.Equal("first", Assert.Single(page.PendingPermissions!).RequestId);

        var answer = new RemotePermissionDecision("first", SessionPermissionDecisions.AllowOnce);
        var op = SessionRuntimeOperation.ResolvePermission;
        var decision = target with { PermissionDecision = answer };
        Assert.Equal(409, (await Apply(op, answer.CommandId, decision, scope with { Generation = 1 })).Status);
        Assert.Equal(409, (await Apply(op, answer.CommandId, decision with { NativeThreadId = "other" }, scope)).Status);
        Assert.Equal(422, (await Apply(op, "different-command", decision, scope)).Status);
        Assert.Empty(probe.Answers);
        await using var host = await RemoteSessionRuntimeHost.StartAsync(runtime, () => true, 0, CancellationToken.None);
        using var client = new HttpClient { BaseAddress = host.Address };
        using var payload = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(Grant(op, answer.CommandId, decision, scope)));
        payload.Headers.ContentType = new("application/json");
        var accepted = await client.PostAsync(SessionRuntimeProtocol.PathFor(op), payload);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(new RemotePermissionReceipt("first", SessionPermissionDecisions.AllowOnce),
            JsonSerializer.Deserialize<RemotePermissionReceipt>(await accepted.Content.ReadAsByteArrayAsync(), Json));
        var replay = await Apply(op, answer.CommandId, decision, scope);
        Assert.Equal(200, replay.Status);
        Assert.Equal(await accepted.Content.ReadAsByteArrayAsync(), replay.Body);
        Assert.Equal(409, (await Apply(op, answer.CommandId,
            decision with { PermissionDecision = answer with { Decision = SessionPermissionDecisions.Deny } }, scope)).Status);
        Assert.Equal("first", Assert.Single(probe.Answers).RequestId);
        var cleared = await Apply(SessionRuntimeOperation.ReadEvents, "poll", pages, scope);
        Assert.Empty(JsonSerializer.Deserialize<RemoteSessionEventPage>(cleared.Body, Json)!.PendingPermissions!);

        Task<RemoteLifecycleReceipt> Apply(SessionRuntimeOperation operation, string id, RemoteSessionLifecycleRequest body,
            SessionRuntimeScope requestedScope) => runtime.ApplyAsync(operation, Grant(operation, id, body, requestedScope));

        SessionRuntimeGrant Grant(SessionRuntimeOperation operation, string id, RemoteSessionLifecycleRequest body,
            SessionRuntimeScope requestedScope) => SessionRuntimeGrant.Issue(signer, requestedScope, operation, id,
                clock.Now.AddSeconds(30), JsonSerializer.SerializeToUtf8Bytes(body, Json));
    }

    [Fact]
    public async Task A_workspace_free_typed_start_runs_in_its_node_scratch_and_reuses_it_after_reopen()
    {
        Directory.CreateDirectory(_root);
        using var controller = NoiseKeyPair.Generate();
        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)provider;
        var target = new RemoteSessionLaunchTarget(null, null);
        var revision = RemoteSessionRuntimeConfiguration.RemoteSessionLaunchTargetRevision;
        var scope = new SessionRuntimeScope("node", "sessions", "scratch-only", 0, "owner", target.Reference);
        var scratch = new LeafNodeScratch(_root);
        var root = scratch.SetRoot(Path.Combine(_root, "node-scratch"));
        var options = new RemoteSessionRuntimeConfig
        {
            Port = 40501,
            RuntimeId = "sessions",
            PairingStatePath = Path.Combine(_root, "node.json"),
            ManagedProviderInstances = ["probe"],
        };
        var configuration = new RemoteSessionRuntimeConfiguration(options, instance => instance == "probe" ? provider : null);
        var clock = new ScratchTestClock();
        var runtime = Open();
        var start = new RemoteSessionLifecycleRequest(revision, "probe", LaunchTarget: target);
        var preview = await runtime.ApplyAsync(SessionRuntimeOperation.Inspect, Grant(SessionRuntimeOperation.Inspect, "preview", start));
        Assert.Equal(200, preview.Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        var accepted = await runtime.ApplyAsync(SessionRuntimeOperation.Start, Grant(SessionRuntimeOperation.Start, "start", start));
        Assert.Equal(201, accepted.Status);
        var thread = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(accepted.Body, Json)!;
        Assert.Equal(target, thread.LaunchTarget);
        var first = Assert.Single(Directory.EnumerateDirectories(root, "session-*"));
        Assert.Equal(first, probe.ScratchDirectory);
        Assert.Equal(first, probe.Info!.ProjectPath);
        using var client = new HttpClient();
        var writer = new NodeScratchWriteResolver(scratch, "sessions", new KernelPlacementClient(client));
        var host = RedCompute.PluginSdk.Hosting.Local.LocalExecutionHost.Shared;
        Assert.Equal(first, await writer.ResolveWritableAsync(host, probe.StartProvenance, first));
        Assert.Null(await writer.ResolveWritableAsync(host, probe.StartProvenance, root));
        File.WriteAllText(Path.Combine(first, "marker"), "same scratch");
        scratch.SetRoot(Path.Combine(_root, "new-root"));

        probe.Info.Status = SessionStatus.Stopped;
        probe.Info.StopReason = SessionStopReasons.MaintenanceRestart;
        var resume = start with { RuntimeSessionId = thread.RuntimeSessionId, NativeThreadId = thread.NativeThreadId };
        var reopened = await Open().ApplyAsync(SessionRuntimeOperation.Resume, Grant(SessionRuntimeOperation.Resume, "resume", resume));
        Assert.Equal(200, reopened.Status);
        Assert.Equal(thread, JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(reopened.Body, Json));
        Assert.Equal(1, probe.Starts);
        Assert.Equal(1, probe.Resumes);
        Assert.Equal("same scratch", File.ReadAllText(Path.Combine(first, "marker")));

        var retire = new RemoteScratchRetirementRequest(thread.RuntimeSessionId, thread.NativeThreadId, 1);
        Assert.Equal(409, (await Open().ApplyAsync(SessionRuntimeOperation.RetireScratch,
            Grant(SessionRuntimeOperation.RetireScratch, "retire", retire))).Status);
        probe.Info.Status = SessionStatus.Stopped;
        probe.Info.StopReason = SessionStopReasons.IdleTimeout;
        var finalize = retire with { FinalizeIdle = true };
        Assert.Equal(409, (await Open().ApplyAsync(SessionRuntimeOperation.RetireScratch,
            Grant(SessionRuntimeOperation.RetireScratch, "retire", finalize))).Status);
        Assert.False(scratch.IsRetired("node", "sessions", "scratch-only", 0));
        Assert.True(File.Exists(Path.Combine(first, "marker")));

        probe.Info.Status = SessionStatus.Active;
        probe.Info.StopReason = null;
        Assert.Equal(409, (await Open().ApplyAsync(SessionRuntimeOperation.RetireScratch,
            Grant(SessionRuntimeOperation.RetireScratch, "retire", finalize))).Status);
        Assert.True(File.Exists(Path.Combine(first, "marker")));
        probe.Info.Status = SessionStatus.Idle;
        probe.Record(1, "assistant", "last-reply", "transcript kept");
        Assert.Equal(409, (await Open().ApplyAsync(SessionRuntimeOperation.RetireScratch,
            Grant(SessionRuntimeOperation.RetireScratch, "retire", finalize with { NativeThreadId = "other" }))).Status);
        Assert.Equal(202, (await Open().ApplyAsync(SessionRuntimeOperation.RetireScratch,
            Grant(SessionRuntimeOperation.RetireScratch, "retire", finalize))).Status);
        Assert.Equal(SessionStopReasons.UserStopped, probe.Info.StopReason);
        Assert.True(scratch.IsRetired("node", "sessions", "scratch-only", 0));
        Assert.True(File.Exists(Path.Combine(first, "marker")));
        Assert.Equal(409, (await Open().ApplyAsync(SessionRuntimeOperation.Resume,
            Grant(SessionRuntimeOperation.Resume, "try-after-retirement", resume))).Status);
        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(200, (await Open().ApplyAsync(SessionRuntimeOperation.RetireScratch,
            Grant(SessionRuntimeOperation.RetireScratch, "retire", finalize))).Status);
        Assert.Equal(200, (await Open().ApplyAsync(SessionRuntimeOperation.RetireScratch,
            Grant(SessionRuntimeOperation.RetireScratch, "retire", finalize))).Status);
        Assert.False(Directory.Exists(first));
        var replay = await Open().ApplyAsync(SessionRuntimeOperation.ReadEvents,
            Grant(SessionRuntimeOperation.ReadEvents, "read-after-expiry", resume with { AfterSeq = 0, Limit = 10 }));
        Assert.Equal(200, replay.Status);
        var entry = Assert.Single(JsonSerializer.Deserialize<RemoteSessionEventPage>(replay.Body, Json)!.Events);
        Assert.Equal("transcript kept", JsonSerializer.Deserialize<UnifiedMessageRecord>(entry.Event.Body, Json)!.Content);

        RemoteSessionLifecycleRuntime Open() => new(
            new SessionInputQueueStore(_config, new(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db"))),
            () => new("node", "sessions", controller.PublicKey), configuration.ResolveAsync, clock,
            configuredWorkspace: configuration.ResolveConfigured, scratch: scratch);
        SessionRuntimeGrant Grant<T>(SessionRuntimeOperation operation, string key, T request) =>
            SessionRuntimeGrant.Issue(controller, scope, operation, key, clock.Now.AddSeconds(30),
                JsonSerializer.SerializeToUtf8Bytes(request, Json));
    }

    [Fact]
    public async Task A_carried_session_is_taken_over_from_the_old_data_root_and_resumed_in_its_own_folder()
    {
        Directory.CreateDirectory(_root);
        using var controller = NoiseKeyPair.Generate();
        var carriedProvider = DispatchProxy.Create<ICarriedFixtureProvider, Provider>();
        var plainProvider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)carriedProvider;
        var folder = Directory.CreateDirectory(Path.Combine(_root, "old-project")).FullName;
        probe.Carried = ("old-session", "old-native-thread", "owner", folder);
        var target = new RemoteSessionLaunchTarget(null, null);
        var revision = RemoteSessionRuntimeConfiguration.RemoteSessionLaunchTargetRevision;
        var scope = new SessionRuntimeScope("node", "sessions", "old-session", 0, "owner", target.Reference);
        var scratch = new LeafNodeScratch(_root);
        scratch.SetRoot(Path.Combine(_root, "node-scratch"));
        var options = new RemoteSessionRuntimeConfig
        {
            Port = 40501,
            RuntimeId = "sessions",
            PairingStatePath = Path.Combine(_root, "node.json"),
            ManagedProviderInstances = ["probe", "plain"],
        };
        var configuration = new RemoteSessionRuntimeConfiguration(options,
            instance => instance switch { "probe" => carriedProvider, "plain" => plainProvider, _ => null });
        var clock = new ScratchTestClock();
        var oldRoot = Path.Combine(_root, "old-data-root");
        var adopt = new RemoteSessionLifecycleRequest(revision, "probe", LaunchTarget: target,
            Carried: new("old-session", "old-native-thread"));

        // A worker provisioned without the old data root, or a provider that cannot import, does not take it over.
        Assert.Equal(422, (await Open(null).ApplyAsync(SessionRuntimeOperation.AdoptCarried,
            Grant(SessionRuntimeOperation.AdoptCarried, "no-root", adopt))).Status);
        Assert.Equal(422, (await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.AdoptCarried,
            Grant(SessionRuntimeOperation.AdoptCarried, "plain", adopt with { ProviderInstanceId = "plain" }))).Status);
        // Only the session the grant names, only into the scratch target, only as the dedicated operation.
        Assert.Equal(400, (await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.AdoptCarried,
            Grant(SessionRuntimeOperation.AdoptCarried, "other", adopt with { Carried = new("another", "old-native-thread") }))).Status);
        Assert.Equal(400, (await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.AdoptCarried,
            Grant(SessionRuntimeOperation.AdoptCarried, "model", adopt with { Model = "other-model" }))).Status);
        Assert.Equal(400, (await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.Start,
            Grant(SessionRuntimeOperation.Start, "start-with-carried", adopt))).Status);
        Assert.Equal(409, (await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.AdoptCarried,
            Grant(SessionRuntimeOperation.AdoptCarried, "wrong-native", adopt with { Carried = new("old-session", "another-thread") }))).Status);
        Assert.Equal(404, (await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.AdoptCarried,
            SessionRuntimeGrant.Issue(controller, scope with { OwnerId = "stranger" }, SessionRuntimeOperation.AdoptCarried, "stranger",
                clock.Now.AddSeconds(30), JsonSerializer.SerializeToUtf8Bytes(adopt, Json)))).Status);
        Assert.Null(probe.Info);
        Assert.Equal(0, probe.Starts);

        // A refusal is not kept: once the owner puts the folder back, the same request takes the session over.
        Directory.Delete(folder);
        Assert.Equal(409, (await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.AdoptCarried,
            Grant(SessionRuntimeOperation.AdoptCarried, "adopt", adopt))).Status);
        Directory.CreateDirectory(folder);
        var accepted = await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.AdoptCarried,
            Grant(SessionRuntimeOperation.AdoptCarried, "adopt", adopt));
        Assert.Equal(201, accepted.Status);
        var thread = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(accepted.Body, Json)!;
        Assert.Equal("old-native-thread", thread.NativeThreadId);
        Assert.Equal(target, thread.LaunchTarget);
        Assert.StartsWith("binding-", thread.RuntimeSessionId);
        var import = probe.Imports.Last();
        Assert.Equal(thread.RuntimeSessionId, import.RuntimeSessionId);
        Assert.Equal((oldRoot, "old-session", "owner", "probe"), (import.DataRoot, import.CarriedSessionId, import.OwnerId, import.ProviderInstanceId));
        Assert.Equal((SessionAccessLevels.Ask, SessionAccessLevels.Ask), (import.AccessLevel, import.MaxAccessLevel));
        Assert.StartsWith(Path.Combine(_root, "node-scratch"), import.ScratchDirectory);
        Assert.Equal(folder, probe.Info!.ProjectPath);
        Assert.Equal(SessionStatus.Idle, probe.Info.Status);
        Assert.Equal((0, 1), (probe.Starts, probe.Resumes));

        // The retry replays the receipt; the session is then an ordinary remote session of the node, in its folder.
        var replay = await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.AdoptCarried, Grant(SessionRuntimeOperation.AdoptCarried, "adopt", adopt));
        Assert.Equal(201, replay.Status);
        Assert.Equal(accepted.Body, replay.Body);
        Assert.Equal(1, probe.Resumes);
        probe.Info.Status = SessionStatus.Stopped;
        probe.Info.StopReason = SessionStopReasons.UserStopped;
        var resume = new RemoteSessionLifecycleRequest(revision, "probe", RuntimeSessionId: thread.RuntimeSessionId,
            NativeThreadId: thread.NativeThreadId, LaunchTarget: target);
        var reopened = await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.Resume, Grant(SessionRuntimeOperation.Resume, "resume", resume));
        Assert.Equal(200, reopened.Status);
        Assert.Equal(2, probe.Resumes);
        Assert.Equal(folder, probe.Info.ProjectPath);
        Assert.Equal(202, (await Open(oldRoot).ApplyAsync(SessionRuntimeOperation.SendInput,
            Grant(SessionRuntimeOperation.SendInput, "input-1", resume with { Text = "hello", InputUid = "input-1" }))).Status);

        RemoteSessionLifecycleRuntime Open(string? carriedRoot) => new(
            new SessionInputQueueStore(_config, new(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db"))),
            () => new("node", "sessions", controller.PublicKey), configuration.ResolveAsync, clock,
            configuredWorkspace: configuration.ResolveConfigured, scratch: scratch, carriedDataRoot: carriedRoot);
        SessionRuntimeGrant Grant<T>(SessionRuntimeOperation operation, string key, T request) =>
            SessionRuntimeGrant.Issue(controller, scope, operation, key, clock.Now.AddSeconds(30),
                JsonSerializer.SerializeToUtf8Bytes(request, Json));
    }

    private sealed class ScratchTestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task A_signed_start_is_recoverable_and_resume_preserves_its_native_thread()
    {
        using var controller = NoiseKeyPair.Generate();
        using var stranger = NoiseKeyPair.Generate();
        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)provider;
        var scope = new SessionRuntimeScope("node", "sessions", "logical", 0, "owner", "workspace");
        var start = new RemoteSessionLifecycleRequest("abc123", "probe", "probe-model", "low");
        var paired = true;
        var scratch = new LeafNodeScratch(_root);
        var runtime = OpenRuntime();

        var preview = await runtime.ApplyAsync(SessionRuntimeOperation.Inspect,
            Grant(controller, SessionRuntimeOperation.Inspect, "preview", new("abc123", "probe")));
        Assert.Equal(200, preview.Status);
        using var placement = JsonDocument.Parse(preview.Body);
        Assert.Equal("codex", placement.RootElement.GetProperty("providerId").GetString());
        Assert.Equal("abc123", placement.RootElement.GetProperty("revision").GetString());
        Assert.Equal("ask", placement.RootElement.GetProperty("maxAccessLevel").GetString());
        Assert.False(placement.RootElement.TryGetProperty("projectPath", out _));
        Assert.Equal(0, probe.Starts);

        var unknown = await runtime.ApplyAsync(SessionRuntimeOperation.Start, Grant(stranger, SessionRuntimeOperation.Start, "start", start));
        Assert.Equal(403, unknown.Status);
        var stale = await runtime.ApplyAsync(SessionRuntimeOperation.Start,
            Grant(controller, SessionRuntimeOperation.Start, "start", start with { Revision = "stale" }));
        Assert.Equal(422, stale.Status);
        Assert.Equal(0, probe.Starts);

        var changedAccess = await runtime.ApplyAsync(SessionRuntimeOperation.Start,
            Grant(controller, SessionRuntimeOperation.Start, "start", start with
            {
                Fence = new("codex", SessionAccessLevels.Ask, SessionAccessLevels.Full),
            }));
        Assert.Equal(409, changedAccess.Status);
        using var changed = JsonDocument.Parse(changedAccess.Body);
        Assert.Equal("remote_placement_changed", changed.RootElement.GetProperty("code").GetString());
        Assert.Equal(0, probe.Starts);

        var command = Grant(controller, SessionRuntimeOperation.Start, "start", start);
        probe.LoseStartReply = true;
        await Assert.ThrowsAsync<IOException>(() => runtime.ApplyAsync(SessionRuntimeOperation.Start, command));
        Assert.Equal(1, probe.Starts);
        var firstAllocation = probe.ScratchDirectory!;
        Assert.StartsWith(Path.Combine(_root, "scratch"), firstAllocation);
        var sentinel = Path.Combine(firstAllocation, "probe.txt");
        File.WriteAllText(sentinel, "node-local scratch");
        scratch.SetRoot(Path.Combine(_root, "new-scratch"));
        runtime = OpenRuntime();
        var accepted = await runtime.ApplyAsync(SessionRuntimeOperation.Start, command);
        Assert.Equal(201, accepted.Status);
        var thread = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(accepted.Body, Json)!;
        Assert.Equal(probe.Info!.Id, thread.RuntimeSessionId);
        Assert.Equal("fixture-native-thread", thread.NativeThreadId);
        Assert.Equal(1, probe.Starts);

        var replay = await runtime.ApplyAsync(SessionRuntimeOperation.Start,
            Grant(controller, SessionRuntimeOperation.Start, "start", start));
        Assert.Equal(accepted.Body, replay.Body);
        var secondStart = await runtime.ApplyAsync(SessionRuntimeOperation.Start,
            Grant(controller, SessionRuntimeOperation.Start, "start-2", start));
        Assert.Equal(409, secondStart.Status);

        probe.Info.Status = SessionStatus.Stopped;
        probe.Info.StopReason = SessionStopReasons.MaintenanceRestart;
        var resume = new RemoteSessionLifecycleRequest("abc123", "probe",
            RuntimeSessionId: thread.RuntimeSessionId, NativeThreadId: thread.NativeThreadId);
        var wrong = await runtime.ApplyAsync(SessionRuntimeOperation.Resume,
            Grant(controller, SessionRuntimeOperation.Resume, "resume-1", resume with { NativeThreadId = "wrong-thread" }));
        Assert.Equal(409, wrong.Status);
        Assert.Equal(0, probe.Resumes);

        var fenced = SessionRuntimeGrant.Issue(controller, scope with { Generation = 1 }, SessionRuntimeOperation.Resume,
            "resume-3", DateTimeOffset.UtcNow.AddSeconds(30), JsonSerializer.SerializeToUtf8Bytes(resume, Json));
        Assert.Equal(409, (await runtime.ApplyAsync(SessionRuntimeOperation.Resume, fenced)).Status);
        Assert.Equal(0, probe.Resumes);

        var reopened = await runtime.ApplyAsync(SessionRuntimeOperation.Resume,
            Grant(controller, SessionRuntimeOperation.Resume, "resume-2", resume));
        Assert.Equal(200, reopened.Status);
        Assert.Equal(thread, JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(reopened.Body, Json));
        Assert.Equal(1, probe.Starts);
        Assert.Equal(1, probe.Resumes);
        Assert.Equal("node-local scratch", File.ReadAllText(sentinel));

        var input = TurnCommand(SessionRuntimeOperation.SendInput, "prompt-one", new
        {
            revision = "abc123", providerInstanceId = "probe", runtimeSessionId = thread.RuntimeSessionId,
            nativeThreadId = thread.NativeThreadId, inputUid = "prompt-one", text = "One prompt",
        });
        var admitted = await runtime.ApplyAsync(SessionRuntimeOperation.SendInput, input);
        Assert.Equal(202, admitted.Status);
        Assert.Equal(admitted.Body, (await OpenRuntime().ApplyAsync(SessionRuntimeOperation.SendInput, input)).Body);
        var receipt = JsonSerializer.Deserialize<RemoteInputReceipt>(admitted.Body, Json)!;
        Assert.Equal("prompt-one", receipt.TurnId);

        var queue = Store();
        var registry = new CapabilityRegistry();
        var delivery = new SessionInputQueueService(queue, Attachments(), registry, null!, new WebSocketBroadcaster(), (_, _) => { })
        {
            BindingCommands = new SessionBindingCommands(registry, new SessionBindingTranscriptRoutes(queue)),
            RemoteRuntimeLookup = runtime.FindLocalSession,
        };
        var queued = Assert.Single(await queue.ListAsync(thread.RuntimeSessionId, "owner", true));
        await queue.RequireRecoveryAsync(queued, CancellationToken.None);
        await delivery.ProcessSessionAsync(thread.RuntimeSessionId, CancellationToken.None);
        Assert.Equal(0, probe.Inputs);
        Assert.Equal(admitted.Body, (await runtime.ApplyAsync(SessionRuntimeOperation.SendInput, input)).Body);
        await delivery.ProcessSessionAsync(thread.RuntimeSessionId, CancellationToken.None);
        Assert.Equal(1, probe.Inputs);
        Assert.Equal("prompt-one", probe.LastInputUid);
        var inspect = TurnCommand(SessionRuntimeOperation.Inspect, "inspect", new
        {
            revision = "abc123", providerInstanceId = "probe", runtimeSessionId = thread.RuntimeSessionId,
            nativeThreadId = thread.NativeThreadId, inputUid = "prompt-one",
        });
        queue.MarkTurnActive(thread.RuntimeSessionId);
        queue.CloseTurn(thread.RuntimeSessionId, new SessionTurnEnd("Stopped", SessionStopReasons.MaintenanceRestart,
            SessionTurnOutcomes.Interrupted, DateTimeOffset.UtcNow, 0));
        var inspected = await runtime.ApplyAsync(SessionRuntimeOperation.Inspect, inspect);
        Assert.Equal(200, inspected.Status);
        using var state = JsonDocument.Parse(inspected.Body);
        Assert.Equal("delivered", state.RootElement.GetProperty("state").GetString());
        var turn = state.RootElement.GetProperty("turn");
        Assert.Equal("prompt-one", turn.GetProperty("turnId").GetString());
        Assert.Equal(SessionTurnOutcomes.Interrupted, turn.GetProperty("outcome").GetString());

        probe.Record(1, "user", "prompt-one", "One prompt");
        probe.Record(2, "assistant", "reply-one", "One reply");
        var readEvents = TurnCommand(SessionRuntimeOperation.ReadEvents, "events", new
        {
            revision = "abc123", providerInstanceId = "probe", runtimeSessionId = thread.RuntimeSessionId,
            nativeThreadId = thread.NativeThreadId, afterSeq = 0, limit = 1,
        });
        var page = await runtime.ApplyAsync(SessionRuntimeOperation.ReadEvents, readEvents);
        Assert.Equal(200, page.Status);
        Assert.Equal(1, Assert.Single(JsonSerializer.Deserialize<RemoteSessionEventPage>(page.Body, Json)!.Events).Sequence);
        var acknowledge = TurnCommand(SessionRuntimeOperation.AcknowledgeEvents, "ack", new
        {
            revision = "abc123", providerInstanceId = "probe", runtimeSessionId = thread.RuntimeSessionId,
            nativeThreadId = thread.NativeThreadId, throughSeq = 1,
        });
        Assert.Equal(200, (await runtime.ApplyAsync(SessionRuntimeOperation.AcknowledgeEvents, acknowledge)).Status);
        Assert.Equal(409, (await runtime.ApplyAsync(SessionRuntimeOperation.ReadEvents, readEvents)).Status);
        var continued = TurnCommand(SessionRuntimeOperation.ReadEvents, "events-after-reconnect", new
        {
            revision = "abc123", providerInstanceId = "probe", runtimeSessionId = thread.RuntimeSessionId,
            nativeThreadId = thread.NativeThreadId, afterSeq = 1, limit = 10,
        });
        var resumedPage = await OpenRuntime().ApplyAsync(SessionRuntimeOperation.ReadEvents, continued);
        var item = Assert.Single(JsonSerializer.Deserialize<RemoteSessionEventPage>(resumedPage.Body, Json)!.Events);
        Assert.Equal(2, item.Sequence);
        Assert.Equal("prompt-one", item.Event.InputUid);
        var message = JsonSerializer.Deserialize<UnifiedMessageRecord>(item.Event.Body, Json)!;
        Assert.Equal("One reply", message.Content);

        var park = Grant(controller, SessionRuntimeOperation.Park, "park", resume);
        var parked = await runtime.ApplyAsync(SessionRuntimeOperation.Park, park);
        Assert.Equal(200, parked.Status);
        Assert.Equal(SessionStatus.Stopped, probe.Info.Status);
        Assert.Equal(parked.Body, (await OpenRuntime().ApplyAsync(SessionRuntimeOperation.Park, park)).Body);
        Assert.Equal(1, probe.Parks);

        await using var host = await RemoteSessionRuntimeHost.StartAsync(runtime, () => paired, 0, CancellationToken.None);
        Assert.Equal("127.0.0.1", host.Address.Host);
        using var http = new HttpClient { BaseAddress = host.Address };
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(SessionRuntimeProtocol.HealthPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/settings")).StatusCode);
        using var wireResume = await PostAsync(Grant(controller, SessionRuntimeOperation.Resume, "resume-4", resume));
        Assert.Equal(HttpStatusCode.OK, wireResume.StatusCode);
        Assert.Equal(thread, JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(await wireResume.Content.ReadAsByteArrayAsync(), Json));
        paired = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync(SessionRuntimeProtocol.HealthPath)).StatusCode);
        using var forbidden = await PostAsync(Grant(controller, SessionRuntimeOperation.Resume, "resume-5", resume));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        async Task<HttpResponseMessage> PostAsync(SessionRuntimeGrant body)
        {
            using var request = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
            request.Headers.ContentType = new("application/json");
            return await http.PostAsync(SessionRuntimeProtocol.PathFor(body.Operation), request);
        }

        InputAttachmentStore Attachments()
        {
            Directory.CreateDirectory(_root);
            return new(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db"));
        }

        SessionInputQueueStore Store() => new(_config, Attachments());

        RemoteSessionRuntimeWorkspace Workspace() => new("owner", "workspace", "abc123",
            _root, "probe", provider, new(SessionAccessLevels.Ask, SessionAccessLevels.Ask));

        RemoteSessionLifecycleRuntime OpenRuntime()
        {
            return new(Store(),
                () => paired ? new("node", "sessions", controller.PublicKey) : null,
                (_, _, _) => Task.FromResult<RemoteSessionRuntimeWorkspace?>(Workspace()),
                TimeProvider.System, configuredWorkspace: (_, _) => Workspace(), scratch: scratch);
        }

        SessionRuntimeGrant TurnCommand(SessionRuntimeOperation operation, string id, object payload) =>
            SessionRuntimeGrant.Issue(controller, scope, operation, id, DateTimeOffset.UtcNow.AddSeconds(30),
                JsonSerializer.SerializeToUtf8Bytes(payload, Json));

        SessionRuntimeGrant Grant(NoiseKeyPair key, SessionRuntimeOperation operation, string id, RemoteSessionLifecycleRequest payload) =>
            SessionRuntimeGrant.Issue(key, scope, operation, id, DateTimeOffset.UtcNow.AddSeconds(30),
                JsonSerializer.SerializeToUtf8Bytes(payload, Json));
    }

    [Fact]
    public async Task Encrypted_runtime_replays_the_exact_input_and_transcript_after_a_midturn_link_drop()
    {
        Directory.CreateDirectory(_root);
        const string runtimeId = "sessions";
        const string revision = "fixture-head";
        const string providerInstance = "probe";
        const string inputUid = "prompt-one";
        var nodeId = NodeTestKit.RemoteId(81);
        SessionRuntimeScope? scope = null;
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", NodeTestKit.Owner)], "test-signed"));
        using var nodeIdentity = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var nodeLinkKey = NoiseKeyPair.Generate();
        using var controllerKeys = new NodeLinkKeyStore(Path.Combine(_root, "link-keys"), _ => { });
        var controller = controllerKeys.Keys()[0];
        var pin = NodeLinkKeyInfo.For(controller.PublicKey);
        var pairing = new NodePairing
        {
            NodeId = nodeId, ServerOrigin = "https://leaf.invalid", LinkPath = "/nodes/link",
            KeyRef = "fixture", CredentialStore = "fixture", Fingerprint = "fixture", PairedAt = DateTimeOffset.UtcNow,
            LinkPin = new NodeLinkPin(pin.PublicKey, pin.Fingerprint, pin.KeyId, DateTimeOffset.UtcNow),
        };
        var registry = NodeTestKit.Registry(trustDirectory: Path.Combine(_root, "trust"));
        registry.ApplyKernelNodes([NodeTestKit.Kernel(nodeId) with
        {
            PublicKeySpki = nodeIdentity.ExportSubjectPublicKeyInfo(), LinkE2eRequired = true,
        }]);
        await using var hub = new NodeHub(registry, _ => { }, new NodeHubOptions { LinkKeys = controllerKeys });

        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)provider;
        probe.KeepInputActive = true;
        var attachments = new InputAttachmentStore(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db"));
        var queue = new SessionInputQueueStore(_config, attachments);
        var capabilities = new CapabilityRegistry();
        var delivery = new SessionInputQueueService(queue, attachments, capabilities, null!, new WebSocketBroadcaster(), (_, _) => { });
        var destination = new RemoteSessionLifecycleRuntime(queue,
            () => new(nodeId, runtimeId, controller.PublicKey),
            (_, _, _) => Task.FromResult<RemoteSessionRuntimeWorkspace?>(Workspace()), TimeProvider.System,
            delivery.Signal, (_, _) => Workspace(), scratch: new LeafNodeScratch(Path.Combine(_root, "node-data")));
        delivery.BindingCommands = new SessionBindingCommands(capabilities, new SessionBindingTranscriptRoutes(queue));
        delivery.RemoteRuntimeLookup = destination.FindLocalSession;
        await using var host = await RemoteSessionRuntimeHost.StartAsync(destination, () => true, 0, CancellationToken.None);
        await using var forwarder = await RegisteredRuntimeNodeSide.StartAsync(host.Address.Port, runtimeId, SessionRuntimeProtocol.Kind, pairing);

        var sourceAttachments = new InputAttachmentStore(_config, Path.Combine(_root, "source-bytes"), Path.Combine(_root, "source-input.db"));
        var sourceQueue = new SessionInputQueueStore(_config, sourceAttachments);
        var source = new ControllerRemoteSessions(sourceQueue, hub.SendSessionRuntimeCommandAsync);
        var placement = new RemoteSessionPlacement(nodeId, runtimeId, "workspace", revision, "codex", providerInstance, null, null);
        RemoteSessionLifecycleThread thread;
        string logicalId;
        RemoteInputReceipt originalReceipt;
        RemoteSessionEventPage firstPage;
        string marker;
        await using (var link = Connect())
        {
            await WaitForRouteAsync();
            var preview = await source.ValidateAsync(caller, "start", placement, CancellationToken.None);
            Assert.Equal(SessionAccessLevels.Ask, preview.AccessLevel);
            Assert.Equal(0, probe.Starts);
            var start = await source.StartAsync(caller, "start", placement, CancellationToken.None);
            scope = start.Scope;
            logicalId = scope.LogicalSessionId;
            thread = start.Thread;
            var allocation = probe.ScratchDirectory!;
            Assert.StartsWith(Path.Combine(_root, "node-data", "scratch"), allocation);
            marker = Path.Combine(allocation, "before-link-drop.txt");
            File.WriteAllText(marker, "node scratch survives");
            Assert.Equal(start, await source.StartAsync(caller, "start", placement, CancellationToken.None));
            Assert.Equal("absent", (await source.InspectInputAsync(caller, logicalId, inputUid, CancellationToken.None)).State);
            originalReceipt = await source.SendInputAsync(caller, logicalId, inputUid, "One prompt", CancellationToken.None);
            await delivery.ProcessSessionAsync(thread.RuntimeSessionId, CancellationToken.None);
            Assert.Equal(SessionStatus.Active, probe.Info!.Status);
            Assert.Equal(1, probe.Inputs);
            probe.Record(1, "user", inputUid, "One prompt");
            firstPage = await ReadEventsAsync(thread, "first-page", 0);
            Assert.Equal(1, Assert.Single(firstPage.Events).Sequence);
        }

        await NodeTestKit.WaitAsync(() => !hub.Server.IsOnline(nodeId)
            && registry.Find(nodeId)?.Status == RedCompute.Core.Nodes.NodeStatus.Offline, "the encrypted test link to drop");
        var offline = await Assert.ThrowsAsync<NodeHubException>(() => SendAsync(SessionRuntimeOperation.ReadEvents, "offline",
            Request(thread) with { AfterSeq = 0, Limit = 10 }));
        Assert.Equal("node_unavailable", offline.Code);
        probe.Record(2, "assistant", "reply-one", "Reply persisted while the link was down");
        probe.Info!.Status = SessionStatus.Idle;
        delivery.OnProviderEvent("session.updated", probe.Info);

        await using var reconnected = Connect();
        await WaitForRouteAsync();
        var settled = await source.InspectInputAsync(caller, logicalId, inputUid, CancellationToken.None);
        Assert.Equal("delivered", settled.State);
        Assert.Equal(originalReceipt, settled.Receipt);
        Assert.Equal(originalReceipt.TurnId, settled.Turn?.TurnId);
        var repeat = await source.SendInputAsync(caller, logicalId, inputUid, "One prompt", CancellationToken.None);
        Assert.Equal(originalReceipt, repeat);
        var conflict = await Assert.ThrowsAsync<ControllerRemoteSessionException>(() =>
            source.SendInputAsync(caller, logicalId, inputUid, "Changed prompt", CancellationToken.None));
        Assert.Equal("idempotency_conflict", conflict.Code);
        await delivery.ProcessSessionAsync(thread.RuntimeSessionId, CancellationToken.None);
        Assert.Equal(1, probe.Inputs);

        var repeatedPage = await ReadEventsAsync(thread, "retry-page", 0);
        Assert.Equal(firstPage.Events[0].Event.Body, Assert.Single(repeatedPage.Events).Event.Body);
        var recoveredPage = await ReadEventsAsync(thread, "reconnect-page", 1);
        var recovered = Assert.Single(recoveredPage.Events);
        Assert.Equal(2, recovered.Sequence);
        Assert.Equal(inputUid, recovered.Event.InputUid);
        Assert.Equal("Reply persisted while the link was down",
            JsonSerializer.Deserialize<UnifiedMessageRecord>(recovered.Event.Body, Json)!.Content);
        var ack = await SendAsync(SessionRuntimeOperation.AcknowledgeEvents, "ack", Request(thread) with { ThroughSeq = 2 });
        Assert.Equal(HttpStatusCode.OK, ack.Status);
        Assert.Empty((await ReadEventsAsync(thread, "after-ack", 2)).Events);

        var park = await SendAsync(SessionRuntimeOperation.Park, "park", Request(thread));
        Assert.Equal(HttpStatusCode.OK, park.Status);
        var reopened = new ControllerRemoteSessions(new SessionInputQueueStore(_config, sourceAttachments), hub.SendSessionRuntimeCommandAsync);
        var resume = await reopened.ResumeAsync(caller, logicalId, "resume", CancellationToken.None);
        Assert.Equal(thread, resume.Thread);
        Assert.Equal(1, probe.Starts);
        Assert.Equal(1, probe.Resumes);
        Assert.Equal("node scratch survives", File.ReadAllText(marker));

        RemoteSessionRuntimeWorkspace Workspace() => new(NodeTestKit.Owner, "workspace", revision, _root, providerInstance,
            provider, new(SessionAccessLevels.Ask, SessionAccessLevels.Ask));

        PipedNode Connect() => new(hub, nodeId, nodeHandler: forwarder, features: RuntimeNodeHandler.Phase4Features,
            secure: async (transport, ct) => await NoiseLink.InitiateAsync(transport, new NoiseInitiatorOptions
            {
                NodeId = nodeId, LocalStatic = nodeLinkKey, ServerStatic = controller.PublicKey,
                Binding = binding => NoiseBinding.Payload(binding, bytes => nodeIdentity.SignData(bytes, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
            }, ct));

        Task WaitForRouteAsync() => NodeTestKit.WaitAsync(() =>
            hub.Server.FindSession(nodeId)?.ControllerKeyId == pin.KeyId
            && registry.Find(nodeId)?.Status == RedCompute.Core.Nodes.NodeStatus.Online
            && registry.RuntimesOf(nodeId).Any(runtime => runtime.Id == runtimeId && runtime.Status == BackendStatus.Running),
            "the verified remote session runtime");

        Task<(HttpStatusCode Status, byte[] Body)> SendAsync(SessionRuntimeOperation operation, string commandId, RemoteSessionLifecycleRequest payload) =>
            hub.SendSessionRuntimeCommandAsync(caller, scope!, operation, commandId, JsonSerializer.SerializeToUtf8Bytes(payload, Json), CancellationToken.None);

        static RemoteSessionLifecycleRequest Request(RemoteSessionLifecycleThread bound) =>
            new(revision, providerInstance, RuntimeSessionId: bound.RuntimeSessionId, NativeThreadId: bound.NativeThreadId);


        async Task<RemoteSessionEventPage> ReadEventsAsync(RemoteSessionLifecycleThread bound, string commandId, long after)
        {
            var result = await SendAsync(SessionRuntimeOperation.ReadEvents, commandId, Request(bound) with { AfterSeq = after, Limit = 10 });
            Assert.Equal(HttpStatusCode.OK, result.Status);
            return JsonSerializer.Deserialize<RemoteSessionEventPage>(result.Body, Json)!;
        }
    }

    [Fact]
    public async Task A_prepared_generation_cannot_dispatch_until_activation_and_discard_is_durable()
    {
        using var controller = NoiseKeyPair.Generate();
        using var stranger = NoiseKeyPair.Generate();
        Directory.CreateDirectory(_root);
        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)provider;
        var scope = new SessionRuntimeScope("node", "sessions", "logical", 1, "owner", "workspace");
        var runtime = OpenRuntime();
        var prepare = MakePrepare("move-one");
        var refused = await runtime.ApplyAsync(SessionRuntimeOperation.PrepareMove,
            Grant(stranger, SessionRuntimeOperation.PrepareMove, "move-one", prepare));
        Assert.Equal(403, refused.Status);
        Assert.Equal(0, probe.Starts);

        var discarded = await runtime.ApplyAsync(SessionRuntimeOperation.DiscardMove,
            Grant(controller, SessionRuntimeOperation.DiscardMove, "move-aborted", Ids("move-aborted")));
        Assert.Equal(200, discarded.Status);
        var late = await OpenRuntime().ApplyAsync(SessionRuntimeOperation.PrepareMove,
            Grant(controller, SessionRuntimeOperation.PrepareMove, "move-aborted", MakePrepare("move-aborted")));
        Assert.Equal(409, late.Status);
        Assert.Equal(0, probe.Starts);

        var prepareCommand = Grant(controller, SessionRuntimeOperation.PrepareMove, "move-one", prepare);
        var prepared = await runtime.ApplyAsync(SessionRuntimeOperation.PrepareMove, prepareCommand);
        Assert.Equal(201, prepared.Status);
        var thread = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(prepared.Body, Json)!;
        runtime = OpenRuntime();
        Assert.Equal(prepared.Body, (await runtime.ApplyAsync(SessionRuntimeOperation.PrepareMove, prepareCommand)).Body);
        Assert.Equal(1, probe.Starts);
        var changed = await runtime.ApplyAsync(SessionRuntimeOperation.PrepareMove,
            Grant(controller, SessionRuntimeOperation.PrepareMove, "move-one", MakePrepare("move-one", "other")));
        Assert.Equal(409, changed.Status);

        var input = SessionRuntimeGrant.Issue(controller, scope, SessionRuntimeOperation.SendInput, "next",
            DateTimeOffset.UtcNow.AddSeconds(30), JsonSerializer.SerializeToUtf8Bytes(new RemoteSessionLifecycleRequest(
                "abc123", "probe", RuntimeSessionId: thread.RuntimeSessionId, NativeThreadId: thread.NativeThreadId,
                InputUid: "next", Text: "Next"), Json));
        Assert.Equal(409, (await runtime.ApplyAsync(SessionRuntimeOperation.SendInput, input)).Status);
        Assert.Null(runtime.FindLocalSession(thread.RuntimeSessionId).Info);

        var activation = Grant(controller, SessionRuntimeOperation.ActivateMove, "move-one",
            Ids("move-one", thread.RuntimeSessionId, thread.NativeThreadId));
        var activated = await runtime.ApplyAsync(SessionRuntimeOperation.ActivateMove, activation);
        Assert.Equal(200, activated.Status);
        runtime = OpenRuntime();
        Assert.Equal(activated.Body, (await runtime.ApplyAsync(SessionRuntimeOperation.ActivateMove, activation)).Body);
        Assert.Same(probe.Info, runtime.FindLocalSession(thread.RuntimeSessionId).Info);
        Assert.Equal(202, (await runtime.ApplyAsync(SessionRuntimeOperation.SendInput, input)).Status);
        Assert.Equal(409, (await runtime.ApplyAsync(SessionRuntimeOperation.DiscardMove,
            Grant(controller, SessionRuntimeOperation.DiscardMove, "move-one", Ids("move-one")))).Status);
        Assert.Equal(1, probe.Starts);

        object Ids(string move, string? runtimeId = null, string? native = null) => new
        {
            moveId = move, sourceGeneration = 0, destinationGeneration = 1, revision = "abc123",
            providerInstanceId = "probe", runtimeSessionId = runtimeId, nativeThreadId = native,
        };
        object MakePrepare(string move, string text = "Earlier decision") => new
        {
            moveId = move, sourceGeneration = 0, destinationGeneration = 1, revision = "abc123",
            providerInstanceId = "probe", model = "probe-model", effort = "low", historyThrough = 2,
            history = new[] { new { role = "user", messageUid = "earlier", content = text } },
            fence = new RemoteSessionStartFence("codex", SessionAccessLevels.Ask, SessionAccessLevels.Ask),
        };
        SessionRuntimeGrant Grant(NoiseKeyPair key, SessionRuntimeOperation operation, string move, object payload)
            => SessionRuntimeGrant.Issue(key, scope, operation, SessionRuntimeProtocol.MoveRequestId(operation, move),
                DateTimeOffset.UtcNow.AddSeconds(30), JsonSerializer.SerializeToUtf8Bytes(payload, Json));
        RemoteSessionLifecycleRuntime OpenRuntime()
        {
            var workspace = new RemoteSessionRuntimeWorkspace("owner", "workspace", "abc123", _root, "probe", provider,
                new(SessionAccessLevels.Ask, SessionAccessLevels.Ask, false, null, null));
            return new(new(_config, new(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db"))),
                () => new("node", "sessions", controller.PublicKey),
                (_, _, _) => Task.FromResult<RemoteSessionRuntimeWorkspace?>(workspace), TimeProvider.System,
                configuredWorkspace: (_, _) => workspace);
        }
    }

    [Fact]
    public async Task A_sealed_source_can_return_with_its_original_thread_and_a_fresh_replay_boundary()
    {
        using var controller = NoiseKeyPair.Generate();
        Directory.CreateDirectory(_root);
        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)provider;
        var scope = new SessionRuntimeScope("node", "sessions", "logical", 0, "owner", "workspace");
        var current = OpenRuntime();
        var start = await current.ApplyAsync(SessionRuntimeOperation.Start,
            Grant(scope, SessionRuntimeOperation.Start, "start", new RemoteSessionLifecycleRequest("abc123", "probe", "probe-model", "low")));
        Assert.Equal(201, start.Status);
        var thread = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(start.Body, Json)!;
        probe.Record(10, "user", "previous-input", "Already mirrored");
        probe.Info!.Status = SessionStatus.Active;
        Assert.Equal(409, (await Move(SessionRuntimeOperation.SealMoveSource, "busy-move", scope, 0, 1)).Status);
        Assert.Equal(0, probe.Parks);

        probe.Info.Status = SessionStatus.Idle;
        var sealedSource = await Move(SessionRuntimeOperation.SealMoveSource, "outbound", scope, 0, 1);
        Assert.Equal(200, sealedSource.Status);
        current = OpenRuntime();
        Assert.Equal(sealedSource.Body, (await Move(SessionRuntimeOperation.SealMoveSource, "outbound", scope, 0, 1)).Body);
        Assert.Equal(1, probe.Parks);
        Assert.Null(current.FindLocalSession(thread.RuntimeSessionId).Info);
        var input = new RemoteSessionLifecycleRequest("abc123", "probe", RuntimeSessionId: thread.RuntimeSessionId,
            NativeThreadId: thread.NativeThreadId, InputUid: "stale", Text: "Stale");
        Assert.Equal(409, (await current.ApplyAsync(SessionRuntimeOperation.SendInput,
            Grant(scope, SessionRuntimeOperation.SendInput, "stale", input))).Status);

        var returnedScope = scope with { Generation = 2 };
        var prepared = await Move(SessionRuntimeOperation.PrepareMove, "return", returnedScope, 1, 2, previous: 0);
        Assert.Equal(201, prepared.Status);
        var returned = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(prepared.Body, Json)!;
        Assert.Equal(thread.NativeThreadId, returned.NativeThreadId);
        Assert.Equal(thread.RuntimeSessionId, returned.RuntimeSessionId);
        Assert.Equal(10, returned.NativeHistoryThrough);
        Assert.Equal(1, probe.Starts);
        Assert.Equal(1, probe.Resumes);
        Assert.Null(current.FindLocalSession(returned.RuntimeSessionId).Info);

        Assert.Equal(200, (await Move(SessionRuntimeOperation.ActivateMove, "return", returnedScope, 1, 2)).Status);
        current = OpenRuntime();
        Assert.Same(probe.Info, current.FindLocalSession(returned.RuntimeSessionId).Info);
        probe.Record(20, "user", "new-input", "New transcript record");
        var replay = new RemoteSessionLifecycleRequest("abc123", "probe", RuntimeSessionId: thread.RuntimeSessionId,
            NativeThreadId: thread.NativeThreadId, AfterSeq: 0, Limit: 8);
        var oldPage = await current.ApplyAsync(SessionRuntimeOperation.ReadEvents,
            Grant(scope, SessionRuntimeOperation.ReadEvents, "read-old", replay));
        Assert.Equal(200, oldPage.Status);
        Assert.Empty(JsonSerializer.Deserialize<RemoteSessionEventPage>(oldPage.Body, Json)!.Events);
        var newPage = await current.ApplyAsync(SessionRuntimeOperation.ReadEvents,
            Grant(returnedScope, SessionRuntimeOperation.ReadEvents, "read-new", replay));
        Assert.Equal(200, newPage.Status);
        Assert.Equal("new-input", Assert.Single(JsonSerializer.Deserialize<RemoteSessionEventPage>(newPage.Body, Json)!.Events).Event.InputUid);

        Task<RemoteLifecycleReceipt> Move(SessionRuntimeOperation operation, string id, SessionRuntimeScope commandScope,
            long from, long to, long? previous = null)
        {
            var request = new RemoteSessionMoveRequest(id, from, to, "abc123", "probe", thread.RuntimeSessionId,
                thread.NativeThreadId, previous, previous is null ? null : "probe-model", previous is null ? null : "low",
                Fence: previous is null ? null : new("codex", SessionAccessLevels.Ask, SessionAccessLevels.Ask));
            return current.ApplyAsync(operation, Grant(commandScope, operation, SessionRuntimeProtocol.MoveRequestId(operation, id), request));
        }
        SessionRuntimeGrant Grant(SessionRuntimeScope commandScope, SessionRuntimeOperation operation, string id, object payload)
            => SessionRuntimeGrant.Issue(controller, commandScope, operation, id, DateTimeOffset.UtcNow.AddSeconds(30),
                JsonSerializer.SerializeToUtf8Bytes(payload, Json));
        RemoteSessionLifecycleRuntime OpenRuntime()
        {
            var workspace = new RemoteSessionRuntimeWorkspace("owner", "workspace", "abc123", _root, "probe", provider,
                new(SessionAccessLevels.Ask, SessionAccessLevels.Ask, false, null, null));
            return new(new(_config, new(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db"))),
                () => new("node", "sessions", controller.PublicKey),
                (_, _, _) => Task.FromResult<RemoteSessionRuntimeWorkspace?>(workspace), TimeProvider.System,
                configuredWorkspace: (_, _) => workspace);
        }
    }

    [Fact]
    public async Task Owner_configuration_requires_the_registered_workspace_head_and_current_pin()
    {
        Directory.CreateDirectory(_root);
        var workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(workspace);
        var host = RedCompute.PluginSdk.Hosting.Local.LocalExecutionHost.Shared;
        Assert.NotNull(await HostGit.RunAsync(host, workspace, ["init", "-q"], CancellationToken.None));
        Assert.NotNull(await HostGit.RunAsync(host, workspace,
            ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false",
                "commit", "--allow-empty", "-m", "fixture"], CancellationToken.None));
        var revision = Assert.Single((await HostGit.RunAsync(host, workspace,
            ["rev-parse", "--verify", "HEAD"], CancellationToken.None))!);

        using var controller = NoiseKeyPair.Generate();
        var pin = NodeLinkKeyInfo.For(controller.PublicKey);
        var state = Path.Combine(_root, "node.json");
        await File.WriteAllBytesAsync(state, JsonSerializer.SerializeToUtf8Bytes(new
        {
            pairing = new { nodeId = "node", linkPin = pin },
        }, Json));
        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var configured = new RemoteSessionRuntimeConfiguration(new()
        {
            Port = 18809,
            RuntimeId = "sessions",
            PairingStatePath = state,
            Workspaces = [new("workspace", "owner", workspace, "probe", SessionAccessLevels.Ask)],
        }, instance => instance == "probe" ? provider : null);
        var scope = new SessionRuntimeScope("node", "sessions", "logical", 0, "owner", "workspace");
        var request = new RemoteSessionLifecycleRequest(revision, "probe");
        Assert.True(configured.IsReady());
        Assert.Equal(controller.PublicKey, configured.CurrentPairing()!.PinnedControllerKey);
        var resolved = await configured.ResolveAsync(scope, request, CancellationToken.None);
        Assert.NotNull(resolved);
        Assert.Equal(workspace, resolved.ProjectPath);
        Assert.Null(await configured.ResolveAsync(scope, request with { Revision = new string('0', 40) }, CancellationToken.None));
        Assert.Null(await configured.ResolveAsync(scope with { OwnerId = "other" }, request, CancellationToken.None));
        Assert.Null(await configured.ResolveAsync(scope with { AccessScope = "elsewhere" }, request, CancellationToken.None));

        var managed = new RemoteSessionRuntimeConfiguration(new()
        {
            Port = 18809,
            RuntimeId = "sessions",
            PairingStatePath = state,
            ManagedProviderInstances = ["probe"],
            ManagedRepositoryRoots = [_root],
        }, instance => instance == "probe" ? provider : null);
        var checkout = new RemoteRepositoryTarget(Guid.NewGuid(), Guid.NewGuid(), workspace, null, false);
        var launch = new RemoteSessionLaunchTarget(null, checkout);
        var managedScope = scope with { AccessScope = launch.Reference };
        var managedRequest = new RemoteSessionLifecycleRequest(
            RemoteSessionRuntimeConfiguration.RemoteSessionLaunchTargetRevision, "probe", LaunchTarget: launch);
        var managedWorkspace = await managed.ResolveAsync(managedScope, managedRequest, CancellationToken.None);
        Assert.Equal(workspace, managedWorkspace?.ProjectPath);
        Assert.Equal(checkout.RepositoryId, managedWorkspace?.RepositoryId);

        var mismatchedScope = managedScope with { AccessScope = "checkout:wrong" };
        Assert.Null(await managed.ResolveAsync(mismatchedScope, managedRequest, CancellationToken.None));
        var parent = launch with { Repository = checkout with { Path = Path.GetDirectoryName(_root)! } };
        Assert.Null(await managed.ResolveAsync(managedScope, managedRequest with { LaunchTarget = parent }, CancellationToken.None));

        await File.WriteAllTextAsync(state, """{"ended":{"reason":"revoked"}}""");
        Assert.Null(configured.CurrentPairing());
        Assert.False(configured.IsReady());
    }


    [Theory]
    [InlineData(SessionStatus.Idle)]
    [InlineData(SessionStatus.Stopped)]
    public async Task Remote_workspace_resume_remounts_the_original_directory_before_reusing_the_thread(SessionStatus status)
    {
        Directory.CreateDirectory(_root);
        using var controller = NoiseKeyPair.Generate();
        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)provider;
        var agent = Guid.NewGuid();
        var target = new RemoteSessionLaunchTarget(new(agent), null);
        var scope = new SessionRuntimeScope("node", "sessions", "remount-fixture", 0, "owner", target.Reference);
        var queue = new SessionInputQueueStore(_config, new(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db")));
        var originalPath = Path.Combine(_root, "projected");
        var projectedPath = originalPath;
        var prepares = 0;
        var preparer = new RemoteAgentWorkspacePreparer((request, _) =>
        {
            Assert.Equal(new WorkspaceMountBinding(scope, agent), request.Binding);
            Assert.Equal(WorkspaceMountControl.Prepare, request.Verb);
            Assert.Equal(prepares == 0 ? null : originalPath, request.CurrentPath);
            prepares++;
            Directory.CreateDirectory(projectedPath);
            return Task.FromResult<WorkspaceMountControlReply?>(new(true, request.Binding, projectedPath));
        });
        var runtime = new RemoteSessionLifecycleRuntime(queue, () => new("node", "sessions", controller.PublicKey),
            (s, r, _) => Task.FromResult<RemoteSessionRuntimeWorkspace?>(new(s.OwnerId, s.AccessScope, r.Revision,
                probe.Info?.ProjectPath ?? _root, "probe", provider, new("ask", "ask"))),
            TimeProvider.System, workspacePreparer: preparer);
        var start = new RemoteSessionLifecycleRequest("revision", "probe", LaunchTarget: target);
        var opened = await runtime.ApplyAsync(SessionRuntimeOperation.Start, Grant(SessionRuntimeOperation.Start, "start", start));
        Assert.Equal(201, opened.Status);
        var thread = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(opened.Body, Json)!;
        Directory.Delete(originalPath);
        probe.Info!.Status = status;
        if (status == SessionStatus.Stopped) probe.Info.StopReason = SessionStopReasons.MaintenanceRestart;
        var resume = start with { RuntimeSessionId = thread.RuntimeSessionId, NativeThreadId = thread.NativeThreadId };

        projectedPath = Path.Combine(_root, "different");
        var refused = await runtime.ApplyAsync(SessionRuntimeOperation.Resume, Grant(SessionRuntimeOperation.Resume, "wrong-path", resume));
        Assert.Equal(503, refused.Status);
        Assert.Equal(0, probe.Resumes);
        Assert.False(Directory.Exists(originalPath));

        projectedPath = originalPath;
        var reopened = await runtime.ApplyAsync(SessionRuntimeOperation.Resume, Grant(SessionRuntimeOperation.Resume, "remount", resume));
        Assert.Equal(200, reopened.Status);
        Assert.Equal(thread, JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(reopened.Body, Json));
        Assert.True(Directory.Exists(originalPath));
        Assert.Equal(3, prepares);
        Assert.Equal(1, probe.Starts);
        Assert.Equal(status == SessionStatus.Stopped ? 1 : 0, probe.Resumes);

        SessionRuntimeGrant Grant(SessionRuntimeOperation operation, string key, RemoteSessionLifecycleRequest request) =>
            SessionRuntimeGrant.Issue(controller, scope, operation, key, DateTimeOffset.UtcNow.AddSeconds(30),
                JsonSerializer.SerializeToUtf8Bytes(request, Json));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_save_receipt_only_reaches_the_original_active_worker_turn(bool claude)
    {
        Directory.CreateDirectory(_root);
        using var controller = NoiseKeyPair.Generate();
        var provider = DispatchProxy.Create<IFixtureProvider, Provider>();
        var probe = (Provider)(object)provider;
        if (claude) probe.ProviderName = "claude-code";
        var agent = Guid.NewGuid();
        var target = new RemoteSessionLaunchTarget(new(agent), null);
        var scope = new SessionRuntimeScope("node", "sessions", "workspace-fixture", 0, "owner", target.Reference);
        var scratch = new LeafNodeScratch(_root);
        scratch.SetRoot(Path.Combine(_root, "node-scratch"));
        var attachments = new InputAttachmentStore(_config, Path.Combine(_root, "bytes"), Path.Combine(_root, "input.db"));
        var queue = new SessionInputQueueStore(_config, attachments);
        var volumePath = Path.Combine(_root, "projected");
        var launchPath = claude ? Path.Combine(volumePath, WorkspaceMountControl.WorkspaceDirectory) : volumePath;
        Directory.CreateDirectory(launchPath);
        var preparer = new NoticeFixturePreparer(launchPath);
        var registry = new CapabilityRegistry();
        var delivery = new SessionInputQueueService(queue, attachments, registry, null!, new WebSocketBroadcaster(), (_, _) => { })
        {
            BindingCommands = new SessionBindingCommands(registry, new SessionBindingTranscriptRoutes(queue)),
        };
        var claudeHook = claude ? new RemoteClaudeWorkspaceSaveHook(delivery) : null;
        var paired = true;
        var runtime = new RemoteSessionLifecycleRuntime(queue, () => paired ? new("node", "sessions", controller.PublicKey) : null,
            (s, r, _) => Task.FromResult<RemoteSessionRuntimeWorkspace?>(Workspace(s, r)), TimeProvider.System,
            configuredWorkspace: Workspace, scratch: scratch, workspacePreparer: preparer, claudeSaveHook: claudeHook);
        delivery.RemoteRuntimeLookup = runtime.FindLocalSession;
        await using var host = claude
            ? await RemoteSessionRuntimeHost.StartAsync(runtime, () => true, 0, default, claudeHook)
            : null;
        using var client = claude ? new HttpClient() : null;

        var start = new RemoteSessionLifecycleRequest("revision", "probe", LaunchTarget: target);
        var accepted = await runtime.ApplyAsync(SessionRuntimeOperation.Start, Grant(SessionRuntimeOperation.Start, "start", start));
        Assert.Equal(201, accepted.Status);
        Assert.Equal(claude, preparer.PreferredChild);
        Assert.Equal(launchPath, probe.Info!.ProjectPath);
        var thread = JsonSerializer.Deserialize<RemoteSessionLifecycleThread>(accepted.Body, Json)!;
        probe.KeepInputActive = true;
        probe.ExactSteeringTurn = claude ? null : "original-native-turn";
        probe.Info!.WorkspaceWriterRootPid = 430;

        await OpenTurn("original");
        var failure = new WorkspaceSaveFailure(new(scope, agent), Guid.NewGuid(), Guid.NewGuid(), "memory/Fixture.md",
            DateTimeOffset.UtcNow, "workspace_revision_conflict", 431, 500);
        var containment = DispatchProxy.Create<IHostContainment, NoticeContainment>();
        var pipe = "leaf-node-fixture-" + Guid.NewGuid().ToString("N");
        await using var receiver = new RemoteWorkspaceSaveReceiver(pipe, scope.RuntimeId,
            (message, ct) => delivery.AdmitRemoteWorkspaceSaveAsync(message, runtime, containment, ct));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        preparer.Ready = false;

        var stale = failure with { Binding = failure.Binding with { Scope = scope with { Generation = 1 } } };
        Assert.False(await WorkspaceSaveFailurePipe.SendAsync(pipe, stale, deadline.Token));
        Assert.False(await WorkspaceSaveFailurePipe.SendAsync(pipe, failure with { WriterCreatedUtcTicks = 501 }, deadline.Token));
        Assert.True(await WorkspaceSaveFailurePipe.SendAsync(pipe, failure, deadline.Token));
        if (claude)
        {
            var hook = Assert.IsType<ClaudeWorkspaceSaveHook>(probe.StartHook);
            Assert.Equal(new Uri(host!.Address, RemoteClaudeWorkspaceSaveHook.Route), hook.Endpoint);
            // The post-receipt resolver is available to a native process relaunched by the worker.
            Assert.Equal(hook, ClaudeWorkspaceSaveHookScope.For(thread.RuntimeSessionId));
            Assert.Null(ClaudeWorkspaceSaveHookScope.For("another-session"));
            Assert.Equal(HttpStatusCode.Forbidden, (await Query("wrong-token")).Status);
            var signed = hook.Token.Split('.');
            var tampered = (signed[1][0] == 'A' ? 'B' : 'A') + signed[1][1..];
            Assert.Equal(HttpStatusCode.Forbidden, (await Query(signed[0] + "." + tampered)).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await Query(hook.Token, native: "wrong-native")).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await Query(hook.Token, path: "memory/Different.md")).Status);
            var other = claudeHook!.Issue(runtime,
                failure.Binding with { Scope = scope with { LogicalSessionId = "other" } }, thread.RuntimeSessionId);
            Assert.NotNull(other);
            Assert.Equal(HttpStatusCode.NoContent, (await Query(other.Token)).Status);

            var claimed = await Query(hook.Token);
            Assert.Equal(HttpStatusCode.OK, claimed.Status);
            using var result = JsonDocument.Parse(claimed.Body);
            Assert.Equal("block", result.RootElement.GetProperty("decision").GetString());
            Assert.Contains(failure.OperationId.ToString("N"), result.RootElement.GetProperty("reason").GetString(),
                StringComparison.Ordinal);
            var toolFailure = await Query(hook.Token, hookEvent: "PostToolUseFailure");
            Assert.Contains(failure.OperationId.ToString("N"), toolFailure.Body, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NoContent, (await Query(hook.Token, toolUse: "different-tool")).Status);
            Assert.Empty(probe.ExactSteers);
            // Leave another original-turn notice pending to prove it cannot be claimed after rollover.
            Assert.True(await WorkspaceSaveFailurePipe.SendAsync(pipe, failure with { OperationId = Guid.NewGuid() }, deadline.Token));
        }
        else
        {
            await delivery.ProcessSessionAsync(thread.RuntimeSessionId, default);
            await delivery.WaitForDeliveryQuiescenceAsync(deadline.Token);
            var notice = Assert.Single(probe.ExactSteers);
            Assert.Equal("original-native-turn", notice.Turn);
            Assert.Contains(failure.OperationId.ToString("N"), notice.Text, StringComparison.Ordinal);
        }

        queue.CloseTurn(thread.RuntimeSessionId, new("Idle", null, SessionTurnOutcomes.Completed, DateTimeOffset.UtcNow, 0));
        probe.Info.Status = SessionStatus.Idle;
        probe.ExactSteeringTurn = claude ? null : "next-native-turn";
        preparer.Ready = true;
        await OpenTurn("next");
        Assert.False(await WorkspaceSaveFailurePipe.SendAsync(pipe, failure, deadline.Token));
        if (claude)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await Query(probe.StartHook!.Token, toolUse: "next")).Status);
            paired = false;
            Assert.Equal(HttpStatusCode.Forbidden, (await Query(probe.StartHook.Token)).Status);
            paired = true;
            queue.CloseTurn(thread.RuntimeSessionId, new("Idle", null, SessionTurnOutcomes.Completed, DateTimeOffset.UtcNow, 0));
            probe.Info!.Status = SessionStatus.Stopped;
            probe.Info.StopReason = SessionStopReasons.UserStopped;
            var resume = start with { RuntimeSessionId = thread.RuntimeSessionId, NativeThreadId = thread.NativeThreadId };
            var resumed = await runtime.ApplyAsync(SessionRuntimeOperation.Resume, Grant(SessionRuntimeOperation.Resume, "resume", resume));
            Assert.Equal(200, resumed.Status);
            Assert.Equal(probe.StartHook, probe.ResumeHook);
        }
        else
        {
            await delivery.ProcessSessionAsync(thread.RuntimeSessionId, default);
            Assert.Single(probe.ExactSteers);
        }

        async Task<(HttpStatusCode Status, string Body)> Query(string token, string? native = null, string path = "memory/Fixture.md",
            string toolUse = "original-tool", string hookEvent = "PostToolUse")
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(host!.Address, RemoteClaudeWorkspaceSaveHook.Route))
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    session_id = native ?? thread.NativeThreadId, hook_event_name = hookEvent, tool_use_id = toolUse,
                    tool_name = "Write", cwd = launchPath, tool_input = new { file_path = Path.Combine(launchPath, path) },
                }), System.Text.Encoding.UTF8, "application/json"),
            };
            message.Headers.Add(ClaudeWorkspaceSaveHook.Header, token);
            using var reply = await client!.SendAsync(message, deadline.Token);
            return (reply.StatusCode, await reply.Content.ReadAsStringAsync(deadline.Token));
        }

        RemoteSessionRuntimeWorkspace Workspace(SessionRuntimeScope current, RemoteSessionLifecycleRequest command)
            => new(current.OwnerId, current.AccessScope, command.Revision, launchPath, "probe", provider, new("ask", "ask"), null);

        SessionRuntimeGrant Grant(SessionRuntimeOperation kind, string id, object request)
            => SessionRuntimeGrant.Issue(controller, scope, kind, id, DateTimeOffset.UtcNow.AddSeconds(30),
                JsonSerializer.SerializeToUtf8Bytes(request, Json));

        async Task OpenTurn(string id)
        {
            var command = new
            {
                revision = "revision", providerInstanceId = "probe", runtimeSessionId = thread.RuntimeSessionId,
                nativeThreadId = thread.NativeThreadId, inputUid = id, text = "Fixture input", launchTarget = target,
            };
            var reply = await runtime.ApplyAsync(SessionRuntimeOperation.SendInput, Grant(SessionRuntimeOperation.SendInput, id, command));
            Assert.Equal(202, reply.Status);
            await delivery.ProcessSessionAsync(thread.RuntimeSessionId, default);
            queue.MarkTurnActive(thread.RuntimeSessionId);
            Assert.Equal(id, queue.GetOpenWorkspaceWriterTurn(thread.RuntimeSessionId)?.TurnId);
        }
    }

    private sealed class NoticeFixturePreparer(string path) : IRemoteSessionWorkspacePreparer
    {
        internal bool Ready { get; set; } = true;
        internal bool? PreferredChild { get; private set; }
        public bool IsReady(SessionRuntimeScope scope, WorkspacePlacement workspace, string? currentPath) => Ready;
        public Task<string?> PrepareAsync(SessionRuntimeScope scope, WorkspacePlacement workspace, string? currentPath,
            bool preferChild, CancellationToken ct)
        {
            PreferredChild = preferChild;
            return Task.FromResult<string?>(path);
        }
    }

    public class NoticeContainment : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method?.Name == nameof(IHostContainment.FindByRoot) && (int)args![0]! == 430
                ? DispatchProxy.Create<IContainedTree, NoticeProcessTree>() : throw new InvalidOperationException(method?.Name);
    }

    public class NoticeProcessTree : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_IsKept" or "get_IsReaped" => false,
            nameof(IContainedTree.Tracks) => (int)args![0]! == 431 && (long)args[1]! == 500,
            nameof(IContainedTree.Refresh) => Array.Empty<(int, long)>(),
            _ => throw new InvalidOperationException(method?.Name),
        };
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (!Directory.Exists(_root)) return;
        var objects = Path.Combine(_root, "workspace", ".git", "objects");
        if (OperatingSystem.IsWindows() && Directory.Exists(objects))
        {
            foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
        Directory.Delete(_root, recursive: true);
    }

    public interface IFixtureProvider : ISessionProvider, ISessionInferenceSettings, IIdleSessionParkingProvider;

    public interface ICarriedFixtureProvider : IFixtureProvider, ICarriedSessionProvider;

    public class Provider : DispatchProxy
    {
        public UnifiedSessionInfo? Info { get; private set; }
        public int Starts { get; private set; }
        public string? ScratchDirectory { get; private set; }
        public JobProvenance? StartProvenance { get; private set; }
        public int Resumes { get; private set; }
        public int Parks { get; private set; }
        public int Inputs { get; private set; }
        public string? LastInputUid { get; private set; }
        private readonly List<UnifiedMessageRecord> _messages = [];

        public void Record(long id, string role, string uid, string text) => _messages.Add(new()
        {
            Id = id, SessionId = Info!.Id, Role = role, EventType = "text", MessageUid = uid,
            Content = text, Timestamp = DateTimeOffset.UtcNow,
        });
        public bool LoseStartReply { get; set; }
        public bool KeepInputActive { get; set; }
        public string ProviderName { get; set; } = "codex";
        public ClaudeWorkspaceSaveHook? StartHook { get; private set; }
        public ClaudeWorkspaceSaveHook? ResumeHook { get; private set; }
        public string? ExactSteeringTurn { get; set; }
        public List<(string Turn, string Text)> ExactSteers { get; } = [];
        public List<PendingSessionQuestion> Pending { get; } = [];
        public List<SessionQuestionAnswer> Answers { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_ProviderId" => ProviderName,
            "get_Capabilities" => SessionCapabilities.PersistentSessions | SessionCapabilities.Resume
                | (ExactSteeringTurn is null ? SessionCapabilities.None : SessionCapabilities.SupportsSteering),
            nameof(ISessionProvider.GetExactSteeringTurn) => ExactSteeringTurn,
            nameof(ISessionProvider.TrySteerExactTurnAsync) => Steer((string)args![1]!, (string)args[5]!),
            "get_SupportedAccessLevels" => SessionAccessLevels.All,
            nameof(ISessionProvider.GetSessionInfo) => (string?)args![0] == Info?.Id ? Info : null,
            nameof(ISessionProvider.GetSession) => (Info, _messages.ToList()),
            nameof(ISessionProvider.StartSessionAsync) => Start(args!),
            nameof(ISessionProvider.ResumeSessionAsync) => Resume(),
            nameof(ISessionProvider.GetAccessState) => new SessionAccessState(Info!.AccessLevel,
                Info.MaxAccessLevel, Info.Unattended, Info.AccessLevelBeforePlan, Info.AccessLevelSource),
            nameof(ISessionProvider.SetAccessState) => ApplyAccess((SessionAccessState)args![1]!),
            nameof(ISessionProvider.GetPendingQuestions) => Pending.ToArray(),
            nameof(ISessionProvider.SubmitQuestionAnswer) => Answer((string)args![0]!, (SessionQuestionAnswer)args[1]!),
            nameof(ISessionProvider.GetBackgroundTasks) => Array.Empty<BackgroundTaskInfo>(),
            nameof(ISessionInferenceSettings.BindingModelId) => (string?)args![0],
            nameof(ISessionInferenceSettings.GetInferenceOptionsAsync) => Task.FromResult(
                new SessionInferenceOptions("probe-model", "low", [new("probe-model", "Probe", "low", ["low"])])),
            nameof(ISessionProvider.TrySendInputAsync) => Send((string?)args![3]),
            nameof(IIdleSessionParkingProvider.TryParkIdleSessionAsync) => Park((string)args![1]!),
            nameof(ICarriedSessionProvider.ImportCarriedSession) => Import((CarriedSessionImport)args![0]!),
            _ => throw new InvalidOperationException(method?.Name),
        };

        private QuestionAnswerResult Answer(string sessionId, SessionQuestionAnswer answer)
        {
            if (sessionId != Info?.Id || Pending.RemoveAll(question => question.RequestId == answer.RequestId) != 1)
                return QuestionAnswerResult.RequestNotFound;
            Answers.Add(answer);
            return answer.Decision == SessionPermissionDecisions.Deny ? QuestionAnswerResult.Denied : QuestionAnswerResult.Allowed;
        }

        private Task<UnifiedSessionInfo?> Start(object?[] args)
        {
            Starts++;
            ScratchDirectory = (string?)args[13];
            StartProvenance = (JobProvenance?)args[12];
            Info = new UnifiedSessionInfo
            {
                Id = SessionHandoffScope.Current!.RuntimeSessionId,
                Provider = ProviderName, ProviderEntity = (string?)args[10],
                ProjectName = "fixture", ProjectPath = (string)args[0]!, UserId = (string?)args[2],
                ProviderSessionId = "fixture-native-thread", Status = SessionStatus.Idle,
                AccessLevel = SessionAccessScope.Current!.AccessLevel, MaxAccessLevel = SessionAccessScope.Current.MaxAccessLevel,
            };
            StartHook = ClaudeWorkspaceSaveHookScope.For(Info.Id);
            if (!LoseStartReply) return Task.FromResult<UnifiedSessionInfo?>(Info);
            LoseStartReply = false;
            return Task.FromException<UnifiedSessionInfo?>(new IOException("simulated lost reply after durable provider start"));
        }

        /// <summary>The old node zero's row: session id, native thread, owner and folder.</summary>
        public (string Id, string Native, string Owner, string Folder)? Carried { get; set; }
        public List<CarriedSessionImport> Imports { get; } = [];

        private CarriedSessionImportResult Import(CarriedSessionImport import)
        {
            Imports.Add(import);
            if (Info is { } existing)
                return existing.Id == import.RuntimeSessionId && existing.ProviderSessionId == import.NativeSessionId
                    ? CarriedSessionImportResult.AlreadyImported : CarriedSessionImportResult.NativeMismatch;
            if (Carried is not { } old || old.Id != import.CarriedSessionId) return CarriedSessionImportResult.NotFound;
            if (old.Native != import.NativeSessionId) return CarriedSessionImportResult.NativeMismatch;
            if (old.Owner != import.OwnerId) return CarriedSessionImportResult.OwnerMismatch;
            if (!Directory.Exists(old.Folder)) return CarriedSessionImportResult.ProjectPathMissing;
            Info = new UnifiedSessionInfo
            {
                Id = import.RuntimeSessionId, Provider = ProviderName, ProviderEntity = import.ProviderInstanceId,
                ProjectName = "carried", ProjectPath = old.Folder, UserId = import.OwnerId, ProviderSessionId = old.Native,
                Status = SessionStatus.Stopped, StopReason = SessionStopReasons.UserStopped,
                AccessLevel = import.AccessLevel, MaxAccessLevel = import.MaxAccessLevel,
            };
            return CarriedSessionImportResult.Imported;
        }

        private Task<SessionInputDeliveryResult> Send(string? uid)
        {
            Inputs++;
            LastInputUid = uid;
            if (KeepInputActive) Info!.Status = SessionStatus.Active;
            return Task.FromResult(SessionInputDeliveryResult.Accepted());
        }

        private Task<SessionInputDeliveryResult> Steer(string turn, string text)
        {
            if (turn != ExactSteeringTurn) return Task.FromResult(SessionInputDeliveryResult.NotSteerable());
            ExactSteers.Add((turn, text));
            return Task.FromResult(SessionInputDeliveryResult.Accepted());
        }

        private Task<bool> Park(string reason)
        {
            Parks++;
            Info!.Status = SessionStatus.Stopped;
            Info.StopReason = reason;
            return Task.FromResult(true);
        }

        private bool ApplyAccess(SessionAccessState state)
        {
            Info!.AccessLevel = state.AccessLevel;
            Info.MaxAccessLevel = state.MaxAccessLevel;
            Info.AccessLevelSource = state.Source;
            return true;
        }

        private Task<UnifiedSessionInfo?> Resume()
        {
            Resumes++;
            ResumeHook = ClaudeWorkspaceSaveHookScope.For(Info!.Id);
            Info.Status = SessionStatus.Idle;
            Info.StopReason = null;
            return Task.FromResult<UnifiedSessionInfo?>(Info);
        }
    }
}
