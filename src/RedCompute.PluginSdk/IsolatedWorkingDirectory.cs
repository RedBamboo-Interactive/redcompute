using System.Diagnostics;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.PluginSdk;

/// <summary>
/// A unique, empty process working directory whose lifetime is bounded to one operation, on the
/// host whose process uses it (<see cref="IHostFileSystem.CreateTempDirectory"/>).
/// </summary>
public sealed class IsolatedWorkingDirectory : IDisposable
{
    private static readonly int[] RetryDelaysMs = [25, 75, 150];
    private readonly IExecutionHost _host;
    private readonly Action<string> _warn;
    private int _disposed;

    public string Path { get; }

    private IsolatedWorkingDirectory(IExecutionHost host, string prefix, Action<string>? warn)
    {
        _host = host;
        _warn = warn ?? (message => Trace.TraceWarning(message));
        Path = host.Files.CreateTempDirectory(prefix).Value;
    }

    /// <summary>A directory on this machine (<see cref="LocalExecutionHost.Shared"/>).</summary>
    public static IsolatedWorkingDirectory Create(string prefix) => Create(LocalExecutionHost.Shared, prefix);

    public static IsolatedWorkingDirectory Create(IExecutionHost host, string prefix) => new(host, prefix, null);

    public static IsolatedWorkingDirectory Create(IExecutionHost host, string prefix, Action<string> warn)
        => new(host, prefix, warn);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var path = _host.Path(Path);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _host.Files.DeleteDirectory(path, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == RetryDelaysMs.Length)
                {
                    // On managed hosts RedLeaf's normal Scratch retention also sweeps these directories.
                    Warn($"Could not remove temporary directory '{Path}': {ex.Message}");
                    _ = RetryAfterReleaseAsync(path);
                    return;
                }
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
            catch (Exception ex)
            {
                Warn($"Could not remove temporary directory '{Path}': {ex.Message}");
                return;
            }
        }
    }

    private void Warn(string message)
    {
        // A diagnostic sink is part of cleanup too.
        try { _warn(message); }
        catch (Exception) { }
    }

    private async Task RetryAfterReleaseAsync(HostPath path)
    {
        foreach (var delay in new[] { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5) })
        {
            await Task.Delay(delay);
            try
            {
                _host.Files.DeleteDirectory(path, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            catch (Exception) { return; }
        }
    }
}
