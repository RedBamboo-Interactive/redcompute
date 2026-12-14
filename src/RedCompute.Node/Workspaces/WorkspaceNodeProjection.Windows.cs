using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Node.Control;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;

namespace RedCompute.Node.Workspaces;

/// <summary>The Windows node resolves signed session references through the paired controller and owns the mount.</summary>
internal sealed class WorkspaceNodeProjection(
    NodePaths paths, string nodeId, Guid? installationId, Func<LinkSession?> currentLink, NodeLog? traceLog) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private WorkspaceMountBroker? _broker;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WorkspaceCommitter> _committers =
        new(StringComparer.OrdinalIgnoreCase);

    private IWorkspaceMount? OpenMount(WorkspaceMountControlRequest request, Guid workspaceId)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var location = NodeStoragePlacement.Read(paths).SelectWorkspace(paths, request);
        if (location is null) return null;
        NodeStoragePlacement.RefuseRedirected(location.MountRoot);
        NodeStoragePlacement.RefuseRedirected(location.RecoveryRoot);
        var committer = installationId is { } installation
            ? _committers.GetOrAdd(location.RecoveryRoot, recoveryRoot =>
                new WorkspaceCommitter(new WorkspaceWriteRecoveryStore(recoveryRoot, installation, nodeId), ExchangeAsync))
            : null;
        return WinFspWorkspaceMount.Open(location.MountRoot, request, workspaceId,
            (operation, token) => ExchangeAsync(operation, default, token), committer, PublishFailureAsync);
    }

    internal static bool NativeAvailable()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinFsp");
        try
        {
            using var machine = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine,
                Microsoft.Win32.RegistryView.Registry32);
            using var key = machine.OpenSubKey(@"SOFTWARE\WinFsp");
            var installed = key?.GetValue("InstallDir") as string;
            var sideBySide = key?.GetValue("SxsDir") as string;
            return HasRuntime(sideBySide) || HasRuntime(installed) || HasRuntime(fallback);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return HasRuntime(fallback);
        }
    }

    private static bool HasRuntime(string? directory)
        => !string.IsNullOrWhiteSpace(directory) && File.Exists(Path.Combine(directory, "bin", "winfsp-x64.dll"));

    public async Task<JsonObject> HandleControlAsync(JsonObject message, CancellationToken ct)
    {
        var request = message.Deserialize<WorkspaceMountControlRequest>(Json);
        if (request?.Binding is not { } binding || !WorkspaceMountControl.IsVerb(request.Verb) || !binding.Matches(nodeId))
            throw new InvalidDataException("Invalid workspace mount control request.");

        var broker = LazyInitializer.EnsureInitialized(ref _broker, () => new WorkspaceMountBroker(nodeId,
            () => currentLink() is { } link && WorkspaceProjectionProtocol.Available(link),
            async (mount, token) =>
            {
                var reply = await ExchangeAsync(new(mount, WorkspaceProjectionOperation.Probe), default, token);
                return reply.Status is { StatusCode: 200, WorkspaceId: { } id } ? id : null;
            },
            (mount, workspaceId, _) => Task.FromResult(OpenMount(mount, workspaceId))));
        var reply = await broker.HandleAsync(request, ct);
        return JsonSerializer.SerializeToNode(reply, Json)!.AsObject();
    }

    private Task<bool> PublishFailureAsync(WorkspaceSaveFailure failure, CancellationToken ct)
        => WorkspaceSaveFailurePipe.SendAsync(ControlChannel.PipeName(paths), failure, ct);

    private async Task<WorkspaceProjectionReply> ExchangeAsync(WorkspaceProjectionRequest request,
        ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (currentLink() is not { } link || !WorkspaceProjectionProtocol.Available(link))
            return WorkspaceProjectionReply.Error(503, "workspace_unavailable");
        var started = traceLog is null ? 0 : Stopwatch.GetTimestamp();
        WorkspaceProjectionReply? reply = null;
        try { return reply = await WorkspaceProjectionLink.ExchangeAsync(link, request, bytes, ct); }
        catch (LinkChannelResetException) { return reply = WorkspaceProjectionReply.Error(503, "workspace_unavailable"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return reply = WorkspaceProjectionReply.Error(503, "workspace_unavailable");
        }
        finally
        {
            if (traceLog is not null)
                traceLog.Info("workspace-exchange " + JsonSerializer.Serialize(new
                {
                    sessionId = request.Binding.Scope.LogicalSessionId,
                    operation = request.Operation.ToString(),
                    status = reply?.Status.StatusCode,
                    elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    requestBytes = bytes.Length,
                    responseBytes = reply?.Body.Length ?? 0,
                }, Json));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_broker is { } broker) await broker.DisposeAsync();
    }
}
