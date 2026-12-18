using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using RedCompute.NodeLink.Transfer;

namespace RedCompute.Node.Transfer;

/// <summary>How an installer run ended: its exit code and the last lines it wrote (scrubbed of setup codes).</summary>
public sealed record ReceiverInstallerResult(int ExitCode, string OutputTail);

/// <summary>What answers on the receiver's loopback port: nothing, a RedLeaf (with its setup state), or something else.</summary>
public sealed record ReceiverProbe(bool Answers, bool IsRedLeaf, string? SetupState);

/// <summary>
/// The machine-facing half of <see cref="TransferHost"/>: download the installer, run it, ask the receiver for a setup
/// code and probe its port. The agent uses <see cref="LinuxReceiverInstallerRunner"/>; tests replace it.
/// </summary>
public interface IReceiverInstallerRunner
{
    /// <summary>The bytes at <paramref name="url"/> (HTTPS only, redirects too), at most <paramref name="maxBytes"/>.</summary>
    Task<byte[]> DownloadAsync(Uri url, int maxBytes, CancellationToken ct);

    /// <summary>
    /// Runs the installer script at <paramref name="script"/> for <paramref name="layout"/> in server mode, with
    /// <c>REDLEAF_PUBLIC_ORIGIN</c> set to <paramref name="publicOrigin"/> when the owner gave this machine a domain.
    /// </summary>
    Task<ReceiverInstallerResult> RunInstallerAsync(string script, ReceiverLayout layout, string channel, string? publicOrigin,
        CancellationToken ct);

    /// <summary>Has the receiver issue a setup code if it has none (<c>redleaf-server setup-code</c>); true when the helper succeeded.</summary>
    Task<bool> IssueSetupCodeAsync(ReceiverLayout layout, CancellationToken ct);

    /// <summary><c>GET /api/setup/status</c> on <paramref name="baseAddress"/>.</summary>
    Task<ReceiverProbe> ProbeAsync(Uri baseAddress, CancellationToken ct);

    /// <summary>
    /// Stops and disables (<paramref name="running"/> false) or enables and starts (true) the receiver's
    /// <c>redleaf.service</c> user unit; the installed files stay. True when the unit manager did it.
    /// </summary>
    Task<bool> SetReceiverRunningAsync(ReceiverLayout layout, bool running, CancellationToken ct);
}

/// <summary>
/// The real runner on Linux. The installer runs as <c>/bin/sh install.sh --server</c> with <c>HOME</c> and
/// <c>XDG_DATA_HOME</c> set to the receiver's layout, <c>REDLEAF_QUIET_SETUP_CODE=1</c> (the setup code is never printed)
/// and every variable that would point it at another feed or trust store removed: the launcher it downloads verifies the
/// signed feed with the trust built into it before it installs anything.
/// </summary>
public sealed class LinuxReceiverInstallerRunner : IReceiverInstallerRunner
{
    /// <summary>An installation downloads the whole suite; past this it is considered stuck.</summary>
    public static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(45);

    private const int OutputTailBytes = 4096;

    /// <summary>Environment variables the installer reads that only a release engineer sets; never inherited.</summary>
    private static readonly string[] RemovedVariables =
        ["REDLEAF_FEED_URL", "REDLEAF_TRUST_STORE", "REDLEAF_CHANNEL", "REDLEAF_SERVER_MODE", "REDLEAF_MOVE_LOCAL_REPOSITORY",
         "REDLEAF_MOVE_LOCAL_REPOSITORY_SOURCE", "REDLEAF_EXECUTION_TOKEN", "REDCOMPUTE_DATA_ROOT", "LEAF_NODE_HOME",
         "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"];

