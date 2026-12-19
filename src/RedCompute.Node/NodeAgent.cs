using System.Security.Cryptography;
using System.Text.Json.Nodes;
using RedCompute.Core.Storage;
using RedCompute.Node.Assets;
using RedCompute.Node.Credentials;
using RedCompute.Node.Link;
using RedCompute.Node.Pairing;
using RedCompute.Node.Reports;
using RedCompute.Node.Runtimes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Assets;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Noise;
using RedCompute.NodeLink.Workspaces;
#if LEAF_NODE_WINFSP
using RedCompute.Node.Workspaces;
#endif
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node;

/// <summary>Everything a verb or the agent needs, injectable for tests.</summary>
public sealed class NodeEnvironment
{
    public required NodePaths Paths { get; init; }
    public required IExecutionHost Host { get; init; }
    public required INodeKeyStores KeyStores { get; init; }
    public required NodeLog Log { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public Func<NodeServerClient> ServerClient { get; init; } = () => new NodeServerClient();
    public IProbeRunner? ProbeRunner { get; init; }
    public LinkOptions Link { get; init; } = LinkOptions.Default;
    public ReconnectBackoff? Backoff { get; init; }

    /// <summary>Tests: dial something other than the real WebSocket (an in-process server).</summary>
    public Func<NodePairing, Func<ECDsa>, Func<CancellationToken, Task<ILinkTransport>>>? Dial { get; init; }

    /// <summary>How often the agent pushes a hardware report, and re-probes the CLIs (design 2.4).</summary>
    public TimeSpan HardwareReportInterval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan CliReprobeInterval { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Reap the probe trees an earlier run left (the containment ledger boot sweep, design 2.4). Tests
    /// turn it off: their process has no ledgers of its own.
    /// </summary>
    public bool SweepContainmentAtStart { get; init; } = true;

    /// <summary>How often the agent probes its runtimes' health (Phase 4 design 2.4).</summary>
    public TimeSpan RuntimeProbeInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Tests: what a managed runtime launches, instead of the shared recipe.</summary>
    public Func<RuntimeRegistration, PluginSdk.Hosting.HostSpawnSpec>? RuntimeSpec { get; init; }

    /// <summary>Tests: the runtimes' health probe, instead of GET /system_stats.</summary>
    public Func<RuntimeRegistration, CancellationToken, Task<bool>>? RuntimeProbe { get; init; }

    /// <summary>Tests: how a runtime's helper (the WSL process-group stop) is launched, instead of this machine.</summary>
    public Func<PluginSdk.Hosting.HostSpawnSpec, PluginSdk.Hosting.IHostProcess?>? RuntimeHelper { get; init; }

    /// <summary>The first and the longest wait before a kept runtime that exited is started again (slice 1b).</summary>
    public (TimeSpan First, TimeSpan Longest) RuntimeRestart { get; init; } = (TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5));

    /// <summary>The first and the longest wait between key-proof adoption attempts during their first hour.</summary>
    public (TimeSpan First, TimeSpan Longest) AdoptionRetry { get; init; } = (TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60));

    /// <summary>Tests: the transfer host's OS, installer runner and receiver, instead of this machine's.</summary>
    public Transfer.TransferHostOptions? Transfer { get; init; }

    public NodeStateStore StateStore => _state ??= new NodeStateStore(Host, Paths);
    private NodeStateStore? _state;

    public AuditLog Audit => _audit ??= new AuditLog(Paths.Audit, Time);
    private AuditLog? _audit;
}

/// <summary>
/// The background agent (<c>leaf-node run</c>, design 2.2): reads <c>node.json</c>, keeps the link while
/// paired, pushes reports, answers the control channel, and on revocation runs the kill switch, deletes its
/// key and spool, records why, and stops dialling (design 3.5). It keeps running unpaired, so a later
/// <c>leaf-node pair</c> reloads it.
/// <para>
/// Which revocation it acts on depends on the pin. A node that pinned the server's link key (E2E) acts only on the
/// server's sealed, in-band verdict (<c>link.verdict</c>, or the welcome's refusal). A close 4403 or an HTTP 403/404
/// could come from anything on the path, so for that node they mean "revoked, unverified": nothing is deleted, the
/// link retries with backoff, and its owner can run <c>leaf-node unpair</c>. A node that never pinned still treats
/// them as before (design 1b.10, the migration).
/// </para>
/// </summary>
public sealed class NodeAgent : IAsyncDisposable
{
    private readonly NodeEnvironment _env;
    private readonly NodeReporter _reporter;
    private readonly RuntimeManager _runtimes;
    private readonly Build.BuildRuntimeHost _build;
    private readonly ForwardHost _forward;
    private readonly AssetStoreHost _assets;
    private readonly Transfer.TransferHost _transfer;
#if LEAF_NODE_WINFSP
    private WorkspaceNodeProjection? _workspaceProjection;
#endif
    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _linkRun;
    private LinkClient? _client;
    private NodeLinkHandler? _handler;
    private NodePairing? _pairing;
    private TaskCompletionSource _reload = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset? _statusSince;
    private string _linkStatus = "not-paired";
    private string? _linkReason;

