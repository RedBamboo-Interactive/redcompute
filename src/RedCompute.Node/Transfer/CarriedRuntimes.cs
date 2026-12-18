using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Node.Pairing;
using RedCompute.Node.Runtimes;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node.Transfer;

/// <summary>
/// Transfer ownership, slice 1b: the runtimes this PC ran as node zero, carried to its leaf-node so it keeps serving them
/// to the new server once it becomes a node of the moved Leaf (contract in <c>docs/leaf-transfer-node-link.md</c>, section
/// 10.1). This machine's own RedCompute hands them over before the fence, over the same-user control channel the owner's
/// CLI uses (<c>local-adoption-runtimes</c>), with the settings its providers launched them with. They wait in
/// <c>&lt;data&gt;/carried-runtimes.json</c>, bound to the pending adoption, and are registered (marked
/// <see cref="Origin"/>) when that adoption pairs; a discard drops them. The server never supplies any of it.
/// </summary>
public static class CarriedRuntimes
{
    public const string Origin = "node-zero";

    /// <summary>At most this many runtimes are carried.</summary>
    public const int MaxRuntimes = 16;

    public sealed record Plan(string ReceiverOrigin, string KeyRef, List<RuntimeRegistration> Runtimes, DateTimeOffset RecordedAt,
        CarriedSessions? Sessions = null);

    /// <summary>
    /// The sessions node zero ran (its Claude Code and Codex providers): its data root, which the session worker takes
    /// them over from (read only), the RedCompute executable Leaf Node runs that worker with, and the providers.
    /// </summary>
    public sealed record CarriedSessions(string DataRoot, string? Executable, List<string> Providers);

    /// <summary>The session worker a carried plan provisions: its runtime id and first ports tried.</summary>
    public const string WorkerId = "sessions";
    public const int WorkerPort = 18820;

    public static string File(NodePaths paths) => Path.Combine(paths.Data, "carried-runtimes.json");

    /// <summary>Where the adoption recorded node zero's data root, for a later <c>runtime provision</c>.</summary>
    public static string NodeZeroFile(NodePaths paths) => Path.Combine(paths.Data, "node-zero.json");

    private sealed record NodeZero(string DataRoot, DateTimeOffset RecordedAt);

