using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using RedCompute.NodeLink.Workspaces;

namespace RedCompute.App.Services.Nodes;

internal sealed class RemoteWorkspaceSaveReceiver : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _run;

    internal RemoteWorkspaceSaveReceiver(string nodePipe, string runtimeId,
        Func<WorkspaceSaveFailure, CancellationToken, Task<bool>> admit)
        => _run = RunAsync(WorkspaceSaveFailurePipe.Name(nodePipe, runtimeId), admit, _stop.Token);

    private static async Task RunAsync(string pipeName, Func<WorkspaceSaveFailure, CancellationToken, Task<bool>> admit,
        CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                try { await WorkspaceSaveFailurePipe.ServeAsync(pipe, admit, deadline.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or JsonException or OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _run.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