    private static readonly HttpClient Download = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromMinutes(2),
        DefaultRequestHeaders = { { "User-Agent", "leaf-node" } },
    };

    // Loopback only, never through a proxy: the receiver's answers carry nothing secret, but the requests go nowhere else.
    private static readonly HttpClient Loopback = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    public async Task<byte[]> DownloadAsync(Uri url, int maxBytes, CancellationToken ct)
    {
        if (url.Scheme != Uri.UriSchemeHttps) throw new HttpRequestException("Only HTTPS downloads.");
        using var response = await Download.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new HttpRequestException("The download was redirected away from HTTPS.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes) throw new HttpRequestException("The installer is larger than expected.");
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes) throw new HttpRequestException("The installer is larger than expected.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    public async Task<ReceiverInstallerResult> RunInstallerAsync(string script, ReceiverLayout layout, string channel, string? publicOrigin,
        CancellationToken ct)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(script)!,
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("--server");
        foreach (var name in RemovedVariables) start.Environment.Remove(name);
        start.Environment["HOME"] = layout.UserHome;
        start.Environment["XDG_DATA_HOME"] = layout.DataHome;
        start.Environment["REDLEAF_QUIET_SETUP_CODE"] = "1";
        if (channel != LeafTransferChannels.Nightly) start.Environment["REDLEAF_CHANNEL"] = channel;
        if (publicOrigin is not null) start.Environment["REDLEAF_PUBLIC_ORIGIN"] = publicOrigin;
        else start.Environment.Remove("REDLEAF_PUBLIC_ORIGIN");
        return await RunAsync(start, InstallTimeout, ct);
    }

    public async Task<bool> IssueSetupCodeAsync(ReceiverLayout layout, CancellationToken ct)
    {
        if (!File.Exists(layout.ServerEntry)) return false;
        var start = new ProcessStartInfo(layout.ServerEntry)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("setup-code");
        foreach (var name in RemovedVariables) start.Environment.Remove(name);
        start.Environment["HOME"] = layout.UserHome;
        var result = await RunAsync(start, TimeSpan.FromMinutes(4), ct); // the helper may bootstrap the managed database first
        return result.ExitCode == 0;
    }

    public async Task<bool> SetReceiverRunningAsync(ReceiverLayout layout, bool running, CancellationToken ct)
    {
        // The user manager of the account leaf-node runs as (XDG_RUNTIME_DIR is inherited); HOME is left alone.
        var start = new ProcessStartInfo("systemctl")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("--user");
        start.ArgumentList.Add(running ? "enable" : "disable");
        start.ArgumentList.Add("--now");
        start.ArgumentList.Add("redleaf.service");
        try
        {
            return (await RunAsync(start, TimeSpan.FromMinutes(2), ct)).ExitCode == 0;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    public async Task<ReceiverProbe> ProbeAsync(Uri baseAddress, CancellationToken ct)
    {
        try
        {
            using var response = await Loopback.GetAsync(new Uri(baseAddress, "/api/setup/status"), ct);
            if (!response.IsSuccessStatusCode) return new ReceiverProbe(true, false, null);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            return body?["state"]?.GetValue<string>() is { Length: > 0 and <= 32 } state
                ? new ReceiverProbe(true, true, state)
                : new ReceiverProbe(true, false, null);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new ReceiverProbe(false, false, null);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException)
        {
            return new ReceiverProbe(true, false, null);
        }
    }

    private static async Task<ReceiverInstallerResult> RunAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken ct)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {start.FileName}.");
        process.StandardInput.Close();
        var tail = new OutputTail(OutputTailBytes);
        var stdout = PumpAsync(process.StandardOutput, tail);
        var stderr = PumpAsync(process.StandardError, tail);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        return new ReceiverInstallerResult(process.ExitCode, LeafTransferRedaction.ScrubInstallerOutput(tail.Text()));
    }

    private static async Task PumpAsync(StreamReader reader, OutputTail tail)
    {
        while (await reader.ReadLineAsync() is { } line) tail.Add(line);
    }

    /// <summary>The last lines written, at most <c>capacity</c> characters.</summary>
    private sealed class OutputTail(int capacity)
    {
        private readonly Queue<string> _lines = new();
        private int _length;

        public void Add(string line)
        {
            lock (_lines)
            {
                _lines.Enqueue(line);
                _length += line.Length + 1;
                while (_length > capacity && _lines.Count > 1) _length -= _lines.Dequeue().Length + 1;
            }
        }

        public string Text()
        {
            lock (_lines)
            {
                var text = new StringBuilder();
                foreach (var line in _lines) text.AppendLine(line);
                return text.Length > capacity ? text.ToString(text.Length - capacity, capacity) : text.ToString().TrimEnd();
            }
        }
    }
}