    public NodeAgent(NodeEnvironment env)
    {
        _env = env;
        _reporter = new NodeReporter(env.Host, env.ProbeRunner ?? new HostProbeRunner(env.Host), env.Time);
        _runtimes = new RuntimeManager(env, env.RuntimeSpec, env.RuntimeProbe);
        _build = new Build.BuildRuntimeHost(env);
        ForwardTarget = new RuntimeForwardTarget(_runtimes, env.Time, ActiveSessionPairing, _build);
        _forward = new ForwardHost(ForwardTarget, audit: entry => env.Audit.Record("forward", entry.Path, entry.Outcome,
            $"{entry.Runtime} {entry.Mode}{(entry.Method is null ? "" : " " + entry.Method)} status {entry.Status?.ToString() ?? "-"}"
            + $" request {entry.RequestBytes} B response {entry.ResponseBytes} B"));
        _runtimes.Changed += OnRuntimeChanged;
        AssetStore = new AssetStore(env.Paths, env.Time);
        _assets = new AssetStoreHost(AssetStore, ActiveSessionPairing, env.Audit, env.Log, env.Time) { StoreChanged = ReportStoreSoon };
        _transfer = new Transfer.TransferHost(env.Paths, env.Log, env.Audit, env.Time, env.Transfer);
        _transfer.Attach(() => Client?.Session);
        LocalTransfer = new Transfer.LocalTransferControl(this, env);
    }

    /// <summary>Transfer ownership, slice 1b: what RedCompute on this machine asks its own user's leaf-node.</summary>
    internal Transfer.LocalTransferControl LocalTransfer { get; }

    /// <summary>Transfer ownership, slice 1a: the receiver RedLeaf and its forward, over <c>leaf.transfer.v1</c>.</summary>
    public Transfer.TransferHost Transfer => _transfer;

    /// <summary>The pairing's store of Leaf files (S8): the owner's local CLI turns it on or off; the link writes under grants.</summary>
    public AssetStore AssetStore { get; }

    /// <summary>Reads, writes and deletes of the store over <c>asset.store.v1</c>.</summary>
    public AssetStoreHost Assets => _assets;

    /// <summary>The shortest time between two store reports (design B9: at most one per 10 s).</summary>
    internal static readonly TimeSpan StoreReportInterval = TimeSpan.FromSeconds(10);

    private DateTimeOffset _lastStoreReport = DateTimeOffset.MinValue;
    private int _storeReportPending;

