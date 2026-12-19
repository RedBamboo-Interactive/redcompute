using System.Text.Json;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node.Runtimes;

/// <summary>The runtime kinds the agent knows (Phase 4 design 2.4). Each has its own route allowlist.</summary>
public static class RuntimeKinds
{
    public const string ComfyUi = "comfyui";

    public const string TtsLocal = "tts-local";
    public const string SttLocal = "stt-local";
    public const string Kev = "kev-local-quality";

    public static IReadOnlyList<string> All { get; } = [ComfyUi, SessionRuntimeProtocol.Kind, BuildRuntimeProtocol.Kind, TtsLocal, SttLocal, Kev];

    public static string HealthPath(string kind) => kind switch
    {
        SessionRuntimeProtocol.Kind => SessionRuntimeProtocol.HealthPath,
        BuildRuntimeProtocol.Kind => "/",
        TtsLocal or SttLocal => "/health",
        Kev => "/v1/models",
        _ => "/system_stats",
    };

    /// <summary>What a kind serves, for <c>runtime.list</c>.</summary>
    public static IReadOnlyList<string> Capabilities(string kind) => kind switch
    {
        ComfyUi => ["image-gen"],
        TtsLocal => ["tts"],
        SttLocal => ["stt"],
        Kev => ["decision"],
        SessionRuntimeProtocol.Kind => [SessionRuntimeProtocol.Kind, SessionRuntimeProtocol.BindingMoveCapability],
        BuildRuntimeProtocol.Kind => [BuildRuntimeProtocol.Kind],
        _ => [],
    };

    /// <summary>A pinned revision: a lower-case 40-character hexadecimal commit SHA (Kev's rule).</summary>
    public static bool IsCommitSha(string? value)
        => value is { Length: 40 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}

/// <summary>
/// One runtime the node's owner registered with <c>leaf-node runtime add</c> (design 2.4). Only the owner, on this
/// machine, adds, edits or removes one; the server can start, stop and reach it, never change it. A spawn-mode
/// runtime is launched from the shared recipe (<see cref="RuntimeRecipes"/>) with these settings; an attach-mode one
/// is the owner's own ComfyUI, which the agent only probes and forwards to.
/// </summary>
public sealed record RuntimeRegistration
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public string? Label { get; init; }
    public required HostRuntimeManagement Managed { get; init; }
    public bool Enabled { get; init; } = true;

    /// <summary>The runtime's own port on 127.0.0.1. The server never names a host or a port.</summary>
    public required int Port { get; init; }

    /// <summary>What the owner says it runs on: <c>cpu</c>, <c>cuda:0</c>, … (reported, never trusted for access).</summary>
    public string Accelerator { get; init; } = "cpu";

    // ---- spawn mode: the owner's local settings, fed to the shared recipe of its kind (RuntimeRecipes.ComfyUi,
    // RuntimeRecipes.LocalWsl for tts-local and stt-local, RuntimeRecipes.Kev). The server never supplies any of them.
    public string? ServerPath { get; init; }
    public string? VenvPath { get; init; }
    public string? WslDistro { get; init; }
    public string? ServerArgs { get; init; }
    public string? ModelsDirectory { get; init; }

    /// <summary>
    /// ComfyUI's <c>--output-directory</c>, <c>--input-directory</c>, <c>--temp-directory</c>, <c>--user-directory</c> and
    /// <c>--database-url</c>, as node zero's provider passed them: a former node zero keeps its outputs, uploads, workflows
    /// and job history where they were (slice 1b). Empty: ComfyUI's own folders inside the server folder.
    /// </summary>
    public string? OutputDirectory { get; init; }

    public string? InputDirectory { get; init; }

    public string? TempDirectory { get; init; }

    public string? UserDirectory { get; init; }

    public string? DatabaseUrl { get; init; }

    /// <summary>
    /// tts-local: the folder of the owner's custom voices (<c>&lt;voice&gt;/model/checkpoint/model.safetensors</c>), node
    /// zero's <c>VoicesBasePath</c>. The node lists them and loads one by name (<c>/leaf-node/voice</c>); the server never
    /// names a path.
    /// </summary>
    public string? VoicesDirectory { get; init; }

    /// <summary>
    /// tts-local, stt-local: <c>server.py --model</c> and <c>--revision</c>, as node zero's provider passed them.
    /// kev-local-quality: the model it serves and its revision (a lower-case 40-hex commit SHA), reported to the server
    /// with <see cref="CalibrationRevision"/> and <see cref="BaseModelRevision"/> so its decisions name what ran (slice 1b).
    /// </summary>
    public string? Model { get; init; }

    public string? ModelRevision { get; init; }

    /// <summary>kev-local-quality: the calibration revision node zero's config named.</summary>
    public string? CalibrationRevision { get; init; }

