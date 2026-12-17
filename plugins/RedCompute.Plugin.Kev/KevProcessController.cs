using System.Text;
using RedCompute.Core.Configuration;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.Plugin.Kev;

public interface IKevProcessController
{
    Task<KevOwnedProcess> StartAsync(
        ProviderConfig config,
        Action<string> log,
        CancellationToken ct = default);

    Task StopAsync(
        KevOwnedProcess process,
        Action<string> log,
        CancellationToken ct = default);
}

public sealed class KevOwnedProcess
{
    internal KevOwnedProcess(
        IHostProcess hostProcess,
        string? wslDistro,
        int? wslProcessGroupId,
        string? wslStartTime)
    {
        HostProcess = hostProcess;
        WslDistro = wslDistro;
        WslProcessGroupId = wslProcessGroupId;
        WslStartTime = wslStartTime;
    }

    internal IHostProcess HostProcess { get; }
    public int HostProcessId => HostProcess.Id;
    public string? WslDistro { get; }
    public int? WslProcessGroupId { get; }
    public string? WslStartTime { get; }
}

public sealed class KevProcessController : IKevProcessController
{
    private readonly IExecutionHost _host;

    public KevProcessController(IExecutionHost? host = null)
    {
        _host = host ?? LocalExecutionHost.Shared;
        LaunchServerProcess = spec => _host.Processes.Start(spec);
        LaunchStopProcess = spec => _host.Processes.Start(spec);
    }

    /// <summary>Launch seam for the sidecar (WSL wrapper or cmd.exe); the default is the execution host.</summary>
    internal Func<HostSpawnSpec, IHostProcess?> LaunchServerProcess { get; set; }

    /// <summary>Launch seam for the WSL stop script; the default is the execution host.</summary>
    internal Func<HostSpawnSpec, IHostProcess?> LaunchStopProcess { get; set; }

    public async Task<KevOwnedProcess> StartAsync(
        ProviderConfig config,
        Action<string> log,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.LaunchCommand))
            throw new InvalidOperationException("launchCommand is not configured");

        // Both launch paths (wsl.exe and cmd.exe) are Windows-only.
        if (!_host.Platform.CanLaunchLocalBackends)
            throw new PlatformNotSupportedException(PlatformSupport.LocalBackendUnsupported("Launching Kev"));

        if (string.IsNullOrWhiteSpace(config.WslDistro))
            return StartNative(config, log);

        // Uncontained, as the sidecar always ran (design section 6); the shared recipe builds the wrapper.
        var process = LaunchServerProcess(RuntimeRecipes.Kev(Recipe(config)))
            ?? throw new InvalidOperationException("wsl.exe did not start");
        var owned = new TaskCompletionSource<(int Pid, string StartTime)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        process.OutputLine += line =>
        {
            if (line is null) return;
            if (RuntimeRecipes.TryParseWslProcessMarker(line, RuntimeRecipes.KevProcessMarker, out var pid, out var startTime))
                owned.TrySetResult((pid, startTime));
            // Other output is drained but not forwarded: a sidecar may print
            // request bodies containing raw decision state.
        };
        // Drain only; never copy possible raw decision state into ordinary logs.
        process.ErrorLine += _ => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            var identity = await owned.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            return new KevOwnedProcess(
                process, config.WslDistro, identity.Pid, identity.StartTime);
        }
        catch
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    public async Task StopAsync(
        KevOwnedProcess owned,
        Action<string> log,
        CancellationToken ct = default)
    {
        try
        {
            if (owned.WslDistro is not null &&
                owned.WslProcessGroupId is { } pid &&
                owned.WslStartTime is { } startTime)
            {
                using var stop = LaunchStopProcess(RuntimeRecipes.WslProcessGroupStop(owned.WslDistro, pid, startTime, "kev-stop"));
                if (stop is not null)
                    await stop.WaitForExitAsync(ct);
            }
            else if (!owned.HostProcess.HasExited)
            {
                owned.HostProcess.Kill(entireProcessTree: true);
            }

            if (!owned.HostProcess.HasExited)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TimeSpan.FromSeconds(5));
                try { await owned.HostProcess.WaitForExitAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    owned.HostProcess.Kill(entireProcessTree: true);
                }
            }
        }
        finally
        {
            var hostProcessId = owned.HostProcessId;
            owned.HostProcess.Dispose();
            log($"[Kev] Stopped owned process tree (host pid {hostProcessId})");
        }
    }

    internal static string BuildWslStopScript(int pid, string startTime)
        => RuntimeRecipes.WslProcessGroupStopScript(pid, startTime);

    /// <summary>The shared recipe's input from this provider's config.</summary>
    internal static KevRecipe Recipe(ProviderConfig config) => new()
    {
        WslDistro = string.IsNullOrWhiteSpace(config.WslDistro) ? null : config.WslDistro,
        LaunchCommand = config.LaunchCommand,
        MergeLora = ExtraBool(config, "MergeLora", false),
        Dtype = ExtraString(config, "Dtype"),
    };

    private KevOwnedProcess StartNative(ProviderConfig config, Action<string> log)
    {
        var process = LaunchServerProcess(RuntimeRecipes.Kev(Recipe(config)))
            ?? throw new InvalidOperationException("configured Kev process did not start");
        // Drain child output without relaying possible raw decision state.
        process.OutputLine += _ => { };
        process.ErrorLine += _ => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new KevOwnedProcess(process, null, null, null);
    }

    private static string? ExtraString(ProviderConfig config, string key)
    {
        if (config.Extra is null || !config.Extra.TryGetValue(key, out var value) || value is null)
            return null;
        if (value is System.Text.Json.JsonElement json &&
            json.ValueKind == System.Text.Json.JsonValueKind.String)
            return json.GetString();
        return value.ToString();
    }

    private static bool ExtraBool(ProviderConfig config, string key, bool fallback)
    {
        var value = ExtraString(config, key);
        return bool.TryParse(value, out var parsed) ? parsed : fallback;
    }
}
