using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using RedCompute.App.Services.Placement;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;

namespace RedCompute.App.Services.Nodes;

/// <summary>The managed runtime asks the same-user Leaf Node for its authorized WinFsp mount.</summary>
internal sealed class RemoteAgentWorkspacePreparer(
    Func<WorkspaceMountControlRequest, CancellationToken, Task<WorkspaceMountControlReply?>> exchange) : IRemoteSessionWorkspacePreparer
{
    internal RemoteAgentWorkspacePreparer(string pipeName)
        : this((request, ct) => ExchangeWithNodeAsync(pipeName, request, ct))
    {
    }

    public bool IsReady(SessionRuntimeScope scope, WorkspacePlacement workspace, string? currentPath)
    {
        var binding = new WorkspaceMountBinding(scope, workspace.AgentId);
        if (!binding.Matches(scope.NodeId)) return false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var task = RequestAsync(WorkspaceMountControl.Probe, binding, currentPath, deadline.Token);
        try
        {
            var reply = task.WaitAsync(deadline.Token).GetAwaiter().GetResult();
            return reply is { Ready: true } && (currentPath is null || WorkspaceMountControl.PathsEqual(currentPath, reply.Path));
        }
        catch (OperationCanceledException) { return false; }
    }

    public async Task<string?> PrepareAsync(SessionRuntimeScope scope, WorkspacePlacement workspace, string? currentPath,
        bool preferChild, CancellationToken ct)
    {
        var binding = new WorkspaceMountBinding(scope, workspace.AgentId);
        if (!binding.Matches(scope.NodeId)) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            // A durable session keeps the exact cwd it was started in. The preference is only for new launches.
            var useChild = currentPath is null ? preferChild : WorkspaceMountControl.IsChildPath(currentPath);
            var verb = useChild ? WorkspaceMountControl.PrepareChild : WorkspaceMountControl.Prepare;
            var reply = await RequestAsync(verb, binding, currentPath, deadline.Token)
                .WaitAsync(deadline.Token).ConfigureAwait(false);
            if (reply is not { Ready: true, Path: { } path } || !Path.IsPathFullyQualified(path)) return null;
            var prepared = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return useChild == WorkspaceMountControl.IsChildPath(prepared)
                && (currentPath is null || WorkspaceMountControl.PathsEqual(currentPath, prepared)) ? prepared : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (ArgumentException) { return null; }
    }

    private async Task<WorkspaceMountControlReply?> RequestAsync(string verb, WorkspaceMountBinding binding,
        string? currentPath, CancellationToken ct)
    {
        try
        {
            var reply = await exchange(new(verb, binding, currentPath), ct).ConfigureAwait(false);
            return reply?.Binding == binding ? reply : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or JsonException)
        {
            return null;
        }
    }

    private static async Task<WorkspaceMountControlReply?> ExchangeWithNodeAsync(string pipeName,
        WorkspaceMountControlRequest request, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !WorkspaceMountControl.IsPipeName(pipeName)) return null;
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(ct).ConfigureAwait(false);
        return await WorkspaceMountControl.SendAsync(pipe, request, ct).ConfigureAwait(false);
    }
}