    /// <summary>kev-local-quality: the base model's revision (a lower-case 40-hex commit SHA).</summary>
    public string? BaseModelRevision { get; init; }

    /// <summary>kev-local-quality: the owner's command that starts the sidecar, and its <c>KEV_MERGE</c>/<c>KEV_DTYPE</c>.</summary>
    public string? LaunchCommand { get; init; }

    public bool MergeLora { get; init; }

    public string? Dtype { get; init; }

    /// <summary>
    /// Leaf Node keeps it up: started when the agent starts and paired, and again after it exits on its own (2 s,
    /// doubling to 5 min while it keeps failing). A stop by the owner or the server holds it down until the next start
    /// or agent start, as node zero's RedCompute started its backends again at each start (slice 1b).
    /// </summary>
    public bool KeepRunning { get; init; }

    /// <summary><c>node-zero</c> when it was carried from this machine's own RedCompute at a transfer of ownership.</summary>
    public string? Origin { get; init; }

    /// <summary>
    /// ComfyUI runs the node types installed in it, whatever a graph asks; the owner accepted that with
    /// <c>--accept-graphs-run-installed-nodes</c> (design 2.5). A ComfyUI without it is never registered.
    /// </summary>
    public bool AcceptedGraphsRunInstalledNodes { get; init; }

    /// <summary>True only for a session runtime configured by the owner through runtime provision.</summary>
    public bool ProvisionedSessionWorker { get; init; }

    /// <summary>
    /// A provisioned worker that takes over the sessions this machine ran as node zero (its config names that
    /// RedCompute's data root, transfer slice 1b): it lists <c>ai-session.resume-carried.v1</c>.
    /// </summary>
    public bool ResumesCarriedSessions { get; init; }

    /// <summary>
    /// A provisioned session worker Leaf Node runs itself (slice 1b): this machine's RedCompute executable, started with
    /// the worker's data root and kept up while paired (<see cref="KeepRunning"/>). It stays an attached runtime for the
    /// server, which never starts or stops it; the owner can. Null: the owner runs the worker.
    /// </summary>
    public string? Executable { get; init; }

    /// <summary>A session worker Leaf Node starts and keeps up (<see cref="Executable"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NodeRunsWorker => ProvisionedSessionWorker && Executable is not null;

    public DateTimeOffset AddedAt { get; init; }

    public string DisplayLabel => string.IsNullOrWhiteSpace(Label) ? Id : Label!;

    /// <summary>Null when the registration is usable, else why not.</summary>
    public string? Validate()
    {
        if (!ForwardOpen.IsRuntimeId(Id)) return $"A runtime id is 1-{ForwardOpen.MaxRuntimeLength} of a-z, 0-9, '.', '_', '@' or '-', starting with a letter or digit.";
        if (!RuntimeKinds.All.Contains(Kind)) return $"Unknown runtime kind '{Kind}' (this Leaf Node knows: {string.Join(", ", RuntimeKinds.All)}).";
        if (Port is < 1 or > 65535) return "The port is 1-65535.";
        if (Kind == SessionRuntimeProtocol.Kind && Managed != HostRuntimeManagement.Attach)
            return $"A {Kind} runtime must be attached to an owner-run loopback service.";
        if (Kind == BuildRuntimeProtocol.Kind && Managed != HostRuntimeManagement.Attach)
            return $"A {Kind} runtime runs inside Leaf Node: provision it with leaf-node runtime provision build.v1.";
        if (Managed == HostRuntimeManagement.Spawn && Kind is RuntimeKinds.TtsLocal or RuntimeKinds.SttLocal && string.IsNullOrWhiteSpace(ServerPath))
            return $"A {Kind} that Leaf Node starts needs --path (the folder with server.py); use --attach for one you run yourself.";
        if (Managed == HostRuntimeManagement.Spawn && Kind == RuntimeKinds.Kev && string.IsNullOrWhiteSpace(LaunchCommand))
            return "A Kev that Leaf Node starts needs --launch-command; use --attach for one you run yourself.";
        if (Executable is not null && (!ProvisionedSessionWorker || !Path.IsPathFullyQualified(Executable)))
            return "Only a provisioned session worker names the executable Leaf Node runs, as an absolute path.";
        if (KeepRunning && Managed != HostRuntimeManagement.Spawn && !NodeRunsWorker)
            return "Only a runtime Leaf Node starts can be kept running.";
        if (Kind == RuntimeKinds.ComfyUi && !AcceptedGraphsRunInstalledNodes)
            return "A ComfyUI runs whatever node types are installed in it, including ones that run code. "
                   + "Add it with --accept-graphs-run-installed-nodes to say you accept that.";
        if (Managed == HostRuntimeManagement.Spawn && Kind == RuntimeKinds.ComfyUi && string.IsNullOrWhiteSpace(ServerPath))
            return "A ComfyUI that Leaf Node starts needs --server-path (the folder with main.py); use --attach for one you run yourself.";
        if (Label is { Length: > 80 }) return "A label is at most 80 characters.";
        if (Kind == RuntimeKinds.Kev)
        {
            if (ModelRevision is not null && !RuntimeKinds.IsCommitSha(ModelRevision))
                return "Kev's --revision is a lower-case 40-character commit SHA.";
            if (BaseModelRevision is not null && !RuntimeKinds.IsCommitSha(BaseModelRevision))
                return "Kev's --base-revision is a lower-case 40-character commit SHA.";
            if (Model is { Length: > 200 } || CalibrationRevision is { Length: > 200 }
                || (Model + CalibrationRevision).Any(char.IsControl))
                return "Kev's model and calibration are at most 200 characters, with no control characters.";
        }
        return null;
    }
}

