using System.Text.Json;

namespace RedCompute.NodeLink.Workspaces;

/// <summary>The local same-user control calls that the managed runtime uses for the Leaf Node mount.</summary>
public static class WorkspaceMountControl
{
    public const string Probe = "workspace-probe";
    public const string Prepare = "workspace-prepare";
    public const string PrepareChild = "workspace-prepare-child";
    public const string WorkspaceDirectory = "workspace";
    public const string Release = "workspace-release";
    public const int MaxMessageBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsVerb(string? verb) => verb is Probe or Prepare or PrepareChild or Release;

    public static bool IsPipeName(string? value)
        => value is { Length: > 10 and <= 200 } && value.StartsWith("leaf-node-", StringComparison.Ordinal)
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static bool IsChildPath(string path)
        => string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), WorkspaceDirectory,
            StringComparison.OrdinalIgnoreCase);

    public static bool PathsEqual(string a, string? b)
    {
        if (!Path.IsPathFullyQualified(a) || !Path.IsPathFullyQualified(b ?? "")) return false;
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b!)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (ArgumentException) { return false; }
    }

    public static async Task<WorkspaceMountControlReply?> SendAsync(Stream stream, WorkspaceMountControlRequest request,
        CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        if (bytes.Length > MaxMessageBytes) throw new InvalidDataException("Workspace mount request is too large.");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        using var reply = new MemoryStream();
        var buffer = new byte[1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) return null;
            var end = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var count = end >= 0 ? end : read;
            if (reply.Length + count > MaxMessageBytes) throw new InvalidDataException("Workspace mount reply is too large.");
            reply.Write(buffer, 0, count);
            if (end >= 0) return JsonSerializer.Deserialize<WorkspaceMountControlReply>(
                reply.GetBuffer().AsSpan(0, (int)reply.Length), Json);
        }
    }
}

public sealed record WorkspaceMountControlRequest(string Verb, WorkspaceMountBinding Binding, string? CurrentPath = null);
public sealed record WorkspaceMountControlReply(bool Ready, WorkspaceMountBinding Binding, string? Path = null);
