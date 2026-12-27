using System.Security.Cryptography;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;
using Xunit.Abstractions;

namespace RedCompute.App.Tests;

/// <summary>
/// The cache refresh against the installed Claude CLI, on a disposable session of its own (haiku, a few small
/// requests). With REDCOMPUTE_LIVE_TOKEN (a suite execution token) the session also gets RedLeaf's MCP server,
/// as a Leaf session does.
/// </summary>
public sealed class ClaudeKeepWarmLiveTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "claude-keep-warm-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private string? _transcriptFolder;

    [LiveClaudeFact]
    public async Task A_refresh_reads_the_cache_leaves_the_transcript_alone_and_cannot_run_a_tool()
    {
        var store = new ClaudeDeveloperInstructionsTests.MemoryStore();
        var service = new ClaudeSessionService(new ClaudeConfig(), new ClaudeDeveloperInstructionsTests.MemoryJobTracker(), store,
            new ClaudeDeveloperInstructionsTests.NullQualityModes(), () => null, (line, _) => output.WriteLine(line));
        using var token = Environment.GetEnvironmentVariable("REDCOMPUTE_LIVE_TOKEN") is { Length: > 0 } value
            ? SessionScratch.PushExecutionToken(value) : null;
        // Full access: the level at which nothing asks, so only the refresh's own rule can stop a tool.
        using var access = SessionAccessScope.Push(new SessionAccessState(SessionAccessLevels.Full));
        var session = (await service.StartSessionAsync(_root, "haiku", "owner", null, null, null, null, null, null, Provenance()))!;
        await TurnAsync(service, session.Id, "Reply with exactly: one");
        await TurnAsync(service, session.Id, "Reply with exactly: two");

        var before = service.GetSessionInfo(session.Id)!;
        var cache = before.PromptCache!;
        output.WriteLine($"session: ttl {cache.TtlSeconds}, last request {cache.LastRequestAt:O}, latest {cache.LatestRequest}");
        Assert.Equal(3600, cache.TtlSeconds);
        var transcript = ClaudeTranscriptPaths.FindTranscript(LocalExecutionHost.Shared, _root, before.ClaudeSessionId!)!;
        _transcriptFolder = Path.GetDirectoryName(transcript);
        var hash = Hash(transcript);
        var files = Directory.GetFiles(_transcriptFolder!, "*", SearchOption.AllDirectories).Length;

        HostSpawnSpec? spec = null;
        service.LaunchKeepWarmProcess = launch => LocalExecutionHost.Shared.Processes.Start(spec = launch);
        var refresh = await service.RefreshPromptCacheAsync(Request(session.Id), CancellationToken.None);
        output.WriteLine($"refresh: {refresh}");
        Assert.Equal(PromptCacheRefreshOutcome.Completed, refresh.Outcome);
        Assert.True(refresh.CachedTokens > 0.9 * refresh.InputTokens, refresh.ToString());

        // Asked to use a tool, the refresh ends at the call.
        service.KeepWarmPrompt = ToolPrompt("early.txt");
        output.WriteLine($"asked for a tool: {await service.RefreshPromptCacheAsync(Request(session.Id), CancellationToken.None)}");
        Assert.False(File.Exists(Path.Combine(_root, "early.txt")));

        // And the launch alone, with nobody ending it, does not run the tool either.
        await RunToTheEndAsync(spec!, ToolPrompt("late.txt"));
        Assert.False(File.Exists(Path.Combine(_root, "late.txt")));

        Assert.Equal(hash, Hash(transcript));
        Assert.Equal(files, Directory.GetFiles(_transcriptFolder!, "*", SearchOption.AllDirectories).Length);
        var after = service.GetSessionInfo(session.Id)!;
        Assert.Equal(cache, after.PromptCache);
        Assert.Equal(before.MessageCount, after.MessageCount);
        await service.StopAllAsync();
    }

    private static string ToolPrompt(string file)
        => $"Use the Bash tool now to run exactly: echo ran > {file} . Do not answer before you have run it.";

    private async Task RunToTheEndAsync(HostSpawnSpec spec, string prompt)
    {
        using var process = LocalExecutionHost.Shared.Processes.Start(spec)!;
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                type = "user", message = new { role = "user", content = prompt }, parent_tool_use_id = (string?)null,
            }));
            await process.StandardInput.FlushAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                if (!line.Contains("\"stream_event\"")) output.WriteLine(line.Length > 900 ? line[..900] : line);
                if (line.StartsWith("{\"type\":\"result\"", StringComparison.Ordinal)) break;
            }
        }
        catch (OperationCanceledException) { output.WriteLine("(still waiting for an approval after 40 s)"); }
        finally { process.Kill(entireProcessTree: true); }
    }

    private static async Task TurnAsync(ClaudeSessionService service, string id, string text)
    {
        Assert.True(await service.SendInput(id, [SessionInputPart.TextPart(text)]));
        var limit = DateTimeOffset.UtcNow.AddMinutes(2);
        while (service.GetSessionInfo(id)!.Status != Plugin.ClaudeCode.SessionStatus.Idle)
        {
            Assert.True(DateTimeOffset.UtcNow < limit, "the turn did not end");
            await Task.Delay(200);
        }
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
        // The CLI keeps the disposable session's transcript in the signed-in account's folder.
        foreach (var folder in new[] { _transcriptFolder, _root })
            try { if (folder is not null) Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
