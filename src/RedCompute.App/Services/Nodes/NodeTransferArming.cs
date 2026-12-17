using System.Collections.Concurrent;
using RedCompute.NodeLink.Transfer;

namespace RedCompute.App.Services.Nodes;

/// <summary>One armed transfer: the node it targets, the kernel's transfer id, and until when the lease holds.</summary>
public sealed record NodeTransferLease(string NodeId, string TransferId, DateTimeOffset ArmedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// Which nodes the kernel armed for a transfer of ownership (slice 1a). Only the kernel arms or disarms
/// (<c>PUT /nodes/internal/transfer/arm</c>). An arm is a lease: it ends at <see cref="NodeTransferLease.ExpiresAt"/>
/// unless the kernel renews it with the same transfer id, so a kernel that stopped driving its transfer cannot leave the
/// feature offered. Kept in memory only: a RedCompute restart disarms every node and the kernel arms again. While a node
/// is armed NodeHub lists <c>leaf.transfer.v1</c> to it alone; every change of a node's armed state renegotiates that
/// node's link (<see cref="Changed"/>).
/// </summary>
public sealed class NodeTransferArming : IDisposable
{
    public static readonly TimeSpan MinLease = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxLease = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, (NodeTransferLease Lease, ITimer Expiry)> _leases = new(StringComparer.Ordinal);

    public NodeTransferArming(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>A node's armed state changed (armed, disarmed or expired): its link must renegotiate.</summary>
    public event Action<string>? Changed;

    public bool IsArmed(string nodeId) => Find(nodeId) is not null;

    public NodeTransferLease? Find(string nodeId)
    {
        lock (_gate)
            return _leases.TryGetValue(nodeId, out var entry) && entry.Lease.ExpiresAt > _time.GetUtcNow() ? entry.Lease : null;
    }

    public IReadOnlyList<NodeTransferLease> List()
    {
        var now = _time.GetUtcNow();
        lock (_gate) return _leases.Values.Select(entry => entry.Lease).Where(lease => lease.ExpiresAt > now).OrderBy(lease => lease.NodeId, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Arms <paramref name="nodeId"/> for <paramref name="transferId"/>, or renews that lease. Returns the lease and whether
    /// the node was not armed before (its link then renegotiates). Throws <see cref="InvalidOperationException"/> when the
    /// node is armed for another transfer.
    /// </summary>
    public (NodeTransferLease Lease, bool Newly) Arm(string nodeId, string transferId, TimeSpan lease)
    {
        lease = lease < MinLease ? MinLease : lease > MaxLease ? MaxLease : lease;
        bool newly;
        NodeTransferLease armed;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (_leases.TryGetValue(nodeId, out var existing))
            {
                if (existing.Lease.ExpiresAt > now && existing.Lease.TransferId != transferId)
                    throw new InvalidOperationException("The node is armed for another transfer.");
                existing.Expiry.Dispose();
                newly = existing.Lease.ExpiresAt <= now;
                armed = newly ? new NodeTransferLease(nodeId, transferId, now, now + lease) : existing.Lease with { ExpiresAt = now + lease };
            }
            else
            {
                newly = true;
                armed = new NodeTransferLease(nodeId, transferId, now, now + lease);
            }
            var timer = _time.CreateTimer(_ => Expire(nodeId, armed), null, lease, Timeout.InfiniteTimeSpan);
            _leases[nodeId] = (armed, timer);
        }
        if (newly) Changed?.Invoke(nodeId);
        return (armed, newly);
    }

    /// <summary>Disarms the node's lease for <paramref name="transferId"/>; false when it was not armed. Throws when armed for another transfer.</summary>
    public bool Disarm(string nodeId, string transferId)
    {
        lock (_gate)
        {
            if (!_leases.TryGetValue(nodeId, out var existing)) return false;
            var live = existing.Lease.ExpiresAt > _time.GetUtcNow();
            if (live && existing.Lease.TransferId != transferId)
                throw new InvalidOperationException("The node is armed for another transfer.");
            existing.Expiry.Dispose();
            _leases.Remove(nodeId);
            if (!live) return false;
        }
        Changed?.Invoke(nodeId);
        return true;
    }

    private void Expire(string nodeId, NodeTransferLease lease)
    {
        lock (_gate)
        {
            if (!_leases.TryGetValue(nodeId, out var current) || current.Lease != lease) return;
            current.Expiry.Dispose();
            _leases.Remove(nodeId);
        }
        Changed?.Invoke(nodeId);
    }

    public static bool IsTransferId(string? value)
        => value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var (_, entry) in _leases) entry.Expiry.Dispose();
            _leases.Clear();
        }
    }
}

/// <summary>
/// The latest <c>transfer.progress</c> each node pushed, and waiters for the next one: the long poll of
/// <c>GET /nodes/internal/transfer/{nodeId}/status</c>.
/// </summary>
public sealed class NodeTransferProgressBoard
{
    private readonly ConcurrentDictionary<string, TransferProgress> _latest = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _next = new(StringComparer.Ordinal);

    public TransferProgress? Latest(string nodeId) => _latest.TryGetValue(nodeId, out var progress) ? progress : null;

    public void Record(string nodeId, TransferProgress progress)
    {
        _latest.AddOrUpdate(nodeId, progress, (_, previous) =>
            previous.OperationId == progress.OperationId && previous.Sequence > progress.Sequence ? previous : progress);
        if (_next.TryRemove(nodeId, out var waiters)) waiters.TrySetResult();
    }

    /// <summary>Waits until a progress newer than <paramref name="after"/> arrives, or <paramref name="wait"/> ends.</summary>
    public async Task WaitAsync(string nodeId, long after, TimeSpan wait, CancellationToken ct)
    {
        if (wait <= TimeSpan.Zero || Latest(nodeId) is { } latest && latest.Sequence > after) return;
        var next = _next.GetOrAdd(nodeId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Latest(nodeId) is { } again && again.Sequence > after) return;
        try
        {
            await next.Task.WaitAsync(wait, ct);
        }
        catch (TimeoutException)
        {
        }
    }
}
