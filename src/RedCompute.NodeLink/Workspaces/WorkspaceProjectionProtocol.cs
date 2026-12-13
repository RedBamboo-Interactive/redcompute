using System.Text.Json.Nodes;

namespace RedCompute.NodeLink.Workspaces;

/// <summary>A node-initiated filesystem exchange on an authenticated Leaf link.</summary>
public static class WorkspaceProjectionProtocol
{
    public const string Feature = "workspace.vfs.v1";
    public const int MaxBodyBytes = 8 * 1024 * 1024;
    public const int ChunkBytes = 64 * 1024;
    public const int MaxListingEntries = 256;

    public static bool Available(LinkSession session)
        => session.HasFeature(Feature) && session.PeerStaticKey is not null;

    public static bool ValidPath(string? path, bool allowRoot)
    {
        if (path == "") return allowRoot;
        return path is { Length: > 0 and <= 2048 }
            && !path.Any(c => char.IsControl(c) || c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
            && path.Split('/').All(part => part is not ("" or "." or "..")
                && part.Length <= 255 && !part.EndsWith('.') && !part.EndsWith(' '));
    }

    public static bool IsSave(WorkspaceProjectionOperation operation)
        => operation is WorkspaceProjectionOperation.Commit or WorkspaceProjectionOperation.Create;

    internal static JsonObject Metadata(WorkspaceProjectionRequest request)
        => new()
        {
            ["protocol"] = Feature,
            ["request"] = System.Text.Json.JsonSerializer.SerializeToNode(request, LinkProtocol.Json),
        };
}

public enum WorkspaceProjectionOperation { Probe, Stat, List, Read, Commit, Receipt, Create }

public sealed record WorkspaceMountBinding(SessionRuntimeScope Scope, Guid AgentId)
{
    public bool Matches(string nodeId)
        => AgentId != Guid.Empty && Scope is { Generation: >= 0 }
            && Scope.NodeId == nodeId && Scope.AccessScope == $"workspace:{AgentId:D}"
            && Identifier(Scope.LogicalSessionId) && Identifier(Scope.OwnerId)
            && Forward.ForwardOpen.IsRuntimeId(Scope.RuntimeId);

    private static bool Identifier(string? value)
        => value is { Length: > 0 and <= 200 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}

public sealed record WorkspaceProjectionRequest(WorkspaceMountBinding Binding, WorkspaceProjectionOperation Operation,
    string Path = "", long Offset = 0, int Length = 0, Guid? OperationId = null, Guid? PageId = null, uint? BaseRevision = null, Guid? WorkspaceId = null, Guid? ParentId = null)
{
    public bool IsValid(string nodeId)
    {
        if (Binding?.Matches(nodeId) != true || !WorkspaceProjectionProtocol.ValidPath(Path,
            allowRoot: Operation is WorkspaceProjectionOperation.Probe or WorkspaceProjectionOperation.Stat or WorkspaceProjectionOperation.List or WorkspaceProjectionOperation.Receipt)
            || Offset < 0 || Length < 0
            || (Operation == WorkspaceProjectionOperation.Probe ? WorkspaceId is not null : WorkspaceId is null || WorkspaceId == Guid.Empty))
            return false;

        var hasMutation = OperationId is not null || PageId is not null || BaseRevision is not null || ParentId is not null;
        return Operation switch
        {
            WorkspaceProjectionOperation.Probe => Path == "" && !hasMutation && Offset == 0 && Length == 0,
            WorkspaceProjectionOperation.Stat => !hasMutation && Offset == 0 && Length == 0,
            WorkspaceProjectionOperation.List => !hasMutation && Length is > 0 and <= WorkspaceProjectionProtocol.MaxListingEntries,
            WorkspaceProjectionOperation.Read => !hasMutation && Length is > 0 and <= WorkspaceProjectionProtocol.MaxBodyBytes
                && Offset <= long.MaxValue - Length,
            WorkspaceProjectionOperation.Commit or WorkspaceProjectionOperation.Create
                => OperationId is { } operation && operation != Guid.Empty
                && PageId is { } page && page != Guid.Empty && Offset == 0
                && Length <= WorkspaceProjectionProtocol.MaxBodyBytes
                && (Operation == WorkspaceProjectionOperation.Create
                    ? ParentId is { } parent && parent != Guid.Empty && BaseRevision == 0
                    : ParentId is null && BaseRevision is > 0),
            WorkspaceProjectionOperation.Receipt => Path == "" && OperationId is { } operation && operation != Guid.Empty
                && PageId is null && BaseRevision is null && ParentId is null && Offset == 0 && Length == 0,
            _ => false,
        };
    }

    internal int RequestBytes => WorkspaceProjectionProtocol.IsSave(Operation) ? Length : 0;
}

public sealed record WorkspaceProjectionStatus(int StatusCode, string? Error = null, uint? Revision = null,
    Guid? WorkspaceId = null, int Length = 0);

public sealed record WorkspaceProjectionReply(WorkspaceProjectionStatus Status, byte[] Body)
{
    public static WorkspaceProjectionReply Error(int status, string code) => new(new(status, code), []);
}

public sealed record WorkspaceProjectionEntry(string Name, bool Directory, long Size, DateTimeOffset Created, DateTimeOffset Updated,
    Guid? PageId = null, uint? Revision = null, bool Writable = false, ulong FileId = 0);

public sealed record WorkspaceProjectionDirectory(WorkspaceProjectionEntry[] Entries, long? NextOffset);
