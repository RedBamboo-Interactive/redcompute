namespace RedCompute.Core.Configuration;

/// <summary>Locally owned enablement and workspace grants for an attached session runtime.</summary>
public sealed class RemoteSessionRuntimeConfig
{
    public int Port { get; set; }
    public string RuntimeId { get; set; } = "";
    public string PairingStatePath { get; set; } = "";
    public string? NodeStorageAnchor { get; set; }
    public string? WorkspaceControlPipe { get; set; }
    public List<RemoteSessionWorkspaceConfig> Workspaces { get; set; } = [];
    public List<string> ManagedProviderInstances { get; set; } = [];
    public List<string> ManagedRepositoryRoots { get; set; } = [];

    /// <summary>
    /// The data root of the RedCompute that ran on this machine as node zero before a transfer of ownership (slice 1b):
    /// the worker takes over that RedCompute's Claude Code and Codex sessions from it (read only). Null: none.
    /// </summary>
    public string? CarriedDataRoot { get; set; }
}

public sealed record RemoteSessionWorkspaceConfig(string Reference, string OwnerId, string ProjectPath,
    string ProviderInstanceId, string AccessLevel, Guid? RepositoryId = null);
