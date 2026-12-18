using System.Diagnostics;
using RedCompute.Core.Providers;
using RedCompute.Node.Runtimes;
using RedCompute.PluginSdk.Hosting;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// Transfer ownership, slice 1b: the speech servers and Kev a former node zero ran, started and kept up by its leaf-node
/// with node zero's launch (the shared recipes): kept up only while paired, started again after an exit with a growing
/// delay, held down by a stop until the next start, the WSL process group stopped as node zero stopped it, and Kev's
/// output never written. The processes are stand-ins; nothing here starts WSL.
/// </summary>
public sealed class KeptRuntimeTests : IAsyncLifetime
{
    private readonly NodeHome _home = new("kept");
    private readonly List<HostSpawnSpec> _helpers = [];
    private int _spawns;
    private Func<HostSpawnSpec> _process = () => Script("", 300, 0);
    private RuntimeManager? _manager;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_manager is not null)
        {
            await _manager.StopAllManagedAsync("test end");
            await _manager.DisposeAsync();
        }
        _home.Dispose();
    }

    private RuntimeManager Manager(params RuntimeRegistration[] runtimes)
    {
        var registry = new RuntimeRegistry(_home.Host, _home.Paths);
        foreach (var runtime in runtimes) registry.Add(runtime);
        var env = _home.Environment(
            runtimeSpec: _ =>
            {
                Interlocked.Increment(ref _spawns);
                return _process();
            },
            runtimeProbe: (_, _) => Task.FromResult(true),
            runtimeHelper: spec =>
            {
                lock (_helpers) _helpers.Add(spec);
                return null;
            });
        _manager = new RuntimeManager(env, env.RuntimeSpec, env.RuntimeProbe);
        _manager.Load();
        return _manager;
    }

    /// <summary>A stand-in that prints <paramref name="line"/>, waits, then exits with <paramref name="code"/>.</summary>
    private static HostSpawnSpec Script(string line, int seconds, int code)
    {
        var echo = line.Length == 0 ? "" : $"[Console]::Out.WriteLine('{line}'); [Console]::Out.Flush(); ";
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe") { ArgumentList = { "-NoProfile", "-Command", $"{echo}Start-Sleep -Milliseconds {seconds * 1000}; exit {code}" } }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", $"{(line.Length == 0 ? "" : $"echo '{line}'; ")}sleep {seconds}; exit {code}" } };
        return new HostSpawnSpec
        {
            FileName = start.FileName, ArgumentList = start.ArgumentList.ToList(), Containment = ContainmentMode.None,
            StandardOutput = StdioMode.Pipe, StandardError = StdioMode.Pipe, OwnerLabel = "test",
        };
    }

    private RuntimeRegistration Speech(string id = "tts", string? wsl = null, bool keep = true) => new()
    {
        Id = id, Kind = RuntimeKinds.TtsLocal, Managed = HostRuntimeManagement.Spawn, Port = RuntimeAgentTests.FreePort(),
        ServerPath = Path.Combine(_home.Root, "qwen3-tts"), WslDistro = wsl, KeepRunning = keep, Accelerator = "cuda:0",
    };

    private async Task UntilAsync(Func<bool> condition, string what, int ms = 30_000)
    {
        await Wait.UntilAsync(() =>
        {
            _manager!.ProbeOnceAsync().GetAwaiter().GetResult();
            return condition();
        }, what, ms);
    }

    [Fact]
    public async Task A_kept_runtime_runs_only_while_paired_and_starts_again_after_it_exits()
    {
        _process = () => Script("", 1, 3);
        var manager = Manager(Speech());
        await manager.ProbeOnceAsync();
        Assert.Equal(0, _spawns); // not paired: nothing is kept up

        await manager.SetKeepUpAsync(true);
        Assert.Equal(1, _spawns);
        Assert.NotNull(manager.Status("tts")!.StartedAt);
        // It exits on its own (code 3): started again after the delay, by the probe loop.
        await UntilAsync(() => _spawns >= 3, "two restarts");
        var audit = string.Concat(Directory.GetFiles(_home.Paths.Audit, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.Contains("kept running: started again after it exited", audit);
    }

    [Fact]
    public async Task A_stop_holds_a_kept_runtime_down_until_a_start_and_a_new_pairing_lifts_kill_all()
    {
        var manager = Manager(Speech());
        await manager.SetKeepUpAsync(true);
        Assert.Equal(1, _spawns);

        await manager.StopAsync("tts", RuntimeRequester.Server);
        for (var i = 0; i < 5; i++)
        {
            await manager.ProbeOnceAsync();
            await Task.Delay(60);
        }
        Assert.Equal(1, _spawns);
        Assert.Equal(BackendStatus.Stopped, manager.Status("tts")!.Status);

        await manager.StartAsync("tts", RuntimeRequester.Server);
        Assert.Equal(2, _spawns);

        // Kill-all (a revoke, an unpair) holds everything; unpaired then paired again is a fresh start.
        await manager.StopAllManagedAsync("kill-all");
        await manager.ProbeOnceAsync();
        Assert.Equal(2, _spawns);
        await manager.SetKeepUpAsync(false);
        await manager.SetKeepUpAsync(true);
        Assert.Equal(3, _spawns);

        // A runtime the owner did not ask to keep running is never started by itself.
        await manager.StopAllManagedAsync("test");
        var plain = new RuntimeRegistry(_home.Host, _home.Paths);
        plain.Add(Speech("stt", keep: false) with { Kind = RuntimeKinds.SttLocal });
        await manager.ReloadAsync();
        await manager.ProbeOnceAsync();
        Assert.Null(manager.Status("stt")!.StartedAt);
    }

    [Fact]
    public async Task In_WSL_the_announced_process_group_is_stopped_at_a_stop_and_after_its_wrapper_died()
    {
        _process = () => Script(RuntimeRecipes.LocalWslProcessMarker + "4242:987654", 300, 0);
        var manager = Manager(Speech(wsl: "Ubuntu-24.04"));
        await manager.SetKeepUpAsync(true);
        await Wait.UntilAsync(() => File.ReadAllText(Path.Combine(_home.Paths.RuntimeState, "tts.json")).Contains("987654"), "the group saved");

        await manager.StopAsync("tts", RuntimeRequester.Owner);
        var stop = Assert.Single(_helpers);
        Assert.Equal("wsl.exe", stop.FileName);
        Assert.Equal(["-d", "Ubuntu-24.04", "--", "bash", "-lc", RuntimeRecipes.WslProcessGroupStopScript(4242, "987654")], stop.ArgumentList);

        // The wrapper dies on its own: its group is stopped before the next start.
        _process = () => Script(RuntimeRecipes.LocalWslProcessMarker + "5151:123", 1, 1);
        await manager.StartAsync("tts", RuntimeRequester.Owner);
        await UntilAsync(() => _spawns >= 3, "the restart");
        lock (_helpers)
            Assert.Contains(_helpers, helper => helper.ArgumentList.Last() == RuntimeRecipes.WslProcessGroupStopScript(5151, "123"));
    }

    [Fact]
    public async Task Kev_output_is_drained_but_never_written()
    {
        _process = () => Script("RAW-DECISION-STATE", 300, 0);
        var manager = Manager(new RuntimeRegistration
        {
            Id = "kev", Kind = RuntimeKinds.Kev, Managed = HostRuntimeManagement.Spawn, Port = RuntimeAgentTests.FreePort(),
            LaunchCommand = "python -m kev.serve", KeepRunning = true,
        }, Speech());
        await manager.SetKeepUpAsync(true);
        await Wait.UntilAsync(() => Shared(_home.Paths.RuntimeLog("tts")).Contains("RAW-DECISION-STATE"), "the speech server's output");
        Assert.DoesNotContain("RAW-DECISION-STATE", Shared(_home.Paths.RuntimeLog("kev")));
    }

    [Fact]
    public async Task Kev_reports_the_model_and_revisions_it_serves()
    {
        const string revision = "1111111111111111111111111111111111111111", baseRevision = "22222222222222222222222222222222abcdef22";
        var commands = new NodeCommands(_home.Environment(), new StringWriter());
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "add", "kev-local-quality", "--attach", "http://127.0.0.1:18009",
            "--revision", "main", "--id", "loose"], default));
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "add", "kev-local-quality", "--attach", "http://127.0.0.1:18009",
            "--base-revision", baseRevision.ToUpperInvariant(), "--id", "loose"], default));
        // Attached too: it describes what that Kev serves.
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["runtime", "add", "kev-local-quality", "--attach", "http://127.0.0.1:18009",
            "--model", "kev-latest", "--revision", revision, "--calibration", "cal-7", "--base-revision", baseRevision, "--id", "kev"], default));

        var manager = Manager();
        var entry = RuntimeManager.Json(manager.Status("kev")!);
        Assert.Equal("""{"name":"kev-latest","revision":"1111111111111111111111111111111111111111","calibrationRevision":"cal-7","baseRevision":"22222222222222222222222222222222abcdef22"}""",
            entry["model"]!.ToJsonString());
        // Other kinds and a Kev that names nothing carry no model member.
        new RuntimeRegistry(_home.Host, _home.Paths).Add(Speech() with { Model = "Qwen/Qwen3-TTS", ModelRevision = revision });
        new RuntimeRegistry(_home.Host, _home.Paths).Add(new RuntimeRegistration
        {
            Id = "kev2", Kind = RuntimeKinds.Kev, Managed = HostRuntimeManagement.Attach, Port = 18010,
        });
        await manager.ReloadAsync();
        Assert.False(RuntimeManager.Json(manager.Status("tts")!).ContainsKey("model"));
        Assert.False(RuntimeManager.Json(manager.Status("kev2")!).ContainsKey("model"));
    }

    private static string Shared(string path)
    {
        if (!File.Exists(path)) return "";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    [Fact]
    public void The_speech_servers_and_Kev_launch_with_node_zeros_recipes()
    {
        var manager = new RuntimeManager(_home.Environment());
        var tts = Speech(wsl: "Ubuntu") with { VenvPath = "/home/me/venv", Model = "Qwen/Qwen3-TTS", ModelRevision = "abc" };
        var expected = RuntimeRecipes.LocalWsl(new LocalWslRecipe
        {
            WslDistro = "Ubuntu", ServerPath = tts.ServerPath, VenvPath = "/home/me/venv", Model = "Qwen/Qwen3-TTS", ModelRevision = "abc",
            BackendPort = tts.Port,
        });
        var spec = manager.DefaultSpec(tts);
        Assert.Equal(expected.FileName, spec.FileName);
        Assert.Equal(expected.ArgumentList, spec.ArgumentList);

        var kev = new RuntimeRegistration
        {
            Id = "kev", Kind = RuntimeKinds.Kev, Managed = HostRuntimeManagement.Spawn, Port = 8008, WslDistro = "Ubuntu",
            LaunchCommand = "kev serve --port 8008", MergeLora = true, Dtype = "float16",
        };
        var kevSpec = manager.DefaultSpec(kev);
        Assert.Equal(RuntimeRecipes.Kev(new KevRecipe { WslDistro = "Ubuntu", LaunchCommand = "kev serve --port 8008", MergeLora = true, Dtype = "float16" }).ArgumentList,
            kevSpec.ArgumentList);
        Assert.Contains("export KEV_MERGE=1", kevSpec.ArgumentList.Last());
    }

    [Fact]
    public async Task The_owner_adds_a_speech_server_or_Kev_that_Leaf_Node_starts()
    {
        var server = Directory.CreateDirectory(Path.Combine(_home.Root, "stt-server")).FullName;
        File.WriteAllText(Path.Combine(server, "server.py"), "# stand-in");
        var commands = new NodeCommands(_home.Environment(), new StringWriter());
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "add", "stt-local", "--port", "18766"], default));
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "add", "stt-local", "--path", server], default));
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "add", "kev-local-quality", "--port", "18008"], default));
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "add", "tts-local", "--attach", "http://127.0.0.1:18765", "--keep-running"], default));

        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["runtime", "add", "stt-local", "--path", server, "--port", "18766",
            "--model", "large-v3", "--gpu", "cuda:0", "--keep-running", "--id", "stt"], default));
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["runtime", "add", "kev-local-quality", "--launch-command", "kev serve",
            "--port", "18008", "--wsl", "Ubuntu", "--merge-lora", "--keep-running", "--id", "kev"], default));
        var registered = new RuntimeRegistry(_home.Host, _home.Paths).Load();
        var stt = registered.Single(r => r.Id == "stt");
        Assert.Equal((HostRuntimeManagement.Spawn, server, "large-v3", true), (stt.Managed, stt.ServerPath, stt.Model, stt.KeepRunning));
        var kev = registered.Single(r => r.Id == "kev");
        Assert.Equal(("kev serve", "Ubuntu", true, true), (kev.LaunchCommand, kev.WslDistro, kev.MergeLora, kev.KeepRunning));
    }
}
