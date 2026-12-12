using RedCompute.NodeLink.Workspaces;

namespace RedCompute.Node.Workspaces;

/// <summary>Owns one mounted volume for each durable binding on this Leaf Node.</summary>
internal sealed class WorkspaceMountBroker(
    string nodeId,
    Func<bool> isAvailable,
    Func<WorkspaceMountBinding, CancellationToken, Task<Guid?>> authorize,
    Func<WorkspaceMountBinding, Guid, CancellationToken, Task<IWorkspaceMount?>> mount) : IAsyncDisposable
{
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly Dictionary<WorkspaceMountBinding, IWorkspaceMount> _active = [];
    private bool _closed;

    internal async Task<WorkspaceMountControlReply> HandleAsync(WorkspaceMountControlRequest request, CancellationToken ct)
    {
        var binding = request.Binding ?? throw new InvalidDataException("A workspace mount binding is required.");
        if (!binding.Matches(nodeId)) return new(false, binding);
        await _changes.WaitAsync(ct);
        try
        {
            if (_closed) return new(false, binding);
            _active.TryGetValue(binding, out var existing);

            switch (request.Verb)
            {
                case WorkspaceMountControl.Probe:
                    if (!isAvailable()) return new(false, binding);
                    return request.CurrentPath is null ? new(true, binding)
                        : existing is { IsMounted: true } && PathsEqual(existing.Path, request.CurrentPath)
                            ? new(true, binding, existing.Path) : new(false, binding);
                case WorkspaceMountControl.Prepare:
                    if (!isAvailable() || await authorize(binding, ct) is not { } workspaceId || workspaceId == Guid.Empty)
                        return new(false, binding);
                    if (existing is { IsMounted: true })
                        return existing.WorkspaceId == workspaceId ? new(true, binding, existing.Path) : new(false, binding);
                    if (existing is not null)
                        await UnmountAsync(binding, existing);
                    var projected = await mount(binding, workspaceId, ct);
                    if (projected is null) return new(false, binding);
                    if (projected.WorkspaceId != workspaceId || !projected.IsMounted || !Path.IsPathFullyQualified(projected.Path))
                    {
                        await projected.DisposeAsync();
                        return new(false, binding);
                    }
                    _active.Add(binding, projected);
                    return new(true, binding, projected.Path);
                case WorkspaceMountControl.Release:
                    if (existing is not null)
                        await UnmountAsync(binding, existing);
                    return new(true, binding);
                default:
                    return new(false, binding);
            }
        }
        finally
        {
            _changes.Release();
        }
    }

    private async ValueTask UnmountAsync(WorkspaceMountBinding binding, IWorkspaceMount volume)
    {
        await volume.DisposeAsync();
        _active.Remove(binding);
    }

    public async ValueTask DisposeAsync()
    {
        await _changes.WaitAsync();
        try
        {
            _closed = true;
            List<Exception>? failures = null;
            foreach (var (binding, volume) in _active.ToArray())
            {
                try { await UnmountAsync(binding, volume); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
            if (failures is not null) throw new AggregateException("Could not unmount a workspace.", failures);
        }
        finally
        {
            _changes.Release();
        }
    }

    private static bool PathsEqual(string a, string b)
    {
        if (!Path.IsPathFullyQualified(a) || !Path.IsPathFullyQualified(b)) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (ArgumentException) { return false; }
    }
}

internal interface IWorkspaceMount : IAsyncDisposable
{
    Guid WorkspaceId { get; }
    string Path { get; }
    bool IsMounted { get; }
}
