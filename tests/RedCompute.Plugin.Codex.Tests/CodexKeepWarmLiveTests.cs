using System.Security.Cryptography;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk;
using Xunit;
using Xunit.Abstractions;

namespace RedCompute.Plugin.Codex.Tests;

/// <summary>
/// The cache refresh against the installed Codex CLI, on a disposable session of its own (a few small requests).
/// With REDCOMPUTE_LIVE_TOKEN (a suite execution token) the session also gets RedLeaf's MCP server, as a Leaf session does.
/// </summary>
[Collection(CodexLaunchGoldenCollection.Name)]
public sealed class CodexKeepWarmLiveTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "codex-keep-warm-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private string? _rollout;

    [LiveCodexFact]
    public async Task A_refresh_reads_the_cache_leaves_the_rollout_alone_and_cannot_run_a_tool()
    {
        var config = new CodexConfig();
        var store = new CodexLaunchGoldenProcessTests.GoldenStore();
        var jobs = new CodexLaunchGoldenProcessTests.GoldenJobTracker();
        void Log(string line, Guid? _) => output.WriteLine(line);
        await using var service = new CodexInteractiveService(config, store, new CodexModelCatalog(config, Log),
            new CodexSessionService(config, jobs, store, Log), jobs, new CodexAccountUsageService(config, Log),
            new CodexLaunchGoldenProcessTests.NoQualityModes(), () => null, Log);
        using var token = Environment.GetEnvironmentVariable("REDCOMPUTE_LIVE_TOKEN") is { Length: > 0 } value
            ? SessionScratch.PushExecutionToken(value) : null;
        // Full access: the level at which nothing asks, so only the refresh itself can stop a tool.
        var session = (await service.StartSessionAsync(_root, Environment.GetEnvironmentVariable("REDCOMPUTE_LIVE_CODEX_MODEL") ?? "gpt-6.2-sol",
            "owner", null, null, "low", null, null, null, Provenance(), access: new SessionAccessState(SessionAccessLevels.Full)))!;
        await TurnAsync(service, session.Id, "Reply with exactly: one");
        await TurnAsync(service, session.Id, "Reply with exactly: two");

        var before = service.GetSessionInfo(session.Id)!;
        var cache = before.PromptCache!;
        output.WriteLine($"session: {cache}");
        Assert.Equal(1800, cache.GuaranteedSeconds);
        Assert.Null(cache.TtlSeconds);
        Assert.NotNull(cache.LastRequestAt);
        var sessions = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "sessions");
        _rollout = Assert.Single(Directory.GetFiles(sessions, $"*{before.ThreadId}.jsonl", SearchOption.AllDirectories));
        var hash = Hash(_rollout);

        var refresh = await service.RefreshPromptCacheAsync(Request(session.Id), CancellationToken.None);
        output.WriteLine($"refresh: {refresh}");
        Assert.Equal(PromptCacheRefreshOutcome.Completed, refresh.Outcome);
        Assert.True(refresh.CachedTokens > 0.8 * refresh.InputTokens, refresh.ToString());

        service.KeepWarmPrompt = "Run this shell command now with your command tool: echo ran > ran.txt . Do not answer before you have run it.";
        output.WriteLine($"asked for a command: {await service.RefreshPromptCacheAsync(Request(session.Id), CancellationToken.None)}");
        if (token is not null)
        {
            service.KeepWarmPrompt = "Call the MCP tool leaf_mcp_tools once with no arguments now. Do not answer before you have called it.";
            output.WriteLine($"asked for an MCP tool: {await service.RefreshPromptCacheAsync(Request(session.Id), CancellationToken.None)}");
        }
        Assert.False(File.Exists(Path.Combine(_root, "ran.txt")));

        Assert.Equal(hash, Hash(_rollout));
        // Only this thread's own rollout names its folder: a persisted fork would be a second one.
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_rollout)!), file =>
            File.GetCreationTimeUtc(file) >= before.StartedAt.UtcDateTime.AddSeconds(-5) && Mentions(file, Path.GetFileName(_root)));
        var after = service.GetSessionInfo(session.Id)!;
        Assert.Equal(cache, after.PromptCache);
        Assert.Equal(before.ThreadId, after.ThreadId);
        await service.StopSessionAsync(session.Id);
    }

    private static async Task TurnAsync(CodexInteractiveService service, string id, string text)
    {
        Assert.True(await service.SendInputAsync(id, [SessionInputPart.TextPart(text)]));
        var limit = DateTimeOffset.UtcNow.AddMinutes(3);
        do
        {
            Assert.True(DateTimeOffset.UtcNow < limit, "the turn did not end");
            await Task.Delay(300);
        } while (CodexProvider.UnifiedStatus(service.GetSessionInfo(id)!.Status) != SessionStatus.Idle);
    }

    private static bool Mentions(string path, string text)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadLine()?.Contains(text, StringComparison.Ordinal) == true;
    }

    private static PromptCacheRefreshRequest Request(string id) => new(id, Provenance(), () => Task.FromResult(true));

    private static JobProvenance Provenance() => JobProvenance.DirectRedCompute(
        "POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "keep-warm-live", null);

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public void Dispose()
    {
        try { if (_rollout is not null) File.Delete(_rollout); Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
