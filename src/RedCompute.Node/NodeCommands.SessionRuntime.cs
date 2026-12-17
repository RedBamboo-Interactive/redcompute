using System.Text.Json;
using RedCompute.Core.Configuration;
using RedCompute.Core.Storage;
using RedCompute.Node.Control;
using RedCompute.Node.Runtimes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node;

public sealed partial class NodeCommands
{
    /// <summary>The session providers a provisioned worker can run, by instance id, and their provider types.</summary>
    internal static readonly IReadOnlyDictionary<string, string> SessionWorkerProviders = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["codex"] = "Codex",
        ["claude-code"] = "ClaudeCode",
    };

    /// <summary>
    /// Creates an owner-run session worker configuration in Leaf Node's own data directory: Codex by default, or the
    /// providers <c>--providers</c> names (<c>codex</c>, <c>claude-code</c>; the first is the default). A former node zero
    /// that keeps running its Claude Code and Codex sessions in its checkouts after a transfer needs both.
    /// </summary>
    private async Task<int> ProvisionSessionRuntimeAsync(string? kind, Dictionary<string, string?> options,
        RuntimeRegistry registry, CancellationToken ct)
    {
        if (kind != SessionRuntimeProtocol.Kind
            || options.Keys.Any(key => key is not ("port" or "api-port" or "id" or "repositories" or "providers")))
            throw new NodeCommandException("usage", "Use leaf-node runtime provision ai-session.v1 --port <port> --api-port <port> [--repositories <folder>] [--id <id>] [--providers codex,claude-code].",
                NodeExitCodes.Usage);
        var providers = (options.GetValueOrDefault("providers") ?? "codex").Split(',', StringSplitOptions.TrimEntries);
        if (options.ContainsKey("providers") && options["providers"] is null
            || providers.Length == 0 || providers.Any(name => !SessionWorkerProviders.ContainsKey(name)) || providers.Distinct().Count() != providers.Length)
            throw new NodeCommandException("usage", "--providers takes codex, claude-code or both, separated by a comma.", NodeExitCodes.Usage);
        if (!int.TryParse(options.GetValueOrDefault("port"), out var runtimePort)
            || !int.TryParse(options.GetValueOrDefault("api-port"), out var apiPort)
            || runtimePort is < 1024 or > 65535 || apiPort is < 1024 or > 65535 || runtimePort == apiPort)
            throw new NodeCommandException("usage", "Choose two different ports in the range 1024 to 65535.", NodeExitCodes.Usage);

        var runtimeId = options.GetValueOrDefault("id") ?? "sessions";
        if (!ForwardOpen.IsRuntimeId(runtimeId))
            throw new NodeCommandException("usage", "Choose a valid runtime id.", NodeExitCodes.Usage);
        if (env.StateStore.Load().Pairing?.LinkPin is null)
            throw new NodeCommandException("not_pinned", "Pair this Leaf Node with an encrypted link before provisioning its AI session runtime.");

        var repositories = options.GetValueOrDefault("repositories");
        if (options.ContainsKey("repositories") && (repositories is null || !Path.IsPathFullyQualified(repositories)
            || !Directory.Exists(repositories)))
            throw new NodeCommandException("usage", "--repositories must name an existing absolute folder.", NodeExitCodes.Usage);

        var root = Path.Combine(env.Paths.Data, "session-workers", runtimeId);
        var registration = new RuntimeRegistration
        {
            Id = runtimeId,
            Kind = SessionRuntimeProtocol.Kind,
            Managed = HostRuntimeManagement.Attach,
            ProvisionedSessionWorker = true,
            Port = runtimePort,
            AddedAt = env.Time.GetUtcNow(),
        };
        var config = new RedComputeConfig
        {
            ApiPort = apiPort,
            RedLeafUrl = "http://127.0.0.1:0",
            RemoteSessionRuntime = new RemoteSessionRuntimeConfig
            {
                RuntimeId = runtimeId,
                Port = runtimePort,
                PairingStatePath = env.Paths.StateFile,
                NodeStorageAnchor = env.Paths.StorageAnchor,
                WorkspaceControlPipe = OperatingSystem.IsWindows() ? ControlChannel.PipeName(env.Paths) : null,
                ManagedProviderInstances = [.. providers],
                ManagedRepositoryRoots = repositories is null ? [] : [Path.GetFullPath(repositories)],
            },
            Capabilities = new()
            {
                ["ai-session"] = new CapabilityConfig
                {
                    ActiveProvider = providers[0],
                    Providers = providers.ToDictionary(name => name, name => new ProviderConfig { Type = SessionWorkerProviders[name] }),
                },
            },
        };
        var registered = registry.Load().FirstOrDefault(candidate => candidate.Id == runtimeId);
        if (registered is not null && (registered.Kind != registration.Kind || registered.Port != runtimePort
            || registered.Managed != registration.Managed || !registered.ProvisionedSessionWorker))
            throw new NodeCommandException("runtime_exists", "That runtime id is already registered with different settings.");

        var configPath = Path.Combine(root, "config.json");
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
        try
        {
            Directory.CreateDirectory(root);
            using var provisionLock = new FileStream(configPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (File.Exists(configPath))
            {
                var existing = JsonSerializer.Deserialize<RedComputeConfig>(File.ReadAllText(configPath));
                var worker = existing?.RemoteSessionRuntime;
                if (existing?.ApiPort != apiPort || worker is null || worker.RuntimeId != runtimeId
                    || worker.Port != runtimePort || worker.PairingStatePath != env.Paths.StateFile
                    || worker.NodeStorageAnchor != config.RemoteSessionRuntime.NodeStorageAnchor
                    || worker.WorkspaceControlPipe != config.RemoteSessionRuntime.WorkspaceControlPipe
                    || !worker.ManagedProviderInstances.SequenceEqual(config.RemoteSessionRuntime.ManagedProviderInstances)
                    || !worker.ManagedRepositoryRoots.SequenceEqual(config.RemoteSessionRuntime.ManagedRepositoryRoots))
                    throw new NodeCommandException("worker_exists", "The installed worker has different settings. Its existing configuration was preserved.");
            }
            else
                DurableFile.WriteAllText(configPath, json, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (registered is null) registry.Add(registration);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new NodeCommandException("worker_provisioning_failed", "The node could not save its session runtime configuration.",
                NodeExitCodes.Configuration, error);
        }

        env.Audit.Record("local", "runtime-provision", runtimeId, string.Join(",", providers));
        output.WriteLine($"Session runtime '{runtimeId}' configured for {string.Join(" and ", providers)} on port {runtimePort}.");
        output.WriteLine($"Run the installed RedCompute worker on this node with {ComputeStorage.DataRootVariable}={root}.");
        await NotifyAgentAsync(ct);
        return NodeExitCodes.Ok;
    }
}
