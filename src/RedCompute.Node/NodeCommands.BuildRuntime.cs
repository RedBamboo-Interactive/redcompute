using System.Security.Cryptography;
using System.Text.Json;
using RedCompute.Node.Build;
using RedCompute.Node.Runtimes;
using RedCompute.NodeLink;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Node;

public sealed partial class NodeCommands
{
    /// <summary>
    /// <c>leaf-node runtime provision build.v1 --recipes &lt;manifest&gt; --repo &lt;name&gt;=&lt;absolute path&gt; … [--settings &lt;file&gt;]
    /// [--id build] [--port 18830]</c>: only the owner, on this machine, and only over a pinned encrypted link. The node
    /// parses the manifest (<c>node-recipes.v1</c>), checks that every recipe's repository and script exist, prints the
    /// recipes, records the manifest's SHA-256 with the repositories and the node-side settings, and registers the
    /// runtime. From then on the runtime refuses runs the moment the manifest file differs from that SHA-256, until the
    /// owner provisions it again. The server never sees a path or an argument.
    /// </summary>
    private async Task<int> ProvisionBuildRuntimeAsync(string[] args, IReadOnlyDictionary<string, string?> options,
        RuntimeRegistry registry, CancellationToken ct)
    {
        const string usage = "Use leaf-node runtime provision build.v1 --recipes <manifest file> --repo <name>=<absolute path> [--repo …] [--settings <file>] [--id <id>] [--port <virtual port>].";
        if (options.Keys.Any(key => key is not ("recipes" or "repo" or "settings" or "id" or "port")))
            throw new NodeCommandException("usage", usage, NodeExitCodes.Usage);
        if (env.StateStore.Load().Pairing?.LinkPin is null)
            throw new NodeCommandException("not_pinned", "Pair this Leaf Node with an encrypted link before provisioning its build runtime.");

        var runtimeId = options.GetValueOrDefault("id") ?? BuildRuntimeProtocol.DefaultRuntimeId;
        if (!RedCompute.NodeLink.Forward.ForwardOpen.IsRuntimeId(runtimeId)) throw new NodeCommandException("usage", "Choose a valid runtime id.", NodeExitCodes.Usage);
        var port = BuildRuntimeProtocol.DefaultVirtualPort;
        if (options.ContainsKey("port") && (!int.TryParse(options["port"], out port) || port is < 1024 or > 65535))
            throw new NodeCommandException("usage", "--port is a virtual port from 1024 to 65535 (nothing listens on it).", NodeExitCodes.Usage);

        var manifestPath = options.GetValueOrDefault("recipes");
        if (manifestPath is null || !Path.IsPathFullyQualified(manifestPath) || !File.Exists(manifestPath))
            throw new NodeCommandException("usage", "--recipes must name an existing manifest file by its absolute path. " + usage, NodeExitCodes.Usage);
        byte[] manifestBytes;
        try
        {
            manifestBytes = File.ReadAllBytes(manifestPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new NodeCommandException("manifest_unreadable", "The manifest cannot be read: " + error.Message, NodeExitCodes.Usage);
        }
        var manifest = RecipeManifest.Parse(manifestBytes, out var problem)
                       ?? throw new NodeCommandException("manifest_invalid", problem ?? "The manifest is invalid.", NodeExitCodes.Usage);

        var repos = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var spec in RepeatedOption(args, "repo"))
        {
            var split = spec.IndexOf('=');
            var name = split > 0 ? spec[..split] : null;
            var path = split > 0 ? spec[(split + 1)..] : null;
            if (!BuildRuntimeProtocol.IsRepoName(name) || path is null || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)
                || !(Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git"))))
                throw new NodeCommandException("usage", $"--repo takes <name>=<absolute path of a git checkout>; '{spec}' is not one.", NodeExitCodes.Usage);
            if (!repos.TryAdd(name!, Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)))
                throw new NodeCommandException("usage", $"Repository '{name}' is given twice.", NodeExitCodes.Usage);
        }
        foreach (var recipe in manifest.Recipes.Values)
        {
            if (!repos.TryGetValue(recipe.Repo, out var repoPath))
                throw new NodeCommandException("repo_missing", $"Recipe '{recipe.Name}' names repository '{recipe.Repo}': add --repo {recipe.Repo}=<path>.", NodeExitCodes.Usage);
            try
            {
                BuildRuntimeHost.ResolveScript(repoPath, recipe.Script);
            }
            catch (BuildRuntimeException)
            {
                throw new NodeCommandException("recipe_script_missing", $"Recipe '{recipe.Name}': {recipe.Script} is not a file in {repoPath}.", NodeExitCodes.Usage);
            }
        }

        BuildSettings settings = new(null, null);
        if (options.ContainsKey("settings"))
        {
            var settingsPath = options["settings"];
            if (settingsPath is null || !Path.IsPathFullyQualified(settingsPath) || !File.Exists(settingsPath))
                throw new NodeCommandException("usage", "--settings must name an existing JSON file by its absolute path.", NodeExitCodes.Usage);
            try
            {
                settings = JsonSerializer.Deserialize<BuildSettings>(File.ReadAllText(settingsPath),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                    ?? settings;
            }
            catch (Exception error) when (error is JsonException or IOException)
            {
                throw new NodeCommandException("settings_invalid", "The settings file is not valid: " + error.Message, NodeExitCodes.Usage);
            }
            if (settings.Validate() is { } why) throw new NodeCommandException("settings_invalid", why, NodeExitCodes.Usage);
        }

        var provisioning = new BuildProvisioning
        {
            RuntimeId = runtimeId,
            ManifestPath = Path.GetFullPath(manifestPath),
            ManifestSha256 = Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),
            Repos = repos,
            BuildRoot = Path.GetFullPath(settings.BuildRoot ?? BuildProvisioningStore.DefaultBuildRoot(env.Paths)),
            Environment = settings.Environment ?? [],
            ProvisionedAt = env.Time.GetUtcNow(),
        };
        try
        {
            Directory.CreateDirectory(provisioning.BuildRoot);
            BuildProvisioningStore.Save(env.Paths, provisioning);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new NodeCommandException("build_provisioning_failed", "The node could not save its build runtime configuration: " + error.Message,
                NodeExitCodes.Configuration, error);
        }

        var registered = registry.Load().FirstOrDefault(candidate => candidate.Id == runtimeId);
        if (registered is not null && registered.Kind != BuildRuntimeProtocol.Kind)
            throw new NodeCommandException("runtime_exists", "That runtime id is already registered for another kind.");
        var registration = new RuntimeRegistration
        {
            Id = runtimeId, Kind = BuildRuntimeProtocol.Kind, Managed = HostRuntimeManagement.Attach, Port = port,
            Label = "Build recipes", AddedAt = registered?.AddedAt ?? env.Time.GetUtcNow(), Enabled = registered?.Enabled ?? true,
        };
        if (registered is null) registry.Add(registration);
        else if (registered != registration) registry.Replace(registration);

        env.Audit.Record("local", "runtime-provision", runtimeId,
            $"build.v1 manifest {provisioning.ManifestSha256}; recipes {string.Join(",", manifest.Recipes.Keys)}; repos {string.Join(",", repos.Keys)}");
        output.WriteLine($"Build runtime '{runtimeId}' provisioned. Manifest SHA-256 {provisioning.ManifestSha256}.");
        output.WriteLine("The server may start only these recipes, at a clean commit of their repository that is on origin/main:");
        foreach (var recipe in manifest.Recipes.Values)
        {
            output.WriteLine($"  {recipe.Name}  ({recipe.Repo}: {recipe.Script}, up to {recipe.TimeoutMinutes} min)");
            foreach (var parameter in recipe.Parameters)
                output.WriteLine($"      {parameter.Name}: {parameter.Type}{(parameter.Required ? " (required)" : "")} -> {parameter.Argument}");
        }
        output.WriteLine($"Builds run here, as you, in {provisioning.BuildRoot}. If the manifest file changes, runs are refused until you provision it again.");
        await NotifyAgentAsync(ct);
        return NodeExitCodes.Ok;
    }

    /// <summary>Every value of <c>--name value</c> or <c>--name=value</c> in <paramref name="args"/>, in order.</summary>
    internal static IReadOnlyList<string> RepeatedOption(string[] args, string name)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--" + name && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) values.Add(args[++i]);
            else if (args[i].StartsWith("--" + name + "=", StringComparison.Ordinal)) values.Add(args[i][(name.Length + 3)..]);
        }
        return values;
    }
}