    /// <summary>A write or delete changed the store: report its figures now, or once the interval since the last report ends.</summary>
    private void ReportStoreSoon()
    {
        if (Interlocked.Exchange(ref _storeReportPending, 1) != 0) return;
        var wait = _lastStoreReport + StoreReportInterval - _env.Time.GetUtcNow();
        _ = Task.Run(async () =>
        {
            try
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _env.Time);
            }
            finally
            {
                Volatile.Write(ref _storeReportPending, 0);
            }
            await PushStoreAsync(null);
        });
    }

    /// <summary>
    /// The store's figures as a <c>node.report</c> <c>{"assetStore": {quotaBytes, usedBytes, freeBytes, files}}</c>, on a session
    /// that negotiated <c>asset.store.v1</c> (at its start, and after writes and deletes).
    /// </summary>
    private async Task PushStoreAsync(LinkSession? session)
    {
        NodePairing? pairing;
        LinkClient? client;
        lock (_gate)
        {
            pairing = _pairing;
            client = _client;
        }
        session ??= client?.Session;
        if (pairing is null || session is not { IsAttached: true } || !session.HasFeature(LinkFeatures.AssetStoreV1)) return;
        _lastStoreReport = _env.Time.GetUtcNow();
        try
        {
            var figures = AssetStore.Figures(pairing.NodeId);
            await PushAsync(session, new JsonObject
            {
                ["assetStore"] = new JsonObject
                {
                    ["quotaBytes"] = figures.QuotaBytes,
                    ["usedBytes"] = figures.UsedBytes,
                    ["freeBytes"] = figures.FreeBytes,
                    ["files"] = figures.Files,
                },
            });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _env.Log.Warn($"Store report: {error.Message}");
        }
    }

    /// <summary>How long the agent lets the RESETs of withdrawn reads go out before it sets the link up again.</summary>
    internal static readonly TimeSpan AssetRelinkGrace = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The owner turned the store on or off or changed its quota (<c>leaf-node storage …</c>): operations in flight end at
    /// once (RESET <c>asset_withdrawn</c>), and shortly after the link is set up again, so its hello lists
    /// <c>asset.store.v1</c> exactly while the store is on. Until then an operation is refused by the state it loads.
    /// </summary>
    public int AssetsChanged()
    {
        var reset = _assets.ResetAll(AssetErrors.Withdrawn, "The node's owner changed the store of Leaf files.");
        _env.Audit.Record("local", "asset-store-changed", "done", $"{reset} operation(s) ended");
        _ = Task.Delay(AssetRelinkGrace, _env.Time).ContinueWith(_ => Reload(), TaskScheduler.Default);
        return reset;
    }

    internal Task<JsonObject> HandleWorkspaceControlAsync(JsonObject request, CancellationToken ct)
    {
#if LEAF_NODE_WINFSP
        if (Volatile.Read(ref _workspaceProjection) is { } projection)
            return projection.HandleControlAsync(request, ct);
#endif
        return Task.FromResult(new JsonObject { ["ready"] = false });
    }

    private NodePairing? ActiveSessionPairing()
    {
        lock (_gate)
            return _client?.Status == LinkClientStatus.Online && _linkRun is { IsCancellationRequested: false }
                ? _pairing
                : null;
    }

    /// <summary>The runtimes the owner registered here, and what the agent started from them.</summary>
    public RuntimeManager Runtimes => _runtimes;

    public ForwardHost Forward => _forward;

    /// <summary>What the forward reaches: the runtimes' allowlists, and the prompts the server submitted through it.</summary>
    public RuntimeForwardTarget ForwardTarget { get; }

    /// <summary>Every runtime change goes to the server as <c>runtime.changed</c>, so it never polls (design 2.4).</summary>
    private void OnRuntimeChanged(PluginSdk.Hosting.HostRuntime runtime)
    {
        if (Client?.Session is not { IsAttached: true } session || !session.HasFeature(LinkFeatures.RuntimeV1)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // A reload and a probe can publish the same runtime concurrently.
                await session.NotifyAsync(RuntimeRpc.Changed, RuntimeManager.Json(_runtimes.Status(runtime.Id) ?? runtime));
            }
            catch (Exception error) when (error is LinkRpcException or LinkClosedException or ObjectDisposedException
                                              or InvalidOperationException or LinkChannelResetException)
            {
                // the server lists the runtimes again when the link comes back
            }
        });
    }

    public LinkClient? Client { get { lock (_gate) return _client; } }
    public NodeLinkHandler? Handler { get { lock (_gate) return _handler; } }

    /// <summary>Completes each time the link status changes (tests wait on it).</summary>
    public event Action<string, string?>? LinkStatusChanged;

    /// <summary>Runs until <paramref name="ct"/>: one link per pairing, re-read on <see cref="Reload"/>.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        _env.Log.Info($"leaf-node {AgentIdentity.Version} started ({AgentIdentity.Os} {AgentIdentity.Arch}).");
        if (_env.SweepContainmentAtStart)
        {
            try
            {
                var swept = _env.Host.Containment.SweepLedgers();
                if (swept > 0) _env.Log.Info($"Reaped {swept} probe tree(s) an earlier run left.");
            }
            catch (Exception error)
            {
                _env.Log.Warn($"Containment sweep: {error.Message}");
            }
        }
        try
        {
            // What an earlier agent started keeps running across a restart: adopt it, never start a second one.
            _runtimes.Load();
        }
        catch (NodeCommandException error)
        {
            _env.Log.Error(error.Message);
        }
        _runtimes.StartHealthLoop(_env.RuntimeProbeInterval);
        // The owner may have withdrawn the permission while no agent ran (install --disallow-leaf-transfer).
        if (!_transfer.Allowed) _transfer.ScheduleStop("transfer not allowed");

        while (!ct.IsCancellationRequested)
        {
            Task reload;
            lock (_gate) reload = _reload.Task;
            // An unpair in progress finishes before node.json is read again.
            await _lifecycle.WaitAsync(ct);
            _lifecycle.Release();
            var state = _env.StateStore.Load();
            // Kept runtimes serve the paired server: up while paired, held while not (slice 1b).
            await _runtimes.SetKeepUpAsync(state.Pairing is not null);
            if (state.Pairing is null && NodeCommands.ReadyAdoption(_env, state) is { } adoption
                && _adoptionRefused != adoption.ChallengeSha256)
            {
                // Transfer ownership, slice 1b: the custody is sealed, so pair with the moved Leaf by key proof as soon
                // as it took over (it answers "not yet" until then). No person, no code.
                var wait = await TryAdoptAsync(adoption, ct);
                if (wait is { } delay) await Task.WhenAny(reload, Task.Delay(delay, _env.Time, ct).ContinueWith(_ => { }));
                continue;
            }
            if (state.Pairing is null)
            {
                if (_adoptionRefused is null || _adoptionRefused != state.PendingAdoption?.ChallengeSha256)
                    SetLinkStatus(state.Ended is null ? "not-paired" : state.Ended.Reason, null);
                await Task.WhenAny(reload, Task.Delay(Timeout.Infinite, ct));
                continue;
            }

            try
            {
                await RunLinkAsync(state.Pairing, reload, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (NodeCommandException error)
            {
                _env.Log.Error(error.Message);
                SetLinkStatus("error", error.Message);
                await Task.WhenAny(reload, Task.Delay(TimeSpan.FromMinutes(1), _env.Time, ct).ContinueWith(_ => { }));
            }
        }
    }

    private string? _adoptionRefused;
    private string? _adoptingFor;
    private int _adoptionAttempts;
    private DateTimeOffset _adoptingSince;

    /// <summary>How long the agent tries every minute at most before it slows to every ten minutes.</summary>
    public static readonly TimeSpan AdoptionEagerWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// One key-proof adoption attempt. Null on success (the pairing is recorded and the loop links); otherwise how long to
    /// wait before the next one: 15 s doubling to a minute during the first hour, then ten minutes (<see cref="NodeEnvironment.AdoptionRetry"/>; a transfer that never
    /// completes, or whose discard did not reach this PC, costs one small request per ten minutes). A final refusal stops
    /// the attempts for that challenge until something reloads the agent (a CLI pair, a new custody).
    /// </summary>
    private async Task<TimeSpan?> TryAdoptAsync(PendingMoveAdoption adoption, CancellationToken ct)
    {
        if (_adoptingFor != adoption.ChallengeSha256)
        {
            (_adoptingFor, _adoptionAttempts, _adoptingSince) = (adoption.ChallengeSha256, 0, _env.Time.GetUtcNow());
        }
        SetLinkStatus("adopting", $"waiting for {adoption.ReceiverOrigin} to take over this Leaf");
        try
        {
            var pairing = await NodeCommands.AdoptByKeyProofAsync(_env, null, ct);
            _env.Log.Info($"Paired by key proof as {pairing.NodeId} with {pairing.ServerOrigin}.");
            // The runtimes this PC ran as node zero were registered with the pairing: read them, keep them up.
            await _runtimes.ReloadAsync();
            _adoptingFor = null;
            return null;
        }
        catch (AdoptionPairingException error) when (error.Retryable)
        {
            _adoptionAttempts++;
            var eager = _env.Time.GetUtcNow() - _adoptingSince < AdoptionEagerWindow;
            var (first, longest) = _env.AdoptionRetry;
            var delay = eager
                ? TimeSpan.FromTicks(Math.Min(longest.Ticks, first.Ticks << Math.Min(_adoptionAttempts - 1, 8)))
                : TimeSpan.FromMinutes(10);
            if (error.RetryAfter is { } after && after > delay) delay = after;
            if (_adoptionAttempts == 1 || _adoptionAttempts % 30 == 0)
                _env.Log.Info($"Adoption by {adoption.ReceiverOrigin}: {error.Code}; trying again in {delay.TotalSeconds:0} s.");
            return delay;
        }
        catch (NodeCommandException error)
        {
            _adoptionRefused = adoption.ChallengeSha256;
            _env.Log.Warn($"Adoption by {adoption.ReceiverOrigin} refused ({error.Code}): {error.Message}");
            _env.Audit.Record("local", "pair", "adoption-refused", error.Code);
            SetLinkStatus("adoption-refused", error.Message);
            return TimeSpan.Zero;
        }
    }

    /// <summary>Re-reads <c>node.json</c>: after a pairing, or after an unpair the CLI did.</summary>
    public void Reload()
    {
        TaskCompletionSource previous;
        _adoptionRefused = null; // a new custody or a CLI pairing: key proof may be tried again
        lock (_gate)
        {
            previous = _reload;
            _reload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _linkRun?.Cancel();
        }
        previous.TrySetResult();
    }

    private async Task RunLinkAsync(NodePairing pairing, Task reload, CancellationToken ct)
    {
        var store = _env.KeyStores.ForKeyRef(pairing.KeyRef);
        ECDsa OpenKey() => store.Open(pairing.KeyRef, pairing.ServerOrigin)
                           ?? throw new NodeCommandException("key_missing",
                               $"The node key ({pairing.KeyRef}) is gone. Pair again: leaf-node unpair, then leaf-node pair.");
        using (OpenKey()) { } // fail now, not at the first dial

        // E2E (P0.5c): a pinned node always encrypts to its pin and never sends plaintext; the identity key signs
        // the binding of its link key into each handshake.
        using var linkKey = pairing.LinkPin is null ? null
            : store.OpenLinkKey(pairing.KeyRef, pairing.ServerOrigin)
              ?? throw new NodeCommandException("link_key_missing",
                  "This node's link key is gone. Ask its owner for a re-pin code, then run: leaf-node repin --code <code>.");
        if (pairing.LinkPin is { Protocol: var pinned } && pinned != NoiseProtocol.Name)
            throw new NodeCommandException("link_protocol_unsupported",
                $"This node's link is pinned to {pinned}, which leaf-node {AgentIdentity.Version} does not speak. Update leaf-node; it never falls back.");
        var secure = pairing.LinkPin is { } pin ? Secure(pairing, pin.PublicKeyBytes(), linkKey!, OpenKey) : null;

        var dial = _env.Dial?.Invoke(pairing, OpenKey) ?? new NodeDialer(pairing, OpenKey, _env.Time).DialAsync;
        var snapshotWorker = new NodeAssetSnapshotWorker(_env.Paths, AssetStore, _env.Log, _env.Host);
        var snapshot = new NodeAssetSnapshotHost(pairing.NodeId, snapshotWorker, _env.Log);
        var handler = new NodeLinkHandler(pairing.NodeId, _reporter, _env.Audit, _env.Log, () => pairing.CredentialStore,
            (session, clis) => PushAsync(session, new JsonObject { ["clis"] = clis }), _runtimes, _forward, _assets,
            new LeafNodeScratch(_env.Paths.Data, _env.Paths.Anchor))
        {
            Snapshot = snapshot,
            Transfer = _transfer,
            StorageLocations = (after, ct) => NodeStorageLocationReport.ReadPage(_env.Paths, pairing, _env.Time, after, ct),
        };
        IReadOnlyList<string> FeaturesForLink()
        {
            var assetsEnabled = _assets.ShouldAdvertise(pairing.NodeId);
            IReadOnlyList<string> features = AgentIdentity.FeaturesFor(assetsEnabled);
            if (assetsEnabled && secure is not null && snapshotWorker.Available)
                features = [.. features, AssetSnapshotLink.Feature];
            // Transfer ownership: only with the owner's local permission, and only on a link encrypted to the pinned key.
            if (secure is not null && _transfer.Allowed)
                features = [.. features, LinkFeatures.LeafTransferV1];
#if LEAF_NODE_WINFSP
            if (secure is not null && OperatingSystem.IsWindows() && WorkspaceNodeProjection.NativeAvailable())
                features = [.. features, WorkspaceProjectionProtocol.Feature];
#endif
            return features;
        }

        var client = new LinkClient(new LinkClientOptions
        {
            NodeId = pairing.NodeId,
            Agent = AgentIdentity.Info,
            Handler = handler,
            Dial = dial,
            Features = AgentIdentity.Features,
            CurrentFeatures = FeaturesForLink,
            Link = _env.Link,
            Backoff = _env.Backoff,
            Secure = secure,
        });
#if LEAF_NODE_WINFSP
        await using var projection = secure is not null && OperatingSystem.IsWindows()
            ? new WorkspaceNodeProjection(_env.Paths, pairing.NodeId,
                Guid.TryParseExact(pairing.ServerInstallId, "N", out var installation) && installation != Guid.Empty ? installation : null,
                () => client.Session,
                Environment.GetEnvironmentVariable("LEAF_NODE_WORKSPACE_TRACE") == "1" ? _env.Log : null) : null;
        Volatile.Write(ref _workspaceProjection, projection);
#endif
        client.StatusChanged += (status, reason) => OnClientStatus(client, status, reason);
        client.SessionStarted += PushStoreAsync;
        // Unarmed: the kernel's arm lease ended or was withdrawn, or the owner withdrew the permission, so this new session
        // does not list leaf.transfer.v1: forwards and a preparation end at once; a receiver this node prepared that was
        // not promoted is stopped only if no session lists the feature again within the grace.
        client.SessionStarted += session =>
        {
            // Not armed yet is not a disarm: after the source's restart the first session may precede its re-arm, and in a
            // real switch the source is down for good after the grant. The stop waits the grace, and any guard still applies.
            if (session.HasFeature(LinkFeatures.LeafTransferV1)) _transfer.Armed();
            else _transfer.Unarmed("transfer_not_armed", "The server does not arm a transfer on this node.");
            return Task.CompletedTask;
        };

        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            _client = client;
            _handler = handler;
            _pairing = pairing;
            _linkRun = run;
        }
        if (reload.IsCompleted) run.Cancel();
        _env.Log.Info($"Linking {pairing.NodeId} to {pairing.ServerOrigin}.");

        var reports = ReportLoopAsync(client, pairing, run.Token);
        var adoptionAudit = secure is null ? Task.CompletedTask : Task.Run(() => AuditAdoptedAssetsAsync(pairing, run.Token));
        try
        {
            await client.RunAsync(run.Token);
        }
        finally
        {
            run.Cancel();
            try
            {
                await Task.WhenAll(reports, adoptionAudit);
            }
            catch (OperationCanceledException)
            {
            }
#if LEAF_NODE_WINFSP
            Volatile.Write(ref _workspaceProjection, null);
#endif
            await client.DisposeAsync();
            lock (_gate)
            {
                _client = null;
                _handler = null;
                _linkRun = null;
            }
        }

        if (client.Status == LinkClientStatus.Refused)
        {
            // Revoked or forgotten by the server (design 3.5 step 4).
            var reason = client.StatusReason is "node_unknown" ? "unknown" : "revoked";
            handler.KillAll();
            await _runtimes.StopAllManagedAsync(reason);
            await ForgetAsync(pairing, reason, callServer: false, CancellationToken.None);
            _env.Log.Warn(reason == "revoked"
                ? $"The server revoked this node ({client.StatusReason}). Its key and spool are deleted; pair again to reconnect."
                : $"The server does not know this node ({client.StatusReason}). Its key is deleted; pair again to reconnect.");
        }
    }

    private async Task AuditAdoptedAssetsAsync(NodePairing pairing, CancellationToken ct)
    {
        try
        {
            if (await AssetStore.AuditAdoptionAsync(pairing.NodeId, ct) is { } audit)
                _env.Audit.Record("local", "asset-store-adoption-audit", "verified",
                    $"{audit.Files} files and {audit.Bytes} bytes for catalogue {audit.CatalogueSha256}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or AssetRefusedException)
        {
            _env.Log.Warn($"The adopted asset audit stopped. The verified generations stay protected. {error.Message}");
        }
    }

    /// <summary>The Noise initiator for a pinned node (design 1b.2, 1b.4).</summary>
    internal static Func<ILinkTransport, CancellationToken, Task<ILinkTransport>> Secure(NodePairing pairing, byte[] serverKey,
        NoiseKeyPair linkKey, Func<ECDsa> identity)
        => async (transport, ct) => await NoiseLink.InitiateAsync(transport, new NoiseInitiatorOptions
        {
            NodeId = pairing.NodeId,
            LocalStatic = linkKey,
            ServerStatic = serverKey,
            Binding = binding => NoiseBinding.Payload(binding, bytes =>
            {
                using var key = identity();
                return key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }),
        }, ct);

    /// <summary>What the owner reads when the encrypted link cannot be set up (design 1b.7).</summary>
    internal static string RepinAdvice(string? reason) => reason switch
    {
        _ when reason?.Contains(NoiseLink.KeyUnknown) == true || reason?.Contains(NoiseLink.KeyMismatch) == true =>
            "The server's link key is not the one this node pinned. It will not connect until its owner gives it a re-pin code: leaf-node repin --code <code>.",
        _ when reason?.Contains(NoiseLink.E2eRequired) == true =>
            "The server requires an encrypted link, and this node has no pinned link key. Ask its owner for a re-pin code: leaf-node repin --code <code>.",
        _ when reason?.Contains(NoiseLink.IdentityInvalid) == true =>
            "The server could not tie this node's link key to its identity. Ask its owner for a re-pin code: leaf-node repin --code <code>.",
        _ => "The encrypted link could not be set up. Ask the node's owner for a re-pin code: leaf-node repin --code <code>.",
    };

    /// <summary>What the owner reads when a pinned node was told "revoked" by something it cannot authenticate.</summary>
    internal static string UnverifiedAdvice(string? reason)
        => (reason?.Contains(LinkVerdicts.Unknown) == true
               ? "The server says it does not know this node"
               : "The server says this node was revoked")
           + ", but not on the encrypted link, so the answer could have come from anything on the path. Nothing is "
           + "deleted, and it keeps trying with backoff. If its owner did revoke or remove it, run: leaf-node unpair.";

    private void OnClientStatus(LinkClient client, LinkClientStatus status, string? reason)
    {
        var text = status switch
        {
            LinkClientStatus.Connecting => "connecting",
            LinkClientStatus.Online => "online",
            LinkClientStatus.Offline => "offline",
            LinkClientStatus.Refused => "refused",
            LinkClientStatus.NeedsUpdate => "needs-update",
            LinkClientStatus.NeedsRepin => "needs-repin",
            LinkClientStatus.RevokedUnverified => "revoked-unverified",
            _ => "stopped",
        };
        if (status == LinkClientStatus.Online) _env.Log.Info($"Link online ({reason}).");
        else if (status == LinkClientStatus.NeedsRepin) _env.Log.Warn($"{RepinAdvice(reason)} ({reason})");
        else if (status == LinkClientStatus.RevokedUnverified) _env.Log.Warn($"{UnverifiedAdvice(reason)} ({reason})");
        else if (status is LinkClientStatus.Offline or LinkClientStatus.Refused or LinkClientStatus.NeedsUpdate or LinkClientStatus.NeedsRepin)
            _env.Log.Info($"Link {text}{(reason is null ? "" : $": {reason}")}.");
        SetLinkStatus(text, reason);
    }

    private void SetLinkStatus(string status, string? reason)
    {
        bool changed;
        lock (_gate)
        {
            changed = _linkStatus != status || _linkReason != reason;
            if (_linkStatus != status) _statusSince = _env.Time.GetUtcNow();
            _linkStatus = status;
            _linkReason = reason;
        }
        if (changed) LinkStatusChanged?.Invoke(status, reason);
    }

    /// <summary>Hardware every minute, the CLIs at start and every 30 minutes when they changed (design 2.4).</summary>
    private async Task ReportLoopAsync(LinkClient client, NodePairing pairing, CancellationToken ct)
    {
        var nextCli = _env.Time.GetUtcNow();
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(_env.HardwareReportInterval, _env.Time, ct);
            if (client.Session is not { IsAttached: true } session) continue;
            try
            {
                var report = new JsonObject();
                if (session.HasFeature(LinkFeatures.HardwareV1))
                    report["hardware"] = await _reporter.HardwareReportAsync(pairing.NodeId, ct);
                if (session.HasFeature(LinkFeatures.CliV1) && _env.Time.GetUtcNow() >= nextCli)
                {
                    nextCli = _env.Time.GetUtcNow() + _env.CliReprobeInterval;
                    var (clis, changed) = await _reporter.ReprobeAsync(ct);
                    if (changed) report["clis"] = clis;
                }
                if (report.Count > 0) await PushAsync(session, report);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _env.Log.Warn($"Report: {error.Message}");
            }
        }
    }

    private static async Task PushAsync(LinkSession session, JsonObject report)
    {
        try
        {
            await session.NotifyAsync(NodeLinkHandler.Report, report);
        }
        catch (Exception error) when (error is LinkRpcException or LinkClosedException or ObjectDisposedException
                                          or InvalidOperationException)
        {
            // the next report carries it
        }
    }

    /// <summary>
    /// Ends this pairing locally: optionally tells the server (the signed unpair), then deletes the key,
    /// empties the spool and writes how it ended into <c>node.json</c>.
    /// </summary>
    public async Task<bool> ForgetAsync(NodePairing pairing, string reason, bool callServer, CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct);
        try
        {
            return await NodeLifecycle.ForgetAsync(_env, pairing, reason, callServer, ct);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>The <c>unpair</c> verb when the agent runs: say goodbye on the link, stop it, then forget.</summary>
    public async Task<JsonObject> UnpairAsync(CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct);
        bool confirmed;
        NodePairing pairing;
        try
        {
            var state = _env.StateStore.Load();
            pairing = state.Pairing ?? throw new NodeCommandException("not_paired", "This node is not paired.");
            await SayByeAsync("unpair");
            lock (_gate) _linkRun?.Cancel();
            await _runtimes.StopAllManagedAsync("unpaired");
            confirmed = await NodeLifecycle.ForgetAsync(_env, pairing, "unpaired", callServer: true, ct);
        }
        finally
        {
            _lifecycle.Release();
        }
        Reload();
        return new JsonObject { ["ok"] = true, ["nodeId"] = pairing.NodeId, ["serverConfirmed"] = confirmed };
    }

    /// <summary>
    /// The transfer target became node zero (transfer ownership, slice 1b): the receiver this node prepared was promoted,
    /// and the moved Leaf, now served from this machine, retired this node's row. The pairing ends here without calling
    /// the old server (it is fenced): the link stops, the runtimes the agent started stop, the keys and the spool go, and
    /// <c>leaf-node status</c> says why. Only for exactly this node id and the Leaf install id its pairing recorded, and
    /// only on a machine where this node prepared a receiver. Asking again after it ended answers the same.
    /// </summary>
    public async Task<JsonObject> RetireAsync(string nodeId, string leafInstallId, CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct);
        NodePairing pairing;
        try
        {
            var state = _env.StateStore.Load();
            if (state.Pairing is null)
            {
                if (state.Ended is { Reason: PromotedReason } ended && ended.NodeId == nodeId)
                    return new JsonObject { ["ok"] = true, ["nodeId"] = nodeId, ["retired"] = true, ["already"] = true };
                throw new NodeCommandException("not_paired", "This node is not paired.", NodeExitCodes.Refused);
            }
            pairing = state.Pairing;
            if (pairing.NodeId != nodeId)
                throw new NodeCommandException("node_mismatch", "This machine's Leaf Node is paired as another node.", NodeExitCodes.Refused);
            if (pairing.ServerInstallId != leafInstallId)
                throw new NodeCommandException("install_id_mismatch", "This machine's Leaf Node belongs to another Leaf.", NodeExitCodes.Refused);
            if (_transfer.Layout?.Marker() is null)
                throw new NodeCommandException("receiver_not_prepared", "This node prepared no receiving RedLeaf on this machine.", NodeExitCodes.Refused);
            lock (_gate) _linkRun?.Cancel();
            _transfer.ResetAll("node_retired", "This machine became the Leaf's server.", stopReceiver: false);
            await _runtimes.StopAllManagedAsync(PromotedReason);
            await NodeLifecycle.ForgetAsync(_env, pairing, PromotedReason, callServer: false, ct);
            _env.Log.Info($"This machine became its Leaf's server: the node pairing {pairing.NodeId} ended.");
        }
        finally
        {
            _lifecycle.Release();
        }
        Reload();
        return new JsonObject { ["ok"] = true, ["nodeId"] = pairing.NodeId, ["retired"] = true, ["already"] = false };
    }

    /// <summary>Why a pairing ended when its machine became the Leaf's server (<see cref="RetireAsync"/>).</summary>
    public const string PromotedReason = "promoted";

    /// <summary>A graceful close tells the server why (<c>link.bye {reason}</c>, design 4.9).</summary>
    public async Task SayByeAsync(string reason)
    {
        if (Client?.Session is not { IsAttached: true } session) return;
        try
        {
            // A call, not a notification: its answer (or error) proves the server read it before the link closes.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await session.CallAsync(NodeLinkHandler.Bye, new JsonObject { ["reason"] = reason }, timeout.Token);
        }
        catch (Exception error) when (error is LinkRpcException or LinkClosedException or OperationCanceledException
                                          or InvalidOperationException)
        {
        }
    }

    public int KillAll() => Handler?.KillAll()
        ?? _forward.ResetAll("killed_by_owner", "The node's owner ran kill-all.") + _transfer.ResetAll("killed_by_owner", "The node's owner ran kill-all.");

    /// <summary>The kill switch: every channel and forward ends, and every runtime the agent started stops.</summary>
    public async Task<(int Channels, int Runtimes)> KillAllAsync()
    {
        var channels = KillAll();
        var runtimes = await _runtimes.StopAllManagedAsync("kill-all");
        _env.Audit.Record("local", "kill-all-runtimes", "done", $"{runtimes} runtime(s)");
        return (channels, runtimes);
    }

    /// <summary>The <c>status</c> verb's answer.</summary>
    public JsonObject Status()
    {
        var state = _env.StateStore.Load();
        LinkClient? client;
        string status;
        string? reason;
        DateTimeOffset? since;
        lock (_gate)
        {
            client = _client;
            status = _linkStatus;
            reason = _linkReason;
            since = _statusSince;
        }
        var answer = NodeLifecycle.StateJson(state);
        answer["ok"] = true;
        answer["running"] = true;
        answer["pid"] = Environment.ProcessId;
        answer["runtimes"] = new JsonArray(_runtimes.List().Select(r => (JsonNode)RuntimeManager.Json(r)).ToArray());
        answer["leafTransfer"] = new JsonObject { ["allowed"] = _transfer.Allowed, ["operation"] = _transfer.Current?.ToJson() };
        answer["link"] = new JsonObject
        {
            ["status"] = status,
            ["reason"] = reason,
            ["since"] = since?.ToString("O"),
            ["connections"] = client?.Connections,
            ["resumedConnections"] = client?.ResumedConnections,
            ["serverEpoch"] = client?.Welcome?.ServerEpoch,
            ["updateAvailable"] = client?.Welcome?.AgentPolicy is { } policy
                                  && AgentVersions.Compare(AgentIdentity.Version, policy.Recommended) < 0,
        };
        return answer;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _linkRun?.Cancel();
        if (Client is { } client) await client.DisposeAsync();
        _build.Dispose();
        await _runtimes.DisposeAsync();
        await _transfer.DisposeAsync();
        _reporter.Dispose();
    }
}

