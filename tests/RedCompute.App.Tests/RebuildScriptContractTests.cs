using System.IO;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class RebuildScriptContractTests
{
    [Fact]
    public void LiveRebuildKeepsAgentBearerAndUsesRedLeafLocalOwnerFallback()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "rebuild.ps1"));

        Assert.Contains("REDLEAF_EXECUTION_TOKEN", source, StringComparison.Ordinal);
        Assert.Contains("--local-maintenance-deploy", source, StringComparison.Ordinal);
        Assert.Contains("Get-Process -Name RedLeaf", source, StringComparison.Ordinal);
        Assert.DoesNotContain("A live RedCompute deployment requires REDLEAF_EXECUTION_TOKEN", source,
            StringComparison.Ordinal);
    }

    // rebuild.ps1 needs Get-FileHash, which Windows PowerShell loses to PowerShell 7's modules. A stand-in script runs here.
    [WindowsFact("runs rebuild.bat, which starts Windows PowerShell")]
    public async Task RebuildBatDoesNotInheritTheModulePathOfPowerShell7()
    {
        const string inherited = @"C:\inherited-from-powershell-7\Modules";
        var root = Directory.CreateTempSubdirectory("rebuild-bat-").FullName;
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "rebuild.bat"), Path.Combine(root, "rebuild.bat"));
            File.WriteAllText(Path.Combine(root, "rebuild.ps1"),
                "$env:PSModulePath; (Get-FileHash -LiteralPath $PSCommandPath).Hash.Length; exit 7");
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                ArgumentList = { "/d", "/c", Path.Combine(root, "rebuild.bat") },
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            };
            start.Environment["PSModulePath"] = inherited + ";" + Environment.GetEnvironmentVariable("PSModulePath");
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.DoesNotContain(inherited, output, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("64", output.Trim(), StringComparison.Ordinal);
            Assert.Equal(7, process.ExitCode);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void StageAssemblesProviderDllsFromTheCurrentIsolatedBuild()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "rebuild.ps1"));

        Assert.Contains("$projectOutputRoot = Join-Path $artifactsDirectory \"bin\\$projectName\"", source,
            StringComparison.Ordinal);
        Assert.Contains("-Filter \"$projectName.dll\"", source, StringComparison.Ordinal);
        Assert.Contains(
            "Invoke-RedBambooMirrorTree -Source $isolatedPluginDirectory -Destination $stagedPluginDirectory",
            source, StringComparison.Ordinal);
        Assert.Contains("$expectedPluginCount = $pluginProjects.Count", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DesktopDeploymentReclaimsOnlyTheExactCanonicalComputeListener()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "deploy-staged.ps1"));

        Assert.Contains(
            "$listeners = @(Get-NetTCPConnection -LocalPort 18800 -State Listen",
            source, StringComparison.Ordinal);
        Assert.Contains("$listeners.Count -ne 1", source, StringComparison.Ordinal);
        Assert.Contains(
            "[string]::Equals($actualPath, $expectedPath, [StringComparison]::OrdinalIgnoreCase)",
            source, StringComparison.Ordinal);
        Assert.Contains(
            "Stop-Process -Id $listener.OwningProcess -Force -ErrorAction Stop",
            source, StringComparison.Ordinal);
        Assert.Contains(
            "Stop-CanonicalComputeListener -Reason $reason",
            source, StringComparison.Ordinal);
        Assert.Contains(
            "'RedLeaf retained an adopted canonical child'",
            source, StringComparison.Ordinal);
        Assert.Contains(
            "Compute is not under kernel management -- it was started externally; stop it where it was started",
            source, StringComparison.Ordinal);
        Assert.Contains("$serviceReleased = [bool]$stop.ok", source, StringComparison.Ordinal);
        Assert.Contains(
            "'RedLeaf confirmed the canonical child is externally adopted'",
            source, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Get-Process -Name RedCompute -ErrorAction SilentlyContinue |" + Environment.NewLine +
            "            Stop-Process -Force",
            source, StringComparison.Ordinal);
    }
}
