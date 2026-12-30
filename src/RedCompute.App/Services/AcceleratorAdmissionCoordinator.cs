using System.Collections.Concurrent;
using RedCompute.PluginSdk;

namespace RedCompute.App.Services;

/// <summary>
/// Serializes incompatible accelerator work and performs just-in-time release of
/// idle, explicitly registered residents when the requested residency class changes.
/// A completed lease leaves its residency warm for the next same-class job, until the
/// accelerator has had no lease for <see cref="IdleReleaseAfter"/>: then its residents are
/// released once, under the same gate, and nothing more happens until the next lease ends.
/// <para>
/// Gates are keyed by node-qualified ids (<c>&lt;node&gt;/cuda:0</c>): an accelerator belongs to one
/// machine. A configured id without a node is this node's, so ComfyUI's and OpenCode's
/// <c>cuda:0</c> still meet on one gate. Logs and admission errors keep the configured id.
/// </para>
/// </summary>
public sealed class AcceleratorAdmissionCoordinator : IAcceleratorAdmissionCoordinator
{
    private sealed class AcceleratorState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public object Sync { get; } = new();
        public Dictionary<Guid, AcceleratorResidentRegistration> Registrations { get; } = [];
        public string? ResidencyClass { get; set; }
        public ITimer? IdleTimer { get; set; }
        /// <summary>Which idle wait is current; a timer callback from an earlier one does nothing.</summary>
        public long IdleWait { get; set; }
        public bool IdleRefusalLogged { get; set; }
    }

    internal static readonly TimeSpan IdleReleaseAfter = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, AcceleratorState> _accelerators =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string> _log;
    private readonly string _nodeId;
    private readonly TimeProvider _clock;

    public AcceleratorAdmissionCoordinator(Action<string>? log = null, string? nodeId = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _log = log ?? (_ => { });
        _nodeId = string.IsNullOrWhiteSpace(nodeId) ? INodeRegistry.LocalAlias : nodeId;
    }

    /// <summary>
    /// The gate key of an accelerator id: an id that names its node is kept; otherwise it is on
    /// <paramref name="nodeId"/> (a remote node's, design 3.2) or, with none, on this node.
    /// </summary>
    internal string Qualify(string acceleratorId, string? nodeId = null)
        => acceleratorId.Contains('/') ? acceleratorId
            : $"{(string.IsNullOrWhiteSpace(nodeId) ? _nodeId : nodeId)}/{acceleratorId}";

    public IDisposable RegisterPreemptibleResident(AcceleratorResidentRegistration registration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.AcceleratorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.ResidencyClass);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.ParticipantId);
        ArgumentNullException.ThrowIfNull(registration.ReleaseAsync);

        var state = StateFor(registration.AcceleratorId, registration.NodeId);
        var token = Guid.NewGuid();
        lock (state.Sync)
            state.Registrations[token] = registration;
        // A backend can outlive RedCompute with its models still loaded, so the first wait starts here.
        StartIdleWait(state);
        return new Registration(() =>
        {
            lock (state.Sync)
                state.Registrations.Remove(token);
        });
    }

    public async ValueTask<IAsyncDisposable> AcquireAsync(
        AcceleratorWorkload workload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workload.AcceleratorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workload.ResidencyClass);
        ArgumentException.ThrowIfNullOrWhiteSpace(workload.WorkloadName);

        var state = StateFor(workload.AcceleratorId, workload.NodeId);
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!string.Equals(state.ResidencyClass, workload.ResidencyClass, StringComparison.OrdinalIgnoreCase))
            {
                AcceleratorResidentRegistration[] releases;
                lock (state.Sync)
                {
                    releases = OnePerParticipant(state.Registrations.Values
                        .Where(r => !string.Equals(r.ResidencyClass, workload.ResidencyClass,
                            StringComparison.OrdinalIgnoreCase)));
                }

                foreach (var resident in releases)
                {
                    _log($"[Accelerator] Releasing {resident.ParticipantId} on {workload.AcceleratorId} " +
                         $"before {workload.WorkloadName}");
                    var result = await resident.ReleaseAsync(cancellationToken);
                    if (!result.Success)
                    {
                        throw new AcceleratorAdmissionException(
                            workload.AcceleratorId,
                            resident.ParticipantId,
                            result.Detail ?? $"{resident.ParticipantId} refused accelerator release");
                    }
                }

                state.ResidencyClass = workload.ResidencyClass;
            }

            return new Lease(() => EndUse(state));
        }
        catch
        {
            EndUse(state);
            throw;
        }
    }

    /// <summary>
    /// Several capabilities can share one backend (for example image and music through one
    /// ComfyUI process). Release each participant once.
    /// </summary>
    private static AcceleratorResidentRegistration[] OnePerParticipant(
        IEnumerable<AcceleratorResidentRegistration> registrations)
        => registrations
            .GroupBy(r => r.ParticipantId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .ToArray();

    /// <summary>Starts the idle wait, then frees the gate: whoever takes it next ends its use after this wait began.</summary>
    private void EndUse(AcceleratorState state)
    {
        StartIdleWait(state);
        state.Gate.Release();
    }

    private void StartIdleWait(AcceleratorState state)
    {
        lock (state.Sync)
        {
            state.IdleTimer?.Dispose();
            state.IdleTimer = null;
            var wait = ++state.IdleWait;
            if (state.Registrations.Count == 0) return;
            state.IdleTimer = _clock.CreateTimer(
                _ => DetachedWork.Start(() => ReleaseIdleResidentsAsync(state, wait)),
                null, IdleReleaseAfter, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task ReleaseIdleResidentsAsync(AcceleratorState state, long wait)
    {
        // In use: the end of that use starts a new wait.
        if (!await state.Gate.WaitAsync(0)) return;
        try
        {
            AcceleratorResidentRegistration[] residents;
            lock (state.Sync)
            {
                if (wait != state.IdleWait) return;
                residents = OnePerParticipant(state.Registrations.Values);
            }

            var refused = false;
            foreach (var resident in residents)
            {
                AcceleratorReleaseResult result;
                try { result = await resident.ReleaseAsync(CancellationToken.None); }
                catch (Exception ex) { result = AcceleratorReleaseResult.Refused(ex.Message); }

                if (result.Success)
                {
                    _log($"[Accelerator] {resident.ParticipantId} released after " +
                         $"{IdleReleaseAfter.TotalMinutes:0} idle minutes: {result.Detail}");
                    continue;
                }

                // Unregistered meanwhile (its provider is shutting down): not a refusal.
                lock (state.Sync)
                    if (!state.Registrations.ContainsValue(resident)) continue;
                refused = true;
                if (!state.IdleRefusalLogged)
                    _log($"[Accelerator] {resident.ParticipantId} kept its models after " +
                         $"{IdleReleaseAfter.TotalMinutes:0} idle minutes, retrying quietly: {result.Detail}");
            }

            // Refused usually means someone uses the backend directly: wait again.
            state.IdleRefusalLogged = refused;
            if (refused) StartIdleWait(state);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private AcceleratorState StateFor(string acceleratorId, string? nodeId)
        => _accelerators.GetOrAdd(Qualify(acceleratorId, nodeId), _ => new AcceleratorState());

    private sealed class Lease(Action end) : IAsyncDisposable
    {
        private Action? _end = end;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _end, null)?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