/// <summary>What the CLI and the agent both do to a pairing.</summary>
public static class NodeLifecycle
{
    public static async Task<bool> ForgetAsync(NodeEnvironment env, NodePairing pairing, string reason, bool callServer,
        CancellationToken ct)
    {
        var confirmed = false;
        INodeKeyStore? store = null;
        try
        {
            store = env.KeyStores.ForKeyRef(pairing.KeyRef);
        }
        catch (NodeCommandException error)
        {
            env.Log.Warn(error.Message);
        }

        if (callServer && store is not null)
        {
            using var key = SafeOpen(env, store, pairing);
            if (key is not null)
            {
                using var server = env.ServerClient();
                confirmed = await server.UnpairAsync(pairing.ServerOrigin, pairing.NodeId, key, env.Time.GetUtcNow(), ct);
                if (!confirmed)
                    env.Log.Warn($"{pairing.ServerOrigin} did not confirm the unpair; the node shows offline there until someone revokes it.");
            }
        }

        try
        {
            store?.DeleteLinkKey(pairing.KeyRef, pairing.ServerOrigin);
            store?.Delete(pairing.KeyRef, pairing.ServerOrigin);
        }
        catch (NodeCommandException error)
        {
            env.Log.Warn($"The key could not be deleted: {error.Message}");
        }
        ClearSpool(env);
        env.StateStore.Save(new NodeState
        {
            Ended = new NodeEnding(pairing.NodeId, pairing.ServerOrigin, reason, env.Time.GetUtcNow()),
        });
        env.Audit.Record("local", "forget", reason, pairing.NodeId);
        return confirmed;
    }

