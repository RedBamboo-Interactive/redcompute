using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RedCompute.NodeLink.Local;

/// <summary>Where this OS user's leaf-node agent listens for its control channel.</summary>
/// <param name="PipeName">Windows: the named pipe (created <see cref="PipeOptions.CurrentUserOnly"/>).</param>
/// <param name="SocketPath">Linux and other Unix: the 0600 socket in the user's runtime folder.</param>
public sealed record LocalNodeEndpoint(string? PipeName, string? SocketPath);

/// <summary>
/// The leaf-node control channel (one JSON request line, one JSON answer line, same OS user only), shared by the
/// <c>leaf-node</c> CLI and by RedCompute on the same machine, which asks its own user's leaf-node for the local
/// operations of a transfer of ownership (the source PC's adoption key and custody, and the target's retirement once it
/// became node zero). Where the agent listens follows <c>NodePaths</c> and <c>ControlChannel</c> exactly:
/// <list type="bullet">
/// <item>Windows: the pipe <c>leaf-node-&lt;user SID&gt;</c>.</item>
/// <item>Linux: <c>$XDG_RUNTIME_DIR/leaf-node.sock</c>, or without a runtime folder <c>$XDG_STATE_HOME/leaf-node/leaf-node.sock</c>
/// (<c>~/.local/state</c> by default). <c>XDG_DATA_HOME</c> plays no part, so a RedLeaf installed with its own data home
/// (a transferred receiver) still finds the node.</item>
/// <item><c>LEAF_NODE_HOME</c> (tests, a second agent): the socket under <c>&lt;home&gt;/run</c>, the pipe name suffixed with
/// the first 12 hex digits of SHA-256 of the full home path.</item>
/// </list>
/// </summary>
public static class LocalNodeControl
{
    public const string HomeVariable = "LEAF_NODE_HOME";
    public const string SocketName = "leaf-node.sock";
    public const int MaxMessageBytes = 64 * 1024;

    /// <summary>The pipe name for <paramref name="isolatedHome"/> (the full <c>LEAF_NODE_HOME</c> path, or null).</summary>
    public static string PipeName(string? isolatedHome)
    {
        var user = OperatingSystem.IsWindows()
            ? System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName
            : Environment.UserName;
        return "leaf-node-" + (isolatedHome is null
            ? user
            : user + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(isolatedHome)))[..12].ToLowerInvariant());
    }

    /// <summary>This user's endpoint from the environment, as the agent resolves it.</summary>
    public static LocalNodeEndpoint Resolve(Func<string, string?> getVariable, string userHome, bool windows)
    {
        var home = getVariable(HomeVariable);
        if (!string.IsNullOrWhiteSpace(home) && Path.IsPathFullyQualified(home))
        {
            home = Path.GetFullPath(home);
            return windows ? new(PipeName(home), null) : new(null, Path.Combine(home, "run", SocketName));
        }
        if (windows) return new(PipeName(null), null);
        var runtime = getVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtime) && Path.IsPathFullyQualified(runtime)) return new(null, Path.Combine(runtime, SocketName));
        var state = getVariable("XDG_STATE_HOME");
        var stateHome = !string.IsNullOrWhiteSpace(state) && Path.IsPathFullyQualified(state) ? state : Path.Combine(userHome, ".local", "state");
        return new(null, Path.Combine(stateHome, "leaf-node", SocketName));
    }

    /// <summary>This process's own endpoint.</summary>
    public static LocalNodeEndpoint ForThisUser()
        => Resolve(Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            OperatingSystem.IsWindows());

    /// <summary>
    /// One request to the running agent: its answer, or null when no agent listens for this user. Throws
    /// <see cref="IOException"/> when the agent closed the channel without answering, and
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> or the timeout ends it after connecting.
    /// </summary>
    public static async Task<JsonObject?> SendAsync(LocalNodeEndpoint endpoint, JsonObject request, TimeSpan timeout,
        CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        Stream stream;
        try
        {
            if (endpoint.PipeName is { } name)
            {
                var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.ConnectAsync(TimeSpan.FromSeconds(2), deadline.Token);
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
                stream = pipe;
            }
            else
            {
                if (endpoint.SocketPath is not { } path || !File.Exists(path)) return null;
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), deadline.Token);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
                stream = new NetworkStream(socket, ownsSocket: true);
            }
        }
        catch (Exception error) when (error is TimeoutException or SocketException or IOException or UnauthorizedAccessException
                                          || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }

        await using (stream)
        {
            await WriteMessageAsync(stream, request, deadline.Token);
            return await ReadMessageAsync(stream, deadline.Token)
                   ?? throw new IOException("Leaf Node closed the control channel without answering.");
        }
    }

    public static async Task<JsonObject?> ReadMessageAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one, ct);
            if (read == 0) break;
            if (one[0] == (byte)'\n') break;
            buffer.WriteByte(one[0]);
            if (buffer.Length > MaxMessageBytes) throw new InvalidDataException("control message too large");
        }
        if (buffer.Length == 0) return null;
        return JsonNode.Parse(buffer.ToArray()) as JsonObject;
    }

    public static async Task WriteMessageAsync(Stream stream, JsonObject message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }
}
