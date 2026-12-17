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

    private static JsonObject? For(string kind, ProviderConfig provider)
    {
        var accelerator = Extra(provider, "AcceleratorId") ?? "cuda:0";
        if (kind == "kev-local-quality")
        {
            if (!Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback || endpoint.Scheme != "http")
                return null;
            var spawn = !string.IsNullOrWhiteSpace(provider.LaunchCommand);
            return Registration(kind, endpoint.Port, spawn, accelerator, spawn
                ? new JsonObject
                {
                    ["wslDistro"] = Blank(provider.WslDistro),
                    ["launchCommand"] = provider.LaunchCommand,
                    ["mergeLora"] = bool.TryParse(Extra(provider, "MergeLora"), out var merge) && merge,
                    ["dtype"] = Extra(provider, "Dtype"),
                }
                : []);
        }
        if (provider.BackendPort is not { } backendPort) return null;
        var launched = !string.IsNullOrWhiteSpace(provider.ServerPath);
        return Registration(kind, backendPort, launched, accelerator, launched
            ? new JsonObject
            {
                ["wslDistro"] = Blank(provider.WslDistro),
                ["serverPath"] = provider.ServerPath,
                ["venvPath"] = Blank(provider.VenvPath),
                ["model"] = Blank(provider.Model),
                ["modelRevision"] = Blank(provider.ModelRevision),
            }
            : []);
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
