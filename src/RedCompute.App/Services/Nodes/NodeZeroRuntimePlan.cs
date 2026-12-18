using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Core.Configuration;

namespace RedCompute.App.Services.Nodes;

/// <summary>
/// Transfer ownership, slice 1b: what this machine runs as node zero, as the runtime registrations its own leaf-node keeps
/// serving to the new server after the fence (contract in <c>docs/leaf-transfer-node-link.md</c>, section 10.1). Read from
/// the effective config (config.json with the defaults and the kernel's provider entities applied), for each capability's
/// active provider, which is what RedCompute starts at each start. A backend RedCompute launches becomes a runtime the
/// node starts and keeps up with the same launch (the shared recipe); one it only reached becomes an attached runtime on
/// the same port. Nothing here leaves the machine: the plan goes to the same user's leaf-node over its control channel.
/// </summary>
public static class NodeZeroRuntimePlan
{
    /// <summary>The provider types a node can carry, and the runtime kind each becomes.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Kinds = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["TtsLocal"] = "tts-local",
        ["SttLocal"] = "stt-local",
        ["KevLocalQuality"] = "kev-local-quality",
        ["ComfyUI"] = "comfyui",
    };

    /// <summary>The registrations, in <c>runtimes.json</c>'s shape (camelCase; <c>managed</c> 0 = spawn, 1 = attach).</summary>
    public static JsonArray Build(RedComputeConfig config)
    {
        var plan = new List<JsonObject>();
        foreach (var (slug, capability) in config.Capabilities.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (capability.ActiveProvider is not { } active || !capability.Providers.TryGetValue(active, out var provider)) continue;
            if (!Kinds.TryGetValue(provider.Type, out var kind)) continue;
            if (For(kind, provider) is not { } runtime) continue;
            var port = runtime["port"]!.GetValue<int>();
            if (plan.Any(other => other["port"]!.GetValue<int>() == port)) continue;
            var id = plan.Any(other => other["kind"]!.GetValue<string>() == kind) ? $"{kind}-{port}" : kind;
            runtime["id"] = id;
            runtime["label"] = provider.DisplayName ?? $"{slug} ({active})";
            plan.Add(runtime);
        }
        return new JsonArray(plan.Select(runtime => (JsonNode)runtime).ToArray());
    }

    /// <summary>The session providers a node's worker runs, by this RedCompute's provider type.</summary>
    private static readonly IReadOnlyDictionary<string, string> SessionProviders = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ClaudeCode"] = "claude-code",
        ["Codex"] = "codex",
    };

    /// <summary>
    /// The sessions this machine ran, for the session worker its leaf-node provisions at the adoption (section 10.4):
    /// this RedCompute's data root (the worker reads the old sessions from it), its executable (the worker is this
    /// RedCompute on its own data root; Leaf Node runs it) and the providers, the active one first. Null when no Claude
    /// Code or Codex provider is configured.
    /// </summary>
    public static JsonObject? Sessions(RedComputeConfig config, string dataRoot, string? executable)
    {
        if (!config.Capabilities.TryGetValue("ai-session", out var capability)) return null;
        var providers = capability.Providers
            .Where(pair => SessionProviders.ContainsKey(pair.Value.Type))
            .OrderByDescending(pair => pair.Key == capability.ActiveProvider)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => SessionProviders[pair.Value.Type])
            .Distinct()
            .ToList();
        if (providers.Count == 0) return null;
        return new JsonObject
        {
            ["dataRoot"] = dataRoot,
            // Only RedCompute's own host: under `dotnet RedCompute.dll` the process is dotnet, and the owner runs the worker.
            ["executable"] = executable is not null && System.IO.Path.GetFileNameWithoutExtension(executable)
                .Equals("RedCompute", StringComparison.OrdinalIgnoreCase) ? executable : null,
            ["providers"] = new JsonArray(providers.Select(name => (JsonNode)JsonValue.Create(name)!).ToArray()),
        };
    }

    private static JsonObject? For(string kind, ProviderConfig provider)
    {
        var accelerator = Extra(provider, "AcceleratorId") ?? "cuda:0";
        if (kind == "kev-local-quality")
        {
            if (!Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback || endpoint.Scheme != "http")
                return null;
            var spawn = !string.IsNullOrWhiteSpace(provider.LaunchCommand);
            var kev = spawn
                ? new JsonObject
                {
                    ["wslDistro"] = Blank(provider.WslDistro),
                    ["launchCommand"] = provider.LaunchCommand,
                    ["mergeLora"] = bool.TryParse(Extra(provider, "MergeLora"), out var merge) && merge,
                    ["dtype"] = Extra(provider, "Dtype"),
                }
                : new JsonObject();
            // What this Kev serves, which its decisions record: the node reports it and the new server uses it over its
            // own config (section 10.3). A revision that is not a pinned commit is left out, as Kev refuses it.
            kev["model"] = Short(provider.Model);
            kev["modelRevision"] = Sha(provider.ModelRevision);
            kev["calibrationRevision"] = Short(provider.CalibrationRevision);
            kev["baseModelRevision"] = Sha(Extra(provider, "BaseModelRevision"));
            return Registration(kind, endpoint.Port, spawn, accelerator, kev);
        }
        if (kind == "comfyui")
        {
            // Its outputs, uploads, workflows and job history stay where node zero kept them: the same folders and database.
            var server = !string.IsNullOrWhiteSpace(provider.ServerPath);
            return Registration(kind, provider.BackendPort ?? 8188, server, accelerator, server
                ? new JsonObject
                {
                    ["wslDistro"] = Blank(provider.WslDistro),
                    ["serverPath"] = provider.ServerPath,
                    ["venvPath"] = Blank(provider.VenvPath),
                    ["serverArgs"] = Blank(Extra(provider, "ServerArgs")),
                    ["modelsDirectory"] = Blank(Extra(provider, "ModelsDirectory")),
                    ["outputDirectory"] = Blank(Extra(provider, "OutputDirectory")),
                    ["inputDirectory"] = Blank(Extra(provider, "InputDirectory")),
                    ["tempDirectory"] = Blank(Extra(provider, "TempDirectory")),
                    ["userDirectory"] = Blank(Extra(provider, "UserDirectory")),
                    ["databaseUrl"] = Blank(Extra(provider, "DatabaseUrl")),
                    ["acceptedGraphsRunInstalledNodes"] = true,
                }
                : new JsonObject { ["acceptedGraphsRunInstalledNodes"] = true });
        }
        if (provider.BackendPort is not { } backendPort) return null;
        var launched = !string.IsNullOrWhiteSpace(provider.ServerPath);
        var settings = launched
            ? new JsonObject
            {
                ["wslDistro"] = Blank(provider.WslDistro),
                ["serverPath"] = provider.ServerPath,
                ["venvPath"] = Blank(provider.VenvPath),
                ["model"] = Blank(provider.Model),
                ["modelRevision"] = Blank(provider.ModelRevision),
            }
            : new JsonObject();
        if (kind == "tts-local")
        {
            // The custom voices stay in node zero's folder; the node loads them by name, and its own model for the rest.
            settings["voicesDirectory"] = Blank(provider.VoicesBasePath);
            settings["model"] = Blank(provider.Model);
        }
        return Registration(kind, backendPort, launched, accelerator, settings);
    }

    private static JsonObject Registration(string kind, int port, bool spawn, string accelerator, JsonObject launch)
    {
        var runtime = new JsonObject
        {
            ["kind"] = kind,
            ["managed"] = spawn ? 0 : 1,
            ["port"] = port,
            ["accelerator"] = accelerator,
            ["keepRunning"] = spawn,
        };
        foreach (var (name, value) in launch.ToList())
        {
            launch.Remove(name);
            if (value is not null) runtime[name] = value;
        }
        return runtime;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? Short(string? value)
        => Blank(value?.Trim()) is { Length: <= 200 } text && !text.Any(char.IsControl) ? text : null;

    private static string? Sha(string? value) => value?.Trim() is { } text && RemoteRuntimeReport.IsCommitSha(text) ? text : null;

    internal static string? Extra(ProviderConfig provider, string key)
    {
        if (provider.Extra is null || !provider.Extra.TryGetValue(key, out var value) || value is null) return null;
        if (value is JsonElement json)
            return json.ValueKind switch
            {
                JsonValueKind.String => json.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => json.GetRawText(),
                _ => null,
            };
        return value is bool flag ? (flag ? "true" : "false") : value.ToString();
    }
}
