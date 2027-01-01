using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Transfer;

namespace RedCompute.Node.Transfer;

/// <summary>Where and how <see cref="TransferHost"/> works; the defaults are the agent's, tests replace them.</summary>
public sealed record TransferHostOptions
{
    public string Os { get; init; } = AgentIdentity.Os;
    public string Arch { get; init; } = AgentIdentity.Arch;

    /// <summary>The machine-facing half; null = <see cref="LinuxReceiverInstallerRunner"/>.</summary>
    public IReceiverInstallerRunner? Runner { get; init; }

    /// <summary>Where the receiver RedLeaf listens (its kernel's fixed loopback port).</summary>
    public Uri ReceiverBase { get; init; } = new("http://127.0.0.1:18804/");

    /// <summary>The official installer prefix an installer URL must start with.</summary>
    public string InstallerPrefix { get; init; } = LeafTransferProtocol.OfficialInstallerPrefix;

    /// <summary>The receiver's layout; null = from <see cref="NodePaths.ReceiverDataHome"/> and <see cref="NodePaths.ReceiverUserHome"/>.</summary>
    public ReceiverLayout? Layout { get; init; }

    /// <summary>What the receiver's installer needs and this machine lacks; null = <see cref="ReceiverPrerequisites.Missing()"/>.</summary>
    public Func<IReadOnlyList<MissingPackage>>? MissingPackages { get; init; }

    /// <summary>Free and total bytes of the volume holding a folder; null = the drive's own figures.</summary>
    public Func<string, (long Free, long Total)?>? Disk { get; init; }

