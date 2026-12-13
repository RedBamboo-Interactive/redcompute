using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RedCompute.NodeLink.Assets;

namespace RedCompute.Node.Assets;

/// <summary>Runs the pinned client over an operation-owned loopback endpoint. No repository key or password is written.</summary>
internal sealed class NodeAssetSnapshotWorker(NodePaths paths, AssetStore store, NodeLog log)
{
    private const string Version = "0.19.1-leaf.3";
    private const string WindowsSha = "eac2e06b351e6f593c740d52b9df883c82ffecd64e8057e9c77a020d16953288";
    private const string LinuxSha = "e7da0349b07107aed5ad30f4c884ded643a047967d394611e7007aaa4e5c09a9";

    private string Binary => Path.Combine(paths.Data, "tools", "restic", Version, OperatingSystem.IsWindows() ? "restic.exe" : "restic");

    internal bool Available => RuntimeInformation.ProcessArchitecture == Architecture.X64
        && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && File.Exists(Binary);

    internal async Task<string> BackupAsync(string nodeId, string installationId, string expectedInventory,
        int loopbackPort, string resticPassword, string loopbackPassword, CancellationToken ct)
    {
        if (!Available || !AssetIds.IsSha256(expectedInventory) || !AssetIds.IsSha256(resticPassword)
            || installationId is not { Length: 32 } || !installationId.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
            || !AssetIds.IsSha256(loopbackPassword) || loopbackPort is <= 0 or > 65535)
            throw new InvalidDataException("Invalid delegated snapshot request or no pinned restic executable.");
        using (var executable = new FileStream(Binary, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(executable, ct));
            if (sha != (OperatingSystem.IsWindows() ? WindowsSha : LinuxSha))
                throw new InvalidDataException("The node's restic executable does not match its pin.");
            using var directory = store.OpenFolder(nodeId);
            var source = store.FilesFolder(nodeId);
            VerifySource(nodeId, source, expectedInventory, ct);

            log.Info("Delegated asset snapshot verified the pinned executable and enrolled inventory.");
            var start = new ProcessStartInfo(Binary)
            {
                WorkingDirectory = source,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            foreach (var variable in start.Environment.Keys.ToArray())
            {
                if (variable.StartsWith("RESTIC_", StringComparison.OrdinalIgnoreCase)
                    || variable.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)
                    || variable.Equals("REDLEAF_EXECUTION_TOKEN", StringComparison.OrdinalIgnoreCase)
                    || variable.EndsWith("_PROXY", StringComparison.OrdinalIgnoreCase)
                    || variable.StartsWith("GODEBUG", StringComparison.OrdinalIgnoreCase))
                    start.Environment.Remove(variable);
            }
            start.Environment["RESTIC_PASSWORD"] = resticPassword;
            start.Environment["RESTIC_REST_USERNAME"] = "worker";
            start.Environment["RESTIC_REST_PASSWORD"] = loopbackPassword;
            start.Environment["GOTRACEBACK"] = "none";
            start.Environment["GOMAXPROCS"] = "2";

            string[] arguments = ["--no-cache", "--repo", $"rest:http://127.0.0.1:{loopbackPort}/backup/",
                "--pack-size", "8", "--json", "backup", "--host", "redleaf", "--tag", "set=assets",
                "--tag", $"installation={installationId}", "--tag", $"asset-home={nodeId}"];
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            // Restic uses Unix device IDs for this flag. Confined opens already checked the flat Windows asset root.
            if (!OperatingSystem.IsWindows()) start.ArgumentList.Add("--one-file-system");
            start.ArgumentList.Add(source);

            using var process = Process.Start(start) ?? throw new InvalidOperationException("The delegated restic process did not start.");
            using var cancel = ct.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception failure) when (failure is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            string? snapshot = null;
            try
            {
                var draining = process.StandardError.ReadToEndAsync(ct);
                while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    using var value = JsonDocument.Parse(line);
                    if (value.RootElement.TryGetProperty("message_type", out var type) && type.GetString() == "summary"
                        && value.RootElement.TryGetProperty("snapshot_id", out var id))
                        snapshot = id.GetString();
                }
                await process.WaitForExitAsync(ct);
                var diagnostic = await draining;
                if (process.ExitCode != 0)
                {
                    var category = new[] { "wrong password", "repository does not exist", "invalid", "403", "400", "404",
                            "unsupported", "expected", "Content-Length", "one-file-system", "not implemented", "unexpected EOF",
                            "unable to", "EOF", "lock", "unknown flag", "no such file", "permission denied" }
                        .FirstOrDefault(item => diagnostic.Contains(item, StringComparison.OrdinalIgnoreCase));
                    log.Warn($"Delegated restic diagnostic category: {category ?? "other"}.");
                }
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            log.Info($"Delegated restic exited {process.ExitCode}; reported snapshot: {AssetIds.IsSha256(snapshot)}.");
            if (process.ExitCode != 0 || !AssetIds.IsSha256(snapshot))
                throw new InvalidDataException("Restic did not complete the delegated assets snapshot.");
            VerifySource(nodeId, source, expectedInventory, ct);
            return snapshot!;
        }
    }

    private void VerifySource(string nodeId, string source, string expectedInventory, CancellationToken ct)
    {
        var state = store.Load(nodeId);
        if (!state.Enabled || state.Assets.Count == 0)
            throw new InvalidDataException("The node owner has no asset store enabled for this paired Leaf.");
        var discovered = 0;
        foreach (var file in Directory.EnumerateFileSystemEntries(source))
        {
            ct.ThrowIfCancellationRequested();
            var id = Path.GetFileName(file);
            if (!state.Assets.TryGetValue(id, out var asset) || !AssetIds.IsAssetId(id))
                throw new InvalidDataException("The asset folder contains a file outside the enrolled inventory.");
            using var original = store.OpenConfined(nodeId, id);
            if (original.Length != asset.Size)
                throw new InvalidDataException("A file's current size does not match the enrolled inventory.");
            discovered++;
        }
        if (discovered != state.Assets.Count || InventorySha256(state.Assets) != expectedInventory)
            throw new InvalidDataException("The node asset inventory changed during the delegated snapshot.");
    }

    internal static string InventorySha256(IReadOnlyDictionary<string, StoredAsset> assets)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (id, asset) in assets.OrderBy(asset => asset.Key, StringComparer.Ordinal))
        {
            if (!AssetIds.IsAssetId(id) || !AssetIds.IsSha256(asset.Sha256) || asset.Size < 0 || asset.Generation < 0)
                throw new InvalidDataException("The enrolled asset inventory has an invalid member.");
            var line = string.Create(CultureInfo.InvariantCulture, $"{id}\t{asset.Generation}\t{asset.Size}\t{asset.Sha256}\n");
            hash.AppendData(Encoding.UTF8.GetBytes(line));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
