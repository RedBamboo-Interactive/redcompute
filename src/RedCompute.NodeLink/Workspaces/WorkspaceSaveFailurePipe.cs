using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RedCompute.NodeLink.Workspaces;

public sealed record WorkspaceSaveFailure(WorkspaceMountBinding Binding, Guid WorkspaceId, Guid OperationId,
    string RelativePath, DateTimeOffset OccurredAt, string Reason, int WriterPid, long WriterCreatedUtcTicks)
{
    public bool IsValid => Binding?.Scope is { } scope && Binding.Matches(scope.NodeId)
        && WorkspaceId != Guid.Empty && OperationId != Guid.Empty
        && WorkspaceProjectionProtocol.ValidPath(RelativePath, allowRoot: false)
        && Reason is "workspace_save_unconfirmed" or "workspace_save_failed" or "workspace_revision_conflict"
        && WriterPid > 0 && WriterCreatedUtcTicks is > 0 and <= 3155378975999999999L;
}

/// <summary>Same-user node-to-worker transport for one recovery reference, never file content.</summary>
public static class WorkspaceSaveFailurePipe
{
    private const int MaxBytes = 16 * 1024;

    public static string Name(string controlPipe, string runtimeId)
        => "leaf-workspace-save-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(controlPipe + "/" + runtimeId)));

    public static async Task<bool> SendAsync(string controlPipe, WorkspaceSaveFailure failure, CancellationToken ct)
    {
        if (!failure.IsValid) return false;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(failure, LinkProtocol.Json);
        if (bytes.Length > MaxBytes) return false;
        await using var pipe = new NamedPipeClientStream(".", Name(controlPipe, failure.Binding.Scope.RuntimeId), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(ct).ConfigureAwait(false);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await pipe.WriteAsync(header, ct).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        return await pipe.ReadAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false) == 1 && header[0] == 1;
    }

    public static async Task ServeAsync(Stream pipe, Func<WorkspaceSaveFailure, CancellationToken, Task<bool>> admit, CancellationToken ct)
    {
        var header = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxBytes) return;
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        var failure = JsonSerializer.Deserialize<WorkspaceSaveFailure>(bytes, LinkProtocol.Json);
        header[0] = failure?.IsValid == true && await admit(failure, ct).ConfigureAwait(false) ? (byte)1 : (byte)0;
        await pipe.WriteAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
    }
}
