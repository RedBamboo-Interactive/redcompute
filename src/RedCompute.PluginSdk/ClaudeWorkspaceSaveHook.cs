using System.Text.Json;

namespace RedCompute.PluginSdk;

/// <summary>Worker-local settings for Claude to read a save outcome in its open tool turn.</summary>
public sealed record ClaudeWorkspaceSaveHook(Uri Endpoint, string Token)
{
    public const string Header = "X-Leaf-Workspace-Save-Hook";
    private const string TokenVariable = "LEAF_WORKSPACE_SAVE_HOOK_TOKEN";

    public override string ToString() => Endpoint.AbsoluteUri;

    public IReadOnlyDictionary<string, string> Apply(List<string> arguments,
        IReadOnlyDictionary<string, string>? environment)
    {
        var checks = new[]
        {
            new
            {
                matcher = "Write|Edit|MultiEdit|Bash",
                hooks = new[]
                {
                    new
                    {
                        type = "http",
                        url = Endpoint.AbsoluteUri,
                        timeout = 3,
                        headers = new Dictionary<string, string> { [Header] = "$" + TokenVariable },
                        allowedEnvVars = new[] { TokenVariable },
                    },
                },
            },
        };
        arguments.AddRange(["--settings", JsonSerializer.Serialize(new
        {
            hooks = new { PostToolUse = checks, PostToolUseFailure = checks },
        })]);
        var overlay = environment is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase);
        overlay[TokenVariable] = Token;
        return overlay;
    }
}

public static class ClaudeWorkspaceSaveHookScope
{
    private static readonly AsyncLocal<(string Session, ClaudeWorkspaceSaveHook Hook)?> Pending = new();
    private static Func<string, ClaudeWorkspaceSaveHook?>? _resolve;

    // An initial launch has not yet produced a durable native binding. Relaunches can resolve
    // their binding from the worker's existing receipt, including forced-interrupt recovery.
    public static ClaudeWorkspaceSaveHook? For(string sessionId)
        => Pending.Value is { } launch && launch.Session == sessionId
            ? launch.Hook : Volatile.Read(ref _resolve)?.Invoke(sessionId);

    public static IDisposable Push(string sessionId, ClaudeWorkspaceSaveHook hook)
    {
        var previous = Pending.Value;
        Pending.Value = (sessionId, hook);
        return new Restore(() => Pending.Value = previous);
    }

    public static IDisposable ResolveOnWorker(Func<string, ClaudeWorkspaceSaveHook?> resolve)
    {
        if (Interlocked.CompareExchange(ref _resolve, resolve, null) is not null)
            throw new InvalidOperationException("A worker already owns Claude workspace save hooks.");
        return new Restore(() => Interlocked.CompareExchange(ref _resolve, null, resolve));
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
