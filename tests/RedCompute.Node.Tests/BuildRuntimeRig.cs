using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Node.Build;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// A node with a pinned pairing, a throwaway git repository (the recipe repository, its <c>origin/main</c> a local
/// tracking ref) holding a throwaway recipe, the build runtime provisioned through <c>leaf-node runtime provision
/// build.v1</c>, and a <see cref="BuildRuntimeHost"/>. The recipe is a shell script that only prints, writes a result and
/// one artefact, and, when asked, starts one harmless sleeping child; nothing here loads the machine.
/// </summary>
internal sealed class BuildRig : IAsyncDisposable
{
    public const string NodeId = NodeAgentLinkTests.NodeId;
    public const string RuntimeId = "build";

    private static readonly string Executable = OperatingSystem.IsWindows() ? "powershell.exe" : "sh";

    private static readonly string[] LeadingArguments = OperatingSystem.IsWindows()
        ? ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File"]
        : [];

    private static readonly string ScriptName = OperatingSystem.IsWindows() ? "scripts/demo.ps1" : "scripts/demo.sh";

    private const string WindowsScript = """
        param([string]$Mode = 'ok', [int]$Count = 0, [string]$Component = '', [string]$Sha = '', [string]$Run = '')
        Write-Output "##leaf-step: compiling"
        Write-Output "mode=$Mode count=$Count component=$Component"
        [Console]::Error.WriteLine("to-stderr")
        Set-Content -Path $env:LEAF_BUILD_RESULT_PATH -Value ('{"mode":"' + $Mode + '","count":' + $Count + ',"commit":"' + $env:LEAF_BUILD_EXPECTED_COMMIT + '"}')
        [IO.File]::WriteAllBytes((Join-Path $env:LEAF_BUILD_ARTIFACT_DIR 'out.bin'), [byte[]](1..200))
        if ($Mode -eq 'hang') {
            $psi = [Diagnostics.ProcessStartInfo]::new('ping.exe', '-n 300 127.0.0.1')
            $psi.UseShellExecute = $false
            $psi.CreateNoWindow = $true
            $psi.RedirectStandardOutput = $true
            $child = [Diagnostics.Process]::Start($psi)
            Set-Content (Join-Path $env:LEAF_BUILD_WORK_DIR 'child.pid') $child.Id
            Start-Sleep -Seconds 300
        }
        if ($Mode -eq 'fail') { exit 3 }
        """;

    private const string LinuxScript = """
        MODE=ok; COUNT=0
        while [ $# -gt 0 ]; do case "$1" in -Mode) MODE="$2";; -Count) COUNT="$2";; esac; shift 2; done
        echo "##leaf-step: compiling"; echo "mode=$MODE count=$COUNT"; echo to-stderr >&2
        printf '{"mode":"%s","count":%s,"commit":"%s"}' "$MODE" "$COUNT" "$LEAF_BUILD_EXPECTED_COMMIT" > "$LEAF_BUILD_RESULT_PATH"
        head -c 200 /dev/zero > "$LEAF_BUILD_ARTIFACT_DIR/out.bin"
        if [ "$MODE" = hang ]; then sleep 300 & echo $! > "$LEAF_BUILD_WORK_DIR/child.pid"; wait; fi
        [ "$MODE" = fail ] && exit 3
        exit 0
        """;

    private readonly List<BuildRuntimeHost> _hosts = [];

    private BuildRig(NodeHome home, NoiseKeyPair signer, string repo)
    {
        Home = home;
        Signer = signer;
        Repo = repo;
    }

    public NodeHome Home { get; }
    public NoiseKeyPair Signer { get; }
    public string Repo { get; }
    public string ManifestPath => Path.Combine(Repo, "release", "node-recipes.v1.json");
    public NodeEnvironment Env { get; private set; } = null!;
    public BuildRuntimeHost Host { get; private set; } = null!;
    public StringWriter ProvisionOutput { get; private set; } = new();

    public static async Task<BuildRig> CreateAsync(string? manifest = null)
    {
        var home = new NodeHome("build");
        var signer = NoiseKeyPair.Generate();
        var repo = Path.Combine(home.Root, "recipes-repo");
        var rig = new BuildRig(home, signer, repo);
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        Directory.CreateDirectory(Path.Combine(repo, "release"));
        File.WriteAllText(Path.Combine(repo, ScriptName), OperatingSystem.IsWindows() ? WindowsScript : LinuxScript.Replace("\r\n", "\n"));
        File.WriteAllText(rig.ManifestPath, manifest ?? DefaultManifest());
        Git(repo, "init", "-b", "main");
        CommitAll(repo, "recipes");
        Git(repo, "update-ref", "refs/remotes/origin/main", "HEAD");

        await LinkedAgent.PairLocallyAsync(home);
        rig.Env = home.Environment();
        var state = rig.Env.StateStore.Load();
        var info = NodeLinkKeyInfo.For(signer.PublicKey);
        rig.Env.StateStore.Save(state with
        {
            Pairing = state.Pairing! with { LinkPin = new NodeLinkPin(info.PublicKey, info.Fingerprint, info.KeyId, DateTimeOffset.UtcNow) },
        });
        Assert.Equal(0, await rig.ProvisionAsync());
        rig.Host = rig.NewHost();
        return rig;
    }