    private static ECDsa? SafeOpen(NodeEnvironment env, INodeKeyStore store, NodePairing pairing)
    {
        try
        {
            return store.Open(pairing.KeyRef, pairing.ServerOrigin);
        }
        catch (NodeCommandException error)
        {
            env.Log.Warn(error.Message);
            return null;
        }
    }

    private static void ClearSpool(NodeEnvironment env)
    {
        var spool = env.Host.Path(env.Paths.Spool);
        if (env.Host.Files.DirectoryExists(spool)) env.Host.Files.DeleteDirectory(spool, recursive: true);
    }

    /// <summary><c>node.json</c> as the status verb shows it (never the key reference's secret parts: there are none).</summary>
    public static JsonObject StateJson(NodeState state)
    {
        var answer = new JsonObject
        {
            ["agent"] = new JsonObject { ["version"] = AgentIdentity.Version, ["os"] = AgentIdentity.Os, ["arch"] = AgentIdentity.Arch },
            ["paired"] = state.Pairing is not null,
        };
        if (state.Pairing is { } pairing)
        {
            answer["nodeId"] = pairing.NodeId;
            answer["serverOrigin"] = pairing.ServerOrigin;
            answer["fingerprint"] = pairing.Fingerprint;
            answer["credentialStore"] = pairing.CredentialStore;
            answer["linkEncryption"] = pairing.LinkPin is null ? "off" : "on";
            answer["serverLinkFingerprint"] = pairing.LinkPin?.Fingerprint;
            answer["serverInstallId"] = pairing.ServerInstallId;
            answer["pairedAt"] = pairing.PairedAt.ToString("O");
        }
        if (state.Ended is { } ended)
            answer["ended"] = new JsonObject
            {
                ["nodeId"] = ended.NodeId,
                ["serverOrigin"] = ended.ServerOrigin,
                ["reason"] = ended.Reason,
                ["at"] = ended.At.ToString("O"),
            };
        return answer;
    }
}