    /// <summary>How long a prepare waits for a stopped receiver to answer again after it started it.</summary>
    public TimeSpan ReceiverStartTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>How often it asks meanwhile.</summary>
    public TimeSpan ReceiverStartPoll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long an unarmed link session (the source's kernel restarted, or its lease lapsed, and it has not armed this
    /// node again yet) waits before the node stops an unpromoted receiver. A re-armed session inside it cancels the stop.
    /// Five minutes: the source re-armed 23 s after its restart in the M4 run, an offline window and a kernel restart
    /// take well under that, and a fresh unclaimed receiver left running that long is harmless; the arm lease itself
    /// (default 15 minutes) is longer. The journal and setup-state guards apply when the grace ends, as always.
    /// </summary>
    public TimeSpan DisarmGrace { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The handler forwarded exchanges reach the receiver through; null = loopback, no proxy, no redirects.</summary>
    public HttpMessageHandler? ReceiverHandler { get; init; }
}

/// <summary>
/// The node's side of <see cref="LinkFeatures.LeafTransferV1"/> (transfer ownership, slice 1a; contract in
/// <c>docs/leaf-transfer-node-link.md</c>). It answers the four <c>transfer.*</c> methods and runs the
/// <c>transfer.http</c> forward to the receiver RedLeaf. Every method needs, at the time it is asked, the owner's local
/// permission (<see cref="LeafTransferPermission"/>) and an end-to-end encrypted link; nothing here can change the
/// permission. It never logs or audits a body, a setup code or a credential: a forward leaves its path, its restore
/// operation, its sizes and its status (<see cref="LeafTransferRedaction.Describe"/>).
/// </summary>
public sealed class TransferHost : IAsyncDisposable
{
    public const string PrepareOperation = "prepare-receiver";

    /// <summary>RedLeaf's setup codes live 24 hours (<c>ServerSetupCode.Lifetime</c>).</summary>
    public static readonly TimeSpan SetupCodeLifetime = TimeSpan.FromHours(24);

    private static readonly Regex SetupCodeShape = new("^[0-9A-Z]{4}(?:-[0-9A-Z]{4}){3}$", RegexOptions.CultureInvariant);

    private readonly NodePaths _paths;
    private readonly NodeLog _log;
    private readonly AuditLog _audit;
    private readonly TimeProvider _time;
    private readonly TransferHostOptions _options;
    private readonly IReceiverInstallerRunner _runner;
    private readonly CancellationTokenSource _life = new();
    private readonly object _gate = new();
    private Operation? _operation;
    private long _sequence;
    private Func<LinkSession?>? _session;
    private readonly SemaphoreSlim _receiverGate = new(1, 1);
    private Task _stops = Task.CompletedTask;
    private Task _delayedStop = Task.CompletedTask;
    private CancellationTokenSource? _pendingDisarm;

    public TransferHost(NodePaths paths, NodeLog log, AuditLog audit, TimeProvider? time = null, TransferHostOptions? options = null)
    {
        _paths = paths;
        _log = log;
        _audit = audit;
        _time = time ?? TimeProvider.System;
        _options = options ?? new TransferHostOptions();
        _runner = _options.Runner ?? new LinuxReceiverInstallerRunner();
        Layout = _options.Layout ?? (paths is { ReceiverDataHome: { } data, ReceiverUserHome: { } home } ? new ReceiverLayout(data, home) : null);
        Forward = new ForwardHost(new ReceiverForwardTarget(this, _options.ReceiverHandler), new ForwardLimits { ExchangesPerRuntime = 4, ChannelsPerLink = 8 },
            entry => audit.Record("transfer-forward", entry.Path, entry.Outcome,
                $"{entry.Method} status {entry.Status?.ToString(CultureInfo.InvariantCulture) ?? "-"} request {entry.RequestBytes} B response {entry.ResponseBytes} B"),
            ForwardChannel.LeafTransfer);
    }

    /// <summary>The receiver's place on this machine; null where slice 1a installs none (Windows).</summary>
    public ReceiverLayout? Layout { get; }

    /// <summary>The <c>transfer.http</c> forward to the receiver.</summary>
    public ForwardHost Forward { get; }

    internal NodeLog Log => _log;
    internal Uri ReceiverBase => _options.ReceiverBase;

    /// <summary>The owner's local permission, read now (the CLI may have changed it since the hello).</summary>
    public bool Allowed => LeafTransferPermission.IsAllowed(_paths);

    /// <summary>Linux on x86-64 with a receiver layout: the only machine slice 1a installs a receiver on.</summary>
    public bool Supported => _options.Os == "linux" && _options.Arch == "x64" && Layout is not null;

    /// <summary>Where progress notifications go: the agent's current link session.</summary>
    public void Attach(Func<LinkSession?> session) => _session = session;

    public static bool Handles(string method) => LeafTransferProtocol.Methods.Contains(method, StringComparer.Ordinal);

    /// <summary>The latest operation's state, or null before any.</summary>
    public TransferProgress? Current
    {
        get
        {
            lock (_gate) return _operation?.Progress;
        }
    }

    /// <summary>One <c>transfer.*</c> request. Throws <see cref="LinkRpcException"/> with a <see cref="LeafTransferErrors"/> code.</summary>
    public async Task<JsonNode> AnswerAsync(LinkSession session, string method, JsonElement parameters, CancellationToken ct)
    {
        if (session.PeerStaticKey is null)
            throw new LinkRpcException(LeafTransferErrors.LinkNotEncrypted, "A transfer needs the link encrypted end to end.");
        if (!Allowed)
            throw new LinkRpcException(LeafTransferErrors.NotAllowed, "This machine's owner has not allowed Leaf transfers here.");
        return method switch
        {
            LeafTransferProtocol.DescribeMethod => await DescribeAsync(ct),
            LeafTransferProtocol.PrepareReceiverMethod => await PrepareAsync(parameters),
            LeafTransferProtocol.StatusMethod => new JsonObject { ["operation"] = Current?.ToJson() },
            LeafTransferProtocol.SetupCodeMethod => await SetupCodeAsync(ct),
            _ => throw new LinkRpcException(LinkErrorCodes.MethodNotAllowed, $"This node does not do '{method}'."),
        };
    }

    // ================================================================= describe

    private async Task<JsonNode> DescribeAsync(CancellationToken ct)
    {
        var receiver = new JsonObject { ["supported"] = Supported, ["port"] = _options.ReceiverBase.Port };
        if (Layout is { } layout)
        {
            var disk = Disk(layout.DataHome);
            receiver["freeBytes"] = disk?.Free;
            receiver["totalBytes"] = disk?.Total;
            var version = layout.InstalledVersion();
            var marker = layout.Marker();
            receiver["installed"] = version is not null;
            receiver["version"] = version;
            receiver["preparedByNode"] = marker is not null;
            receiver["conflict"] = layout.ForeignInstallation();
            // What the receiver's installer would stop on (install.sh: fuse3, tar, sha256sum, python3, mktemp, libfontconfig);
            // an empty array = nothing missing. Absent where no receiver can be installed, as on a node that predates it.
            if (Supported) receiver["missingPackages"] = ReceiverPrerequisites.ToJson((_options.MissingPackages ?? ReceiverPrerequisites.Missing)());
            if (Supported && (version is not null || marker is not null))
            {
                var probe = await _runner.ProbeAsync(_options.ReceiverBase, ct);
                receiver["running"] = probe.IsRedLeaf;
                receiver["setupState"] = probe.SetupState;
            }
            // installed + running, or installed + stopped (leaf-node stops an unpromoted receiver when the transfer ends)
            receiver["state"] = !Supported || (version is null && marker is null) ? "absent"
                : receiver["running"]?.GetValue<bool>() == true ? "running" : "stopped";
        }
        return new JsonObject
        {
            ["os"] = _options.Os,
            ["arch"] = _options.Arch,
            ["agentVersion"] = AgentIdentity.Version,
            // The owner's server domain (leaf-node install --domain), to prefill the new server's address; the source
            // proves it before trusting it. Null when none was given.
            ["publicOrigin"] = NodePublicOrigin.Load(_paths)?.Origin,
            ["receiver"] = receiver,
            ["operation"] = Current?.ToJson(),
        };
    }

    private (long Free, long Total)? Disk(string folder)
    {
        var existing = folder;
        while (!Directory.Exists(existing) && Path.GetDirectoryName(existing) is { } parent && parent != existing) existing = parent;
        if (_options.Disk is { } disk) return disk(existing);
        try
        {
            var drive = new DriveInfo(existing);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // ================================================================= prepare-receiver

    private async Task<JsonNode> PrepareAsync(JsonElement parameters)
    {
        var request = PrepareReceiverRequest.Parse(parameters, out var problem, out var code, _options.InstallerPrefix)
                      ?? throw new LinkRpcException(code, problem!);
        if (!Supported || Layout is not { } layout)
            throw new LinkRpcException(LeafTransferErrors.UnsupportedOs,
                $"A receiver RedLeaf installs on Linux x86-64 only; this machine is {_options.Os}/{_options.Arch}.");
        if (!layout.HasPlainDataHome)
            throw new LinkRpcException(LeafTransferErrors.ReceiverConflict, "The receiver's data folder path cannot be installed into.");

        Operation operation;
        bool reuse;
        lock (_gate)
        {
            if (_operation is { Progress.Terminal: false } running)
            {
                if (running.Request == request) return running.Progress.ToJson(); // the same ask again: the same operation
                throw new LinkRpcException(LeafTransferErrors.Busy, "Another receiver preparation is in flight on this node.");
            }
            if (layout.ForeignInstallation() is { } foreign) throw new LinkRpcException(LeafTransferErrors.ReceiverConflict, foreign);
            var installed = layout.InstalledVersion();
            // A receiver already here may be a Leaf this machine took over in an earlier transfer and a rollback switched off.
            // Installing over it or starting it again (enable --now) would run it beside the Leaf that went back: refuse.
            if ((installed is not null || layout.Marker() is not null) && ReceiverPromotion.AssessReuse(layout) is { MayStop: false } held)
            {
                _log.Info($"The receiver RedLeaf here is not reused: {held.Reason}.");
                throw new LinkRpcException(LeafTransferErrors.ReceiverConflict,
                    "The RedLeaf already on this machine became the Leaf's server in an earlier transfer, or its state can't be read. " +
                    "Leaf won't install over it or switch it back on, so two Leafs never run at once. To move here again, use a new " +
                    $"Linux user, or move its data folder ({layout.DataRoot()}) aside first.");
            }
            if (installed is not null && LeafTransferVersions.Compare(installed, request.Version) > 0)
                throw new LinkRpcException(LeafTransferErrors.ReceiverNewer,
                    $"The receiver installed here is {installed}, newer than {request.Version}; it is never downgraded.");
            var id = Guid.NewGuid().ToString("N");
            operation = new Operation(id, request, CancellationTokenSource.CreateLinkedTokenSource(_life.Token));
            _operation = operation;
            Publish(operation, TransferStates.Running, TransferPhases.Checking);
            reuse = installed == request.Version && layout.Marker() is not null;
        }
        if (reuse)
        {
            // The receiver is already here at this version. It may have been stopped when an earlier transfer ended:
            // start it again (enable --now) and wait until it answers.
            try
            {
                await EnsureReceiverRunningAsync(operation, layout, operation.Cancel.Token);
            }
            catch (OperationCanceledException)
            {
                Fail(operation, LeafTransferErrors.Cancelled, "The receiver preparation was cancelled on the node.");
                return operation.Progress.ToJson();
            }
            return operation.Progress.ToJson();
        }
        _audit.Record("transfer", PrepareOperation, "started", request.Version);
        _log.Info($"Preparing the receiver RedLeaf {request.Version} (operation {operation.Id}).");
        operation.Run = Task.Run(() => InstallAsync(operation, layout));
        return operation.Progress.ToJson();
    }

    private async Task EnsureReceiverRunningAsync(Operation operation, ReceiverLayout layout, CancellationToken ct)
    {
        await _receiverGate.WaitAsync(ct);
        try
        {
            var probe = await _runner.ProbeAsync(_options.ReceiverBase, ct);
            if (probe is { Answers: true, IsRedLeaf: false })
            {
                Fail(operation, LeafTransferErrors.ReceiverConflict, $"Something else answers on {_options.ReceiverBase.Authority}; the receiver needs that port.");
                return;
            }
            if (!probe.Answers)
            {
                _log.Info($"The receiver RedLeaf is not running; starting it (operation {operation.Id}).");
                if (!await _runner.SetReceiverRunningAsync(layout, true, ct))
                {
                    Fail(operation, LeafTransferErrors.InstallFailed, "The receiver RedLeaf is installed but its service could not be started.");
                    return;
                }
                var deadline = _time.GetUtcNow() + _options.ReceiverStartTimeout;
                while (!(probe = await _runner.ProbeAsync(_options.ReceiverBase, ct)).IsRedLeaf)
                {
                    if (_time.GetUtcNow() >= deadline)
                    {
                        Fail(operation, LeafTransferErrors.InstallFailed, "The receiver RedLeaf was started but does not answer yet.");
                        return;
                    }
                    await Task.Delay(_options.ReceiverStartPoll, _time, ct);
                }
            }
            Publish(operation, TransferStates.Succeeded, TransferPhases.Ready, installedVersion: operation.Request.Version,
                message: "The receiver is already installed at this version.");
            _audit.Record("transfer", PrepareOperation, "already-prepared", operation.Request.Version);
        }
        finally
        {
            _receiverGate.Release();
        }
    }

    private async Task InstallAsync(Operation operation, ReceiverLayout layout)
    {
        var request = operation.Request;
        var ct = operation.Cancel.Token;
        string? work = null;
        FailedAttemptCleanup? touched = null;
        try
        {
            if (!File.Exists(layout.UnitFile))
            {
                var probe = await _runner.ProbeAsync(_options.ReceiverBase, ct);
                if (probe.Answers)
                {
                    Fail(operation, LeafTransferErrors.ReceiverConflict, $"Something else answers on {_options.ReceiverBase.Authority}; the receiver needs that port.");
                    return;
                }
            }
            else if (layout.Marker() is not null)
            {
                var probe = await _runner.ProbeAsync(_options.ReceiverBase, ct);
                if (probe is { IsRedLeaf: true, SetupState: "ready" })
                {
                    Fail(operation, LeafTransferErrors.ReceiverConflict, "The receiver on this machine was already set up; it is no longer a fresh receiver.");
                    return;
                }
            }

            Publish(operation, TransferStates.Running, TransferPhases.Downloading);
            byte[] installer;
            try
            {
                installer = await _runner.DownloadAsync(new Uri(request.InstallerUrl), LeafTransferProtocol.MaxInstallerBytes, ct);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                Fail(operation, LeafTransferErrors.InstallerUnavailable, "The official installer could not be downloaded.");
                return;
            }

            Publish(operation, TransferStates.Running, TransferPhases.Verifying, bytesDone: installer.Length, bytesTotal: installer.Length);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(installer), Convert.FromHexString(request.InstallerSha256)))
            {
                Fail(operation, LeafTransferErrors.InstallerSha256Mismatch,
                    "The downloaded installer is not the one the server checked against the signed release; nothing was run.");
                return;
            }

            Publish(operation, TransferStates.Running, TransferPhases.Installing);
            work = PrivateFolder(operation.Id);
            touched = FailedAttemptCleanup.Take(layout);
            var script = Path.Combine(work, LeafTransferProtocol.InstallerFileName);
            await File.WriteAllBytesAsync(script, installer, ct);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.CreateDirectory(layout.DataHome);
            // The owner's server domain: the receiver's service gets it as its public origin, as server provisioning does.
            var publicOrigin = NodePublicOrigin.Load(_paths)?.Origin;
            if (publicOrigin is not null) layout.WritePublicOrigin(publicOrigin);
            var result = await _runner.RunInstallerAsync(script, layout, request.Channel, publicOrigin, ct);
            if (result.ExitCode != 0)
            {
                touched.Undo(layout, _log);
                Fail(operation, LeafTransferErrors.InstallFailed,
                    $"The installer exited with {result.ExitCode}. {Last(result.OutputTail, 1500)}".TrimEnd());
                return;
            }

            Publish(operation, TransferStates.Running, TransferPhases.Confirming);
            var installed = layout.InstalledVersion();
            if (installed != request.Version)
            {
                touched.Undo(layout, _log);
                Fail(operation, LeafTransferErrors.ReceiverVersionMismatch,
                    $"The installer installed {installed ?? "no readable version"}, not {request.Version}: the release channel moved on.",
                    installed);
                return;
            }
            layout.WriteMarker(new ReceiverMarker(request.Version, request.InstallerSha256, request.Channel, _time.GetUtcNow()));
            Publish(operation, TransferStates.Succeeded, TransferPhases.Ready, installedVersion: installed);
            _audit.Record("transfer", PrepareOperation, "succeeded", request.Version);
            _log.Info($"The receiver RedLeaf {request.Version} is installed (operation {operation.Id}).");
        }
        catch (OperationCanceledException)
        {
            touched?.Undo(layout, _log);
            Fail(operation, LeafTransferErrors.Cancelled, "The receiver preparation was cancelled on the node.");
        }
        catch (Exception error)
        {
            _log.Warn($"Receiver preparation {operation.Id} failed: {error.GetType().Name}.");
            touched?.Undo(layout, _log);
            Fail(operation, LeafTransferErrors.InstallFailed, "The node could not prepare the receiver.");
        }
        finally
        {
            if (work is not null)
            {
                try { Directory.Delete(work, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private string PrivateFolder(string id)
    {
        var folder = Path.Combine(_paths.Spool, "receiver-install", id);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(folder)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return folder;
    }

    private static string Last(string text, int max) => text.Length <= max ? text : "…" + text[^max..];

    private void Fail(Operation operation, string error, string message, string? installedVersion = null)
    {
        Publish(operation, TransferStates.Failed, operation.Progress.Phase, error, message, installedVersion: installedVersion);
        _audit.Record("transfer", PrepareOperation, "failed", error);
        _log.Warn($"Receiver preparation {operation.Id} failed: {error}.");
    }

    private void Publish(Operation operation, string state, string phase, string? error = null, string? message = null,
        long? bytesDone = null, long? bytesTotal = null, string? installedVersion = null)
    {
        TransferProgress progress;
        lock (_gate)
        {
            progress = new TransferProgress(operation.Id, PrepareOperation, state, phase, operation.Request.Version,
                ++_sequence, _time.GetUtcNow(), error, message, bytesDone, bytesTotal, installedVersion);
            operation.Progress = progress;
        }
        if (_session?.Invoke() is { IsAttached: true } session && session.HasFeature(LeafTransferProtocol.Feature))
            _ = session.NotifyAsync(LeafTransferProtocol.ProgressNotification, progress.ToJson())
                .ContinueWith(task => _ = task.Exception, TaskScheduler.Default);
    }

    // ================================================================= setup code

    private async Task<JsonNode> SetupCodeAsync(CancellationToken ct)
    {
        if (!Supported || Layout is not { } layout || layout.Marker() is null)
            throw new LinkRpcException(LeafTransferErrors.ReceiverNotPrepared, "No receiver RedLeaf was prepared on this node.");
        await _runner.IssueSetupCodeAsync(layout, ct);
        var file = layout.SetupCodeFile;
        string? code = null;
        DateTimeOffset issued = default;
        try
        {
            if (File.Exists(file) && (OperatingSystem.IsWindows()
                    || (File.GetUnixFileMode(file) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) == 0))
            {
                code = File.ReadLines(file).FirstOrDefault()?.Trim();
                issued = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            code = null;
        }
        if (code is null || !SetupCodeShape.IsMatch(code) || _time.GetUtcNow() - issued >= SetupCodeLifetime)
        {
            _audit.Record("transfer", "receiver-setup-code", "unavailable");
            throw new LinkRpcException(LeafTransferErrors.SetupCodeUnavailable,
                "The receiver has no setup code to give: it is already set up, or not ready yet.");
        }
        _audit.Record("transfer", "receiver-setup-code", "answered");
        return new JsonObject
        {
            ["setupCode"] = code,
            ["issuedAt"] = issued.ToString("O"),
            ["expiresAt"] = (issued + SetupCodeLifetime).ToString("O"),
        };
    }

    // ================================================================= ending

    /// <summary>The owner's kill-all or a withdrawn permission: forwards reset, a preparation in flight cancelled.</summary>
    /// <param name="stopReceiver">
    /// Also stop the receiver when it was not promoted (<see cref="StopUnpromotedReceiverAsync"/>); false only when the
    /// receiver became the Leaf's server (retirement).
    /// </param>
    /// <param name="stopAfter">Wait this long before that stop; a <see cref="Armed"/> in the meantime cancels it.</param>
    public int ResetAll(string code, string message, bool stopReceiver = true, TimeSpan? stopAfter = null)
    {
        var reset = Forward.ResetAll(code, message);
        Task? run = null;
        lock (_gate)
        {
            if (_operation is { Progress.Terminal: false } running)
            {
                running.Cancel.Cancel();
                run = running.Run;
                reset++;
            }
        }
        if (stopReceiver)
        {
            if (stopAfter is { } grace && grace > TimeSpan.Zero) ScheduleDelayedStop(code, run, grace);
            else ScheduleStop(code, run);
        }
        lock (_gate) _resets++;
        return reset;
    }

    private int _resets;

    /// <summary>
    /// How many <see cref="ResetAll"/> calls have finished (their stop, if any, already scheduled). The stop runs in the
    /// background after the link's session starts, so a caller that must observe it waits for this to grow, then for
    /// <see cref="Settled"/>.
    /// </summary>
    public int Resets
    {
        get
        {
            lock (_gate) return _resets;
        }
    }

    /// <summary>
    /// The transfer is over without this receiver becoming the server (the kernel disarmed it or its lease ran out, the
    /// owner killed everything or withdrew the permission, the source cancelled): stop the receiver unless it was promoted.
    /// Runs in the background; <see cref="Settled"/> completes when it did.
    /// </summary>
    public void ScheduleStop(string reason, Task? after = null)
    {
        if (!Supported || Layout?.Marker() is null) return;
        lock (_gate)
        {
            var before = _stops;
            _stops = Task.Run(async () =>
            {
                try { await before; } catch { }
                if (after is not null)
                {
                    try { await after.WaitAsync(TimeSpan.FromSeconds(30), _life.Token); } catch { }
                }
                try { await StopUnpromotedReceiverAsync(reason, _life.Token); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _log.Warn($"Stopping the receiver ({reason}) failed: {error.GetType().Name}.");
                }
            });
        }
    }

    /// <summary>Completes when the stops scheduled so far have run or were cancelled (tests wait on it).</summary>
    public Task Settled
    {
        get
        {
            lock (_gate) return Task.WhenAll(_stops, _delayedStop);
        }
    }

    /// <summary>
    /// A link session that does not list the feature: the stop waits <see cref="TransferHostOptions.DisarmGrace"/> for the
    /// source to arm again (an earlier pending one keeps its deadline). It is no disarm until the grace ends unarmed.
    /// </summary>
    public int Unarmed(string code, string message) => ResetAll(code, message, stopAfter: _options.DisarmGrace);

    /// <summary>A link session that lists the feature: the source armed this node again, so a pending disarm stop is dropped.</summary>
    public void Armed()
    {
        CancellationTokenSource? pending;
        lock (_gate)
        {
            pending = _pendingDisarm;
            _pendingDisarm = null;
        }
        if (pending is null) return;
        _log.Info("The transfer was armed again inside the grace: the pending receiver stop is dropped.");
        try { pending.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void ScheduleDelayedStop(string reason, Task? after, TimeSpan grace)
    {
        if (!Supported || Layout?.Marker() is null) return;
        lock (_gate)
        {
            if (_pendingDisarm is not null) return; // the first unarmed session's deadline stands
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            _pendingDisarm = cts;
            _delayedStop = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(grace, _time, cts.Token);
                    if (after is not null)
                    {
                        try { await after.WaitAsync(TimeSpan.FromSeconds(30), cts.Token); } catch (Exception e) when (e is not OperationCanceledException) { }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                finally
                {
                    lock (_gate)
                        if (ReferenceEquals(_pendingDisarm, cts)) _pendingDisarm = null;
                }
                try { await StopUnpromotedReceiverAsync(reason + " (not armed again within " + (int)grace.TotalSeconds + " s)", _life.Token); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _log.Warn($"Stopping the receiver ({reason}) failed: {error.GetType().Name}.");
                }
            });
        }
    }

    /// <summary>
    /// Stops and disables the receiver's <c>redleaf.service</c> so a transfer that did not complete leaves no fresh,
    /// unclaimed RedLeaf running on the default ports; the installed files stay, so the next prepare-receiver of the same
    /// version starts it again. Only the receiver this node installed (its marker, its unit, no foreign installation)
    /// and only while <see cref="ReceiverPromotion"/> reads it as unpromoted and unclaimed; whenever that is in doubt it
    /// does nothing and logs why. Idempotent. True when it stopped a running receiver.
    /// </summary>
    public async Task<bool> StopUnpromotedReceiverAsync(string reason, CancellationToken ct = default)
    {
        if (!Supported || Layout is not { } layout || layout.Marker() is null || !File.Exists(layout.UnitFile)) return false;
        if (layout.ForeignInstallation() is not null)
        {
            _log.Info($"Receiver left running ({reason}): its service belongs to another RedLeaf.");
            return false;
        }
        await _receiverGate.WaitAsync(ct);
        try
        {
            var probe = await _runner.ProbeAsync(_options.ReceiverBase, ct);
            var verdict = ReceiverPromotion.Assess(layout, probe);
            if (!verdict.MayStop)
            {
                _log.Info($"Receiver left as it is ({reason}): {verdict.Reason}.");
                return false;
            }
            if (!await _runner.SetReceiverRunningAsync(layout, false, ct))
            {
                _log.Warn($"The receiver RedLeaf could not be stopped ({reason}).");
                _audit.Record("transfer", "receiver-stop", "failed", reason);
                return false;
            }
            _log.Info($"The receiver RedLeaf was stopped and disabled ({reason}; {verdict.Reason}); its files stay for a retry.");
            _audit.Record("transfer", "receiver-stop", "stopped", reason);
            return true;
        }
        finally
        {
            _receiverGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _life.Cancel();
        Task? run;
        lock (_gate) run = _operation?.Run;
        if (run is not null)
        {
            try { await run.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException) { }
        }
        _life.Dispose();
    }

    private sealed class Operation(string id, PrepareReceiverRequest request, CancellationTokenSource cancel)
    {
        public string Id { get; } = id;
        public PrepareReceiverRequest Request { get; } = request;
        public CancellationTokenSource Cancel { get; } = cancel;
        public TransferProgress Progress { get; set; } = null!;
        public Task? Run { get; set; }
    }
}