/// <summary>
/// <c>runtimes.json</c>: the owner's registrations, written atomically through the node's host. The CLI writes it while the
/// agent may read it: a read that meets the replace in flight (or a scanner) is waited out (<see cref="TransientFileLocks"/>).
/// </summary>
public sealed class RuntimeRegistry(IExecutionHost host, NodePaths paths)
{
    private readonly object _gate = new();

    private sealed record File(List<RuntimeRegistration> Runtimes);

    public IReadOnlyList<RuntimeRegistration> Load()
    {
        lock (_gate)
        {
            var file = host.Path(paths.RuntimesFile);
            if (!host.Files.FileExists(file)) return [];
            try
            {
                var text = TransientFileLocks.Retry(() => host.Files.ReadAllText(file), TransientFileLocks.SmallFile);
                var runtimes = JsonSerializer.Deserialize<File>(text, NodeStateStore.Json)?.Runtimes ?? [];
                return runtimes.Where(r => r.Validate() is null).ToList();
            }
            catch (JsonException error)
            {
                throw new NodeCommandException("bad_runtimes", $"{paths.RuntimesFile} is not readable ({error.Message}).",
                    NodeExitCodes.Configuration, error);
            }
        }
    }

    public void Save(IEnumerable<RuntimeRegistration> runtimes)
    {
        lock (_gate)
        {
            host.Files.CreateDirectory(host.Path(paths.Data));
            host.Files.ReplaceAtomically(host.Path(paths.RuntimesFile),
                JsonSerializer.Serialize(new File(runtimes.OrderBy(r => r.Id, StringComparer.Ordinal).ToList()), NodeStateStore.Json));
        }
    }

    public RuntimeRegistration Add(RuntimeRegistration runtime)
    {
        if (runtime.Validate() is { } error) throw new NodeCommandException("bad_runtime", error, NodeExitCodes.Usage);
        lock (_gate)
        {
            var all = Load().ToList();
            if (all.Any(r => r.Id == runtime.Id))
                throw new NodeCommandException("runtime_exists", $"A runtime '{runtime.Id}' is already registered. Remove it first.");
            if (all.Any(r => r.Port == runtime.Port))
                throw new NodeCommandException("port_taken", $"Runtime '{all.First(r => r.Port == runtime.Port).Id}' already uses port {runtime.Port}.");
            all.Add(runtime);
            Save(all);
            return runtime;
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var all = Load().ToList();
            if (all.RemoveAll(r => r.Id == id) == 0) return false;
            Save(all);
            return true;
        }
    }

    /// <summary>Replaces the registration of the same id (its port may not be another runtime's).</summary>
    public RuntimeRegistration Replace(RuntimeRegistration runtime)
    {
        if (runtime.Validate() is { } error) throw new NodeCommandException("bad_runtime", error, NodeExitCodes.Usage);
        lock (_gate)
        {
            var all = Load().ToList();
            var index = all.FindIndex(r => r.Id == runtime.Id);
            if (index < 0) throw new NodeCommandException("runtime_unknown", $"No runtime '{runtime.Id}' is registered here.");
            if (all.Any(r => r.Id != runtime.Id && r.Port == runtime.Port))
                throw new NodeCommandException("port_taken", $"Runtime '{all.First(r => r.Id != runtime.Id && r.Port == runtime.Port).Id}' already uses port {runtime.Port}.");
            all[index] = runtime;
            Save(all);
            return runtime;
        }
    }

    public RuntimeRegistration SetEnabled(string id, bool enabled)
    {
        lock (_gate)
        {
            var all = Load().ToList();
            var index = all.FindIndex(r => r.Id == id);
            if (index < 0) throw new NodeCommandException("runtime_unknown", $"No runtime '{id}' is registered here.");
            all[index] = all[index] with { Enabled = enabled };
            Save(all);
            return all[index];
        }
    }
}