    /// <summary>The data root of the RedCompute this machine ran as node zero, recorded at its adoption, or null.</summary>
    public static string? NodeZeroDataRoot(NodeEnvironment env)
    {
        var file = env.Host.Path(NodeZeroFile(env.Paths));
        if (!env.Host.Files.FileExists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize<NodeZero>(env.Host.Files.ReadAllText(file), NodeStateStore.Json)?.DataRoot is { } root
                   && Path.IsPathFullyQualified(root) ? root : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static Plan? Load(NodeEnvironment env)
    {
        var file = env.Host.Path(File(env.Paths));
        if (!env.Host.Files.FileExists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize<Plan>(env.Host.Files.ReadAllText(file), NodeStateStore.Json);
        }
        catch (JsonException error)
        {
            env.Log.Warn($"{File(env.Paths)} is not readable ({error.Message}); no runtime is carried.");
            return null;
        }
    }

    /// <summary>
    /// Records what this PC's RedCompute ran, for the pending adoption by <paramref name="server"/>. Each entry is a runtime
    /// registration in <c>runtimes.json</c>'s shape; it must be valid, with distinct ids and ports. Replaces an earlier plan.
    /// Without <paramref name="server"/>, the pending adoption's own receiving Leaf.
    /// </summary>
    public static IReadOnlyList<RuntimeRegistration> Record(NodeEnvironment env, string? server, JsonArray runtimes,
        JsonObject? sessions = null)
    {
        var state = env.StateStore.Load();
        var origin = server is null ? state.PendingAdoption?.ReceiverOrigin ?? "" : ServerOrigin.Normalize(server);
        if (state.Pairing is not null)
            throw new NodeCommandException("already_paired", "This PC's Leaf Node is already paired; it serves what its owner registered.",
                NodeExitCodes.Refused);
        if (state.PendingAdoption is not { } pending || pending.ReceiverOrigin != origin)
            throw new NodeCommandException("adoption_key_missing", "Prepare the source PC's adoption identity for that Leaf first.",
                NodeExitCodes.Refused);
        if (runtimes.Count > MaxRuntimes)
            throw new NodeCommandException("invalid_request", $"At most {MaxRuntimes} runtimes are carried.", NodeExitCodes.Usage);

        var now = env.Time.GetUtcNow();
        var carried = new List<RuntimeRegistration>();
        foreach (var node in runtimes)
        {
            RuntimeRegistration? parsed;
            try
            {
                parsed = node is JsonObject ? node.Deserialize<RuntimeRegistration>(NodeStateStore.Json) : null;
            }
            catch (JsonException error)
            {
                throw new NodeCommandException("invalid_request", $"A carried runtime is not readable ({error.Message}).", NodeExitCodes.Usage);
            }
            if (parsed is null)
                throw new NodeCommandException("invalid_request", "Each carried runtime is an object.", NodeExitCodes.Usage);
            var runtime = parsed with
            {
                Enabled = true,
                Origin = Origin,
                AddedAt = now,
                // Node zero ran ComfyUI's installed node types for its owner already: carrying it keeps that answer.
                AcceptedGraphsRunInstalledNodes = parsed.Kind == RuntimeKinds.ComfyUi || parsed.AcceptedGraphsRunInstalledNodes,
            };
            if (runtime.Validate() is { } problem)
                throw new NodeCommandException("invalid_request", $"Carried runtime '{runtime.Id}': {problem}", NodeExitCodes.Usage);
            if (carried.Any(other => other.Id == runtime.Id || other.Port == runtime.Port))
                throw new NodeCommandException("invalid_request", $"Carried runtime '{runtime.Id}' repeats an id or a port.", NodeExitCodes.Usage);
            carried.Add(runtime);
        }

        var carriedSessions = sessions is null ? null : Sessions(env, sessions);
        env.Host.Files.CreateDirectory(env.Host.Path(env.Paths.Data));
        env.Host.Files.ReplaceAtomically(env.Host.Path(File(env.Paths)),
            JsonSerializer.Serialize(new Plan(origin, pending.KeyRef, carried, now, carriedSessions), NodeStateStore.Json));
        env.Audit.Record("local", "carried-runtimes", "recorded", string.Join(",", carried.Select(r => r.Id)));
        return carried;
    }

    /// <summary>
    /// <c>sessions {dataRoot, executable?, providers}</c>: an existing absolute data root, an existing absolute
    /// executable (or none: the owner runs the worker), and the session providers (<c>claude-code</c>, <c>codex</c>).
    /// </summary>
    private static CarriedSessions Sessions(NodeEnvironment env, JsonObject sessions)
    {
        string? Text(string name) => sessions[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text : null;
        var root = Text("dataRoot");
        if (root is null || !Path.IsPathFullyQualified(root) || !env.Host.Files.DirectoryExists(env.Host.Path(root)))
            throw new NodeCommandException("invalid_request", "'sessions.dataRoot' must name an existing absolute folder.", NodeExitCodes.Usage);
        var executable = Text("executable");
        if (executable is not null && (!Path.IsPathFullyQualified(executable) || !env.Host.Files.FileExists(env.Host.Path(executable))))
            throw new NodeCommandException("invalid_request", "'sessions.executable' must name an existing absolute file.", NodeExitCodes.Usage);
        var providers = sessions["providers"] is JsonArray list
            ? list.Select(node => node is JsonValue value && value.TryGetValue<string>(out var name) ? name : null).ToList()
            : [];
        if (providers.Count == 0 || providers.Any(name => name is null || !NodeCommands.SessionWorkerProviders.ContainsKey(name))
            || providers.Distinct().Count() != providers.Count)
            throw new NodeCommandException("invalid_request", "'sessions.providers' lists claude-code, codex or both.", NodeExitCodes.Usage);
        return new(root, executable, providers!);
    }

    /// <summary>A discarded adoption carries nothing.</summary>
    public static void Discard(NodeEnvironment env)
    {
        var file = env.Host.Path(File(env.Paths));
        if (!env.Host.Files.FileExists(file)) return;
        env.Host.Files.DeleteFile(file);
        env.Audit.Record("local", "carried-runtimes", "discarded", null);
    }

    /// <summary>
    /// The adoption by <paramref name="adoption"/> paired: registers the runtimes carried for it (an id or a port the owner
    /// registered meanwhile keeps the owner's, and that runtime is skipped) and forgets the plan. Returns how many were added.
    /// </summary>
    internal static int Register(NodeEnvironment env, PendingMoveAdoption adoption)
    {
        var plan = Load(env);
        if (plan is null) return 0;
        if (plan.ReceiverOrigin != adoption.ReceiverOrigin || plan.KeyRef != adoption.KeyRef)
        {
            Discard(env);
            return 0;
        }
        var registry = new RuntimeRegistry(env.Host, env.Paths);
        var added = 0;
        foreach (var runtime in plan.Runtimes)
        {
            try
            {
                registry.Add(runtime);
                added++;
                env.Audit.Record("local", "runtime-add", runtime.Id,
                    $"{runtime.Kind} {(runtime.Managed == HostRuntimeManagement.Attach ? "attach" : "spawn")} port {runtime.Port}; carried from node zero");
            }
            catch (NodeCommandException error)
            {
                env.Log.Warn($"Carried runtime {runtime.Id} was not registered: {error.Message}");
            }
        }
        if (plan.Sessions is { } sessions && ProvisionWorker(env, registry, sessions)) added++;
        Discard(env);
        env.Log.Info($"Registered {added} runtime(s) this PC ran as its Leaf's server.");
        return added;
    }

    /// <summary>
    /// Records node zero's data root and provisions the session worker that takes its sessions over, on the first free
    /// pair of ports from <see cref="WorkerPort"/>; Leaf Node runs it when the plan named the executable. An owner's
    /// runtime of the same id is left as it is.
    /// </summary>
    private static bool ProvisionWorker(NodeEnvironment env, RuntimeRegistry registry, CarriedSessions sessions)
    {
        env.Host.Files.ReplaceAtomically(env.Host.Path(NodeZeroFile(env.Paths)),
            JsonSerializer.Serialize(new NodeZero(sessions.DataRoot, env.Time.GetUtcNow()), NodeStateStore.Json));
        var registered = registry.Load();
        if (registered.Any(runtime => runtime.Id == WorkerId))
        {
            env.Log.Warn($"A runtime '{WorkerId}' is already registered; provision the session worker by hand to take over node zero's sessions.");
            return false;
        }
        var taken = registered.Select(runtime => runtime.Port).ToHashSet();
        int? port = null;
        for (var candidate = WorkerPort; candidate < WorkerPort + 80 && port is null; candidate += 2)
            if (!taken.Contains(candidate) && !taken.Contains(candidate + 1)
                && NodeCommands.PortFree(candidate) && NodeCommands.PortFree(candidate + 1))
                port = candidate;
        if (port is not { } workerPort)
        {
            env.Log.Warn("No free ports for the session worker; provision it by hand to take over node zero's sessions.");
            return false;
        }
        try
        {
            NodeCommands.ProvisionSessionWorker(env, registry,
                new(WorkerId, workerPort, workerPort + 1, sessions.Providers, null, sessions.DataRoot, sessions.Executable));
            env.Audit.Record("local", "runtime-add", WorkerId, $"ai-session.v1 port {workerPort}; carried from node zero");
            return true;
        }
        catch (NodeCommandException error)
        {
            env.Log.Warn($"The session worker was not provisioned: {error.Message}");
            return false;
        }
    }
}
