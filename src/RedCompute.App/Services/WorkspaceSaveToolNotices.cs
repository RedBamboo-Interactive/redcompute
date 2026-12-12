using System.IO;

namespace RedCompute.App.Services;

internal sealed record WorkspaceSaveToolQuery(string SessionId, Guid AgentId, string UserId,
    string NativeSessionId, string ToolUseId, string Tool, string WorkingDirectory, string? FilePath)
{
    internal bool IsValid => SessionId is { Length: > 0 and <= 128 } && AgentId != Guid.Empty
        && UserId is { Length: > 0 and <= 128 } && NativeSessionId is { Length: > 0 and <= 128 }
        && ToolUseId is { Length: > 0 and <= 128 } && WorkingDirectory is { Length: > 0 and <= 2048 }
        && (Tool == "Bash" || Tool is ("Write" or "Edit" or "MultiEdit") && FilePath is { Length: > 0 and <= 2048 });
}

/// <summary>Failed saves awaiting the tool result in their original, still-running Claude turn.</summary>
internal sealed class WorkspaceSaveToolNotices
{
    private const int Capacity = 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];

    private sealed record Entry(string SessionId, string TurnId, string NativeSessionId,
        string Path, DateTimeOffset ExpiresAt)
    {
        internal string? ToolUseId { get; set; }
    }

    internal bool Retain(WorkspaceSaveNotice notice, string sessionId, string turnId, string nativeSessionId,
        DateTimeOffset now)
    {
        if (notice.RelativePath is not { Length: > 0 and <= 2048 } path) return false;
        lock (_gate)
        {
            foreach (var expired in _entries.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                _entries.Remove(expired);
            if (_entries.Count >= Capacity && !_entries.ContainsKey(notice.OperationId))
                return false;
            _entries.TryAdd(notice.OperationId, new Entry(sessionId, turnId, nativeSessionId, path, now + Lifetime));
            return true;
        }
    }

    internal bool HasPending(string sessionId, DateTimeOffset now)
    {
        lock (_gate)
            return _entries.Values.Any(entry => entry.SessionId == sessionId && entry.ExpiresAt > now);
    }

    internal IReadOnlyList<Guid> Claim(WorkspaceSaveToolQuery query, string workspaceRoot, string turnId, DateTimeOffset now)
    {
        var cwd = RelativeTo(workspaceRoot, query.WorkingDirectory);
        if (cwd is null) return [];
        var path = query.Tool == "Bash" ? null : RelativeTo(workspaceRoot, query.FilePath!, query.WorkingDirectory);
        if (query.Tool != "Bash" && string.IsNullOrEmpty(path)) return [];

        lock (_gate)
        {
            var matches = _entries.Where(pair => pair.Value is { } entry && entry.ExpiresAt > now
                && entry.SessionId == query.SessionId && entry.TurnId == turnId && entry.NativeSessionId == query.NativeSessionId
                && (entry.ToolUseId is null || entry.ToolUseId == query.ToolUseId)
                && (path is null || string.Equals(path, entry.Path,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                .Take(8).ToArray();
            foreach (var pair in matches)
                pair.Value.ToolUseId = query.ToolUseId;
            return matches.Select(pair => pair.Key).ToArray();
        }
    }

    private static string? RelativeTo(string workspaceRoot, string path, string? workingDirectory = null)
    {
        try
        {
            var full = workingDirectory is null ? Path.GetFullPath(path) : Path.GetFullPath(path, workingDirectory);
            var relative = Path.GetRelativePath(workspaceRoot, full).Replace('\\', '/');
            return relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)
                ? null : relative;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
