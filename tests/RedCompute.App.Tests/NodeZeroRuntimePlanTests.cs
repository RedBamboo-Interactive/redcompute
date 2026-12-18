using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.App.Services.Nodes;
using RedCompute.Core.Configuration;
using RedCompute.Node;
using RedCompute.Node.Runtimes;
using RedCompute.PluginSdk.Hosting;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// Transfer ownership, slice 1b: what node zero runs, as the runtime registrations its own leaf-node keeps serving after
/// the fence. Each capability's active provider: a backend RedCompute launches becomes a runtime the node starts and keeps
/// up with node zero's launch settings; one it only reaches becomes an attached runtime on the same port. Each entry is a
/// registration the node accepts as it is.
/// </summary>
public sealed class NodeZeroRuntimePlanTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static RedComputeConfig Config() => new()
    {
        Capabilities = new()
        {
            ["tts"] = new CapabilityConfig
            {
                ActiveProvider = "local-wsl",
                Providers = new()
                {
                    ["local-wsl"] = new ProviderConfig
                    {
                        Type = "TtsLocal", WslDistro = "Ubuntu-24.04", ServerPath = @"T:\Projects\Qwen3-TTS", VenvPath = "/home/me/.venvs/tts",
                        BackendPort = 8765, Model = "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice",
                        Extra = new() { ["AcceleratorId"] = Json("\"cuda:1\"") },
                    },
                },
            },
            ["stt"] = new CapabilityConfig
            {
                ActiveProvider = "local-wsl",
                Providers = new()
                {
                    ["local-wsl"] = new ProviderConfig { Type = "SttLocal", BackendPort = 8766, ServerPath = null, Model = "large-v3" },
                    ["local-wsl-turbo"] = new ProviderConfig { Type = "SttLocal", BackendPort = 8767, ServerPath = @"C:\RedCompute\backends\stt-local" },
                },
            },
            ["decision"] = new CapabilityConfig
            {
                ActiveProvider = "kev-local-quality",
                Providers = new()
                {
                    ["kev-local-quality"] = new ProviderConfig
                    {
                        Type = "KevLocalQuality", Endpoint = "http://127.0.0.1:8008", WslDistro = "Ubuntu-24.04", LaunchCommand = "kev serve --port 8008",
                        Extra = new() { ["MergeLora"] = Json("true"), ["Dtype"] = Json("\"bfloat16\"") },
                    },
                },
            },
            ["llm"] = new CapabilityConfig
            {
                ActiveProvider = "cloud",
                Providers = new() { ["cloud"] = new ProviderConfig { Type = "OpenAI", Endpoint = "https://api.example.test" } },
            },
        },
    };

    [Fact]
    public void The_active_local_backends_become_the_nodes_runtimes()
    {
        var plan = NodeZeroRuntimePlan.Build(Config());
        var runtimes = plan.Select(node => node.Deserialize<RuntimeRegistration>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!).ToList();
        Assert.All(runtimes, runtime => Assert.Null(runtime.Validate()));
        Assert.Equal(["kev-local-quality", "stt-local", "tts-local"], runtimes.Select(r => r.Id));

        var tts = runtimes.Single(r => r.Kind == "tts-local");
        Assert.Equal((HostRuntimeManagement.Spawn, true, 8765, "cuda:1"), (tts.Managed, tts.KeepRunning, tts.Port, tts.Accelerator));
        Assert.Equal((@"T:\Projects\Qwen3-TTS", "Ubuntu-24.04", "/home/me/.venvs/tts", "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice"),
            (tts.ServerPath, tts.WslDistro, tts.VenvPath, tts.Model));

        // The active STT provider launches nothing of RedCompute's (no server folder): attached on its port, never started.
        var stt = runtimes.Single(r => r.Kind == "stt-local");
        Assert.Equal((HostRuntimeManagement.Attach, false, 8766), (stt.Managed, stt.KeepRunning, stt.Port));
        Assert.Null(stt.ServerPath);

        var kev = runtimes.Single(r => r.Kind == "kev-local-quality");
        Assert.Equal((HostRuntimeManagement.Spawn, true, 8008), (kev.Managed, kev.KeepRunning, kev.Port));
        Assert.Equal(("kev serve --port 8008", true, "bfloat16"), (kev.LaunchCommand, kev.MergeLora, kev.Dtype));
    }

    [Fact]
    public void ComfyUI_keeps_its_folders_and_database_and_TTS_its_voices()
    {
        var config = Config();
        config.Capabilities["image-gen"] = new CapabilityConfig
        {
            ActiveProvider = "comfyui",
            Providers = new()
            {
                ["comfyui"] = new ProviderConfig
                {
                    Type = "ComfyUI", ServerPath = "T:/ComfyUI", WslDistro = "Ubuntu", BackendPort = 8188,
                    Extra = new()
                    {
                        ["OutputDirectory"] = Json("\"T:/Comfy/output\""), ["UserDirectory"] = Json("\"T:/Comfy/user\""),
                        ["ServerArgs"] = Json("\"--lowvram\""),
                    },
                },
            },
        };
        // music-gen on the same ComfyUI: one runtime.
        config.Capabilities["music-gen"] = new CapabilityConfig
        {
            ActiveProvider = "comfyui",
            Providers = new() { ["comfyui"] = new ProviderConfig { Type = "ComfyUI", ServerPath = "T:/ComfyUI", BackendPort = 8188 } },
        };
        config.Capabilities["tts"].Providers["local-wsl"].VoicesBasePath = "T:/Voices";
        var runtimes = NodeZeroRuntimePlan.Build(config)
            .Select(node => node.Deserialize<RuntimeRegistration>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!).ToList();
        Assert.All(runtimes, runtime => Assert.Null(runtime.Validate()));
        var comfy = Assert.Single(runtimes, r => r.Kind == "comfyui");
        Assert.Equal((HostRuntimeManagement.Spawn, true, 8188, "T:/ComfyUI"), (comfy.Managed, comfy.KeepRunning, comfy.Port, comfy.ServerPath));
        Assert.Equal(("T:/Comfy/output", "T:/Comfy/user", "--lowvram"), (comfy.OutputDirectory, comfy.UserDirectory, comfy.ServerArgs));
        Assert.Null(comfy.InputDirectory); // unset on node zero: ComfyUI's own, as before
        Assert.Equal("T:/Voices", runtimes.Single(r => r.Kind == "tts-local").VoicesDirectory);
    }

    [Fact]
    public void Kev_carries_the_model_and_pinned_revisions_it_serves()
    {
        var config = Config();
        var kevConfig = config.Capabilities["decision"].Providers["kev-local-quality"];
        kevConfig.Model = "kev-latest";
        kevConfig.ModelRevision = "2629c06a5aeb0feb3b9783bafed17ed8f39ecf5c";
        kevConfig.CalibrationRevision = "calibration-7";
        kevConfig.Extra!["BaseModelRevision"] = Json("\"68c46c4b3498877f3ef123c856ecfde50c39f404\"");
        var kev = Kev(config);
        Assert.Null(kev.Validate());
        Assert.Equal(("kev-latest", "2629c06a5aeb0feb3b9783bafed17ed8f39ecf5c", "calibration-7", "68c46c4b3498877f3ef123c856ecfde50c39f404"),
            (kev.Model, kev.ModelRevision, kev.CalibrationRevision, kev.BaseModelRevision));

        // Attached on node zero: still what it serves. A revision that is not a pinned commit is left out (Kev refuses it),
        // and the rest is still carried.
        kevConfig.LaunchCommand = null;
        kevConfig.ModelRevision = "main";
        kev = Kev(config);
        Assert.Null(kev.Validate());
        Assert.Equal((HostRuntimeManagement.Attach, null, "68c46c4b3498877f3ef123c856ecfde50c39f404"), (kev.Managed, kev.ModelRevision, kev.BaseModelRevision));
    }

    private static RuntimeRegistration Kev(RedComputeConfig config)
        => NodeZeroRuntimePlan.Build(config).Select(node => node.Deserialize<RuntimeRegistration>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .Single(r => r.Kind == "kev-local-quality");

    [Fact]
    public void The_session_providers_go_with_the_data_root_and_RedComputes_own_executable_only()
    {
        var config = new RedComputeConfig
        {
            Capabilities = new()
            {
                ["ai-session"] = new CapabilityConfig
                {
                    ActiveProvider = "codex-main",
                    Providers = new()
                    {
                        ["claude"] = new ProviderConfig { Type = "ClaudeCode" },
                        ["codex-main"] = new ProviderConfig { Type = "Codex" },
                        ["codex-work"] = new ProviderConfig { Type = "Codex" },
                        ["open"] = new ProviderConfig { Type = "OpenCode" },
                    },
                },
            },
        };
        var sessions = NodeZeroRuntimePlan.Sessions(config, @"C:\Users\me\AppData\Local\RedCompute", @"C:\Program Files\RedCompute\RedCompute.exe")!;
        Assert.Equal(["codex", "claude-code"], sessions["providers"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(@"C:\Users\me\AppData\Local\RedCompute", sessions["dataRoot"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\RedCompute\RedCompute.exe", sessions["executable"]!.GetValue<string>());
        // Under `dotnet RedCompute.dll` the owner runs the worker; no session provider carries nothing.
        Assert.Null(NodeZeroRuntimePlan.Sessions(config, "/data", "/usr/bin/dotnet")!["executable"]);
        Assert.Null(NodeZeroRuntimePlan.Sessions(new RedComputeConfig(), "/data", null));
        config.Capabilities["ai-session"].Providers = new() { ["open"] = new ProviderConfig { Type = "OpenCode" } };
        Assert.Null(NodeZeroRuntimePlan.Sessions(config, "/data", null));
    }

    [Fact]
    public void A_backend_on_another_machine_or_without_a_port_is_not_carried()
    {
        var config = Config();
        config.Capabilities["decision"].Providers["kev-local-quality"].Endpoint = "http://192.168.1.20:8008";
        config.Capabilities["tts"].Providers["local-wsl"].BackendPort = null;
        var kinds = NodeZeroRuntimePlan.Build(config).Select(n => n!["kind"]!.GetValue<string>());
        Assert.Equal(["stt-local"], kinds);
        Assert.Empty(NodeZeroRuntimePlan.Build(new RedComputeConfig()));
    }
}