    public static string DefaultManifest(string? script = null) => JsonSerializer.Serialize(new
    {
        schema = "node-recipes.v1",
        recipes = new Dictionary<string, object>
        {
            ["demo"] = new
            {
                description = "A throwaway recipe.",
                repo = "release-manager",
                executable = Executable,
                arguments = LeadingArguments,
                script = script ?? ScriptName,
                timeoutMinutes = 5,
                parameters = new Dictionary<string, object>
                {
                    ["mode"] = new { type = "enum", values = new[] { "ok", "fail", "hang" }, argument = "-Mode" },
                    ["count"] = new { type = "int", min = 0, max = 100, argument = "-Count" },
                    ["component"] = new { type = "id", pattern = "^[a-z][a-z0-9-]{0,30}$", argument = "-Component" },
                    ["sha"] = new { type = "sha", argument = "-Sha" },
                    ["run"] = new { type = "guid", argument = "-Run" },
                },
            },
        },
    });

    public BuildRuntimeHost NewHost(TimeSpan? timeout = null)
    {
        var host = new BuildRuntimeHost(Env) { SettleTimeout = TimeSpan.FromSeconds(30), TimeoutOverride = timeout };
        _hosts.Add(host);
        return host;
    }

    /// <summary>The node restarts: the running host is gone (its files closed) and a new one opens the same folders.</summary>
    public BuildRuntimeHost Restart(TimeSpan? timeout = null)
    {
        Host.Dispose();
        Host = NewHost(timeout);
        return Host;
    }

    public async Task<int> ProvisionAsync(params string[] extra)
    {
        ProvisionOutput = new StringWriter();
        string[] args = ["runtime", "provision", "build.v1", "--recipes", ManifestPath, "--repo", "release-manager=" + Repo, .. extra];
        return await new NodeCommands(Env, ProvisionOutput).RunAsync(args, CancellationToken.None);
    }

    public string Head => Git(Repo, "rev-parse", "HEAD").Trim();

    public BuildRuntimeGrant Grant(BuildRuntimeOperation operation, object payload, string requestId, NoiseKeyPair? key = null,
        DateTimeOffset? expires = null)
        => BuildRuntimeGrant.Issue(key ?? Signer, new BuildRuntimeScope(NodeId, RuntimeId, "owner-1"), operation, requestId,
            expires ?? DateTimeOffset.UtcNow.AddSeconds(30), JsonSerializer.SerializeToUtf8Bytes(payload));

    public async Task<(int Status, JsonNode? Body)> SendAsync(BuildRuntimeOperation operation, object payload, string? requestId = null,
        BuildRuntimeHost? host = null)
    {
        var answer = await (host ?? Host).ExecuteAsync(RuntimeId, Grant(operation, payload, requestId ?? Guid.NewGuid().ToString("N")), CancellationToken.None);
        return (answer.Status, answer.Json is null ? null : JsonNode.Parse(answer.Json));
    }

    public static string Code(JsonNode? body) => body?["error"]?["code"]?.GetValue<string>() ?? "";

    public async Task<JsonNode> StartAsync(string mode, string? requestId = null, object? parameters = null, string? commit = null,
        BuildRuntimeHost? host = null)
    {
        var (status, body) = await SendAsync(BuildRuntimeOperation.Start,
            new { recipe = "demo", expectedCommit = commit ?? Head, parameters = parameters ?? new { mode } }, requestId, host);
        Assert.True(status is 200 or 202, body?.ToJsonString());
        return body!;
    }

    public async Task<JsonNode> InspectAsync(string runId, BuildRuntimeHost? host = null)
    {
        var (status, body) = await SendAsync(BuildRuntimeOperation.Inspect, new { runId }, host: host);
        Assert.Equal(200, status);
        return body!;
    }

    public async Task<JsonNode> WaitFinishedAsync(string runId, BuildRuntimeHost? host = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            var view = await InspectAsync(runId, host);
            if (view["state"]!.GetValue<string>() != "running") return view;
            await Task.Delay(100);
        }
        throw new TimeoutException("The run did not finish.");
    }

    public string RunFolder(string runId) => Path.Combine(Env.Paths.Data, "build", "work", runId);

    public static string Git(string repo, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false" }.Concat(args))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output;
    }

    public static void CommitAll(string repo, string message)
    {
        Git(repo, "add", "-A");
        Git(repo, "commit", "-m", message);
    }

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) host.Dispose();
        Signer.Dispose();
        // The folder is removed only once the recipes' processes are gone.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                Home.Dispose();
                break;
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(200);
            }
        }
    }
}
