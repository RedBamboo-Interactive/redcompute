using System.Diagnostics;
using System.Reflection;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.Codex;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.Plugin.Codex.Tests;

public sealed class CodexGenerateIsolationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"redcompute-codex-generate-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task Generate_keeps_current_exec_arguments_in_an_empty_temporary_working_directory()
    {
        Directory.CreateDirectory(_root);
        var codexPath = Path.Combine(_root, "codex.exe");
        File.WriteAllText(codexPath, "fixture");
        var service = new CodexSessionService(
            new CodexConfig { CodexPath = codexPath },
            DispatchProxy.Create<IJobTracker, NullJobTracker>(), new EmptyStore(), (_, _) => { });
        ProcessStartInfo? captured = null;
        var wasEmpty = false;
        service.LaunchExecProcess = HostSeams.From(requested =>
        {
            captured = requested;
            wasEmpty = Directory.Exists(requested.WorkingDirectory)
                && !Directory.EnumerateFileSystemEntries(requested.WorkingDirectory).Any();
            return StartOutputProcess(
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-1\"}\n" +
                "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"ok\"}}\n" +
                "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}\n");
        });

        var result = await service.ExecuteGenerateAsync(
            "hello", "gpt-test", 10, CancellationToken.None, "low");

        Assert.True(result.Success, result.Error);
        Assert.Equal("ok", result.Text);
        Assert.Equal(SessionIsolation.SandboxedBestEffort, result.Isolation);
        Assert.NotNull(captured);
        Assert.Equal([
            "exec", "-", "--json", "--skip-git-repo-check",
            "--sandbox", "read-only",
            "-c", "model_reasoning_effort=\"low\"",
            "--model", "gpt-test",
        ], captured.ArgumentList.ToList());
        Assert.StartsWith(Path.GetTempPath(), captured.WorkingDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("redcompute-codex-generate-", captured.WorkingDirectory);
        Assert.True(wasEmpty);
        Assert.False(Directory.Exists(captured.WorkingDirectory));
    }

    [Fact]
    public void Disposing_a_removed_working_directory_is_safe()
    {
        using var directory = IsolatedWorkingDirectory.Create("redcompute-codex-generate-test");
        Directory.Delete(directory.Path);
        directory.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_locked_working_directory_preserves_the_generation_outcome(bool success)
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_root);
        var codexPath = Path.Combine(_root, "codex.exe");
        File.WriteAllText(codexPath, "fixture");
        var log = new List<string>();
        var service = new CodexSessionService(
            new CodexConfig { CodexPath = codexPath },
            DispatchProxy.Create<IJobTracker, NullJobTracker>(), new EmptyStore(), (message, _) => log.Add(message));
        FileStream? gate = null;
        string? workingDirectory = null;
        service.LaunchExecProcess = HostSeams.From(requested =>
        {
            workingDirectory = requested.WorkingDirectory;
            gate = File.Open(Path.Combine(workingDirectory, "locked.txt"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None);
            return StartOutputProcess(success
                ? "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"ok\"}}\n"
                : "{\"type\":\"turn.failed\",\"error\":{\"message\":\"model quota exceeded\"}}\n");
        });

        try
        {
            var result = await service.ExecuteGenerateAsync("hello", null, 10, CancellationToken.None);
            Assert.Equal(success, result.Success);
            Assert.Equal(success ? null : "model quota exceeded", result.Error);
            Assert.Equal(success ? "ok" : null, result.Text);
            Assert.True(Directory.Exists(workingDirectory));
            Assert.Contains(log, line => line.Contains("Could not remove temporary directory", StringComparison.Ordinal));
        }
        finally
        {
            gate?.Dispose();
            if (workingDirectory != null) Directory.Delete(workingDirectory, recursive: true);
        }
    }

    internal static Process StartOutputProcess(string output)
    {
        var fake = TestProcesses.WriteToStdout("RED_COMPUTE_TEST_OUTPUT", output);
        fake.CreateNoWindow = true;
        fake.UseShellExecute = false;
        fake.RedirectStandardInput = true;
        fake.RedirectStandardOutput = true;
        fake.RedirectStandardError = true;
        return Process.Start(fake)!;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    public class NullJobTracker : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    internal sealed class EmptyStore : ICodexSessionStore
    {
        public CodexSessionRecord? FindSession(string sessionId) => null;
        public CodexSessionRecord? FindSessionByJobId(Guid jobId) => null;
        public List<CodexSessionRecord> GetActiveSessions() => [];
        public List<CodexSessionRecord> GetSessionsWithStopReason(string status, string stopReason) => [];
        public List<CodexSessionRecord> GetSessionsWithoutJobs() => [];
        public List<CodexSessionRecord> GetRecentSessions(HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false) => [];
        public void SaveSession(CodexSessionRecord record) { }
        public void DismissSession(string sessionId) { }
        public void AddMessage(CodexMessageRecord message) { }
        public void AddMessages(List<CodexMessageRecord> messages) { }
        public List<CodexMessageRecord> GetMessages(string sessionId, int limit = 50_000) => [];
        public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds) => [];
    }
}
