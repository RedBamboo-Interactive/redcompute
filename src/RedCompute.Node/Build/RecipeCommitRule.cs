using System.Diagnostics;
using RedCompute.NodeLink;

namespace RedCompute.Node.Build;

/// <summary>
/// The recipe commit rule: a run names the commit of the recipe repository it expects, and the node refuses unless that
/// checkout is clean, its HEAD is exactly that commit and the commit is reachable from <c>origin/main</c>.
/// <para>
/// The reachability check is <b>fetch-free</b>: it reads the local remote-tracking ref <c>refs/remotes/origin/main</c>
/// (<c>git merge-base --is-ancestor</c>) and never contacts the network. A checkout whose tracking ref is stale refuses a
/// newer commit (the safe direction); the node's owner (or the recipe repository's own update step) fetches.
/// </para>
/// </summary>
public static class RecipeCommitRule
{
    public const string MainRef = "refs/remotes/origin/main";
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    public static async Task CheckAsync(string repoPath, string expectedCommit, CancellationToken ct, string git = "git")
    {
        if (!BuildRuntimeProtocol.IsCommitSha(expectedCommit))
            throw new BuildRuntimeException("invalid_request", "expectedCommit is a lower-case 40-character commit SHA.", 400);
        var status = await RunAsync(git, repoPath, ["status", "--porcelain=v1", "--untracked-files=normal"], ct);
        if (status.ExitCode != 0)
            throw new BuildRuntimeException("recipe_repo_unreadable", "The recipe repository is not a readable git checkout.");
        if (status.Output.Trim().Length > 0)
            throw new BuildRuntimeException("recipe_repo_dirty", "The recipe repository has uncommitted or untracked changes.");
        var head = await RunAsync(git, repoPath, ["rev-parse", "--verify", "HEAD^{commit}"], ct);
        if (head.ExitCode != 0) throw new BuildRuntimeException("recipe_repo_unreadable", "The recipe repository has no HEAD commit.");
        if (!string.Equals(head.Output.Trim(), expectedCommit, StringComparison.Ordinal))
            throw new BuildRuntimeException("recipe_commit_mismatch", "The recipe repository is not at the expected commit.");
        var main = await RunAsync(git, repoPath, ["rev-parse", "--verify", "--quiet", MainRef + "^{commit}"], ct);
        if (main.ExitCode != 0)
            throw new BuildRuntimeException("recipe_origin_main_unknown", "The recipe repository has no origin/main tracking ref; fetch it on the node.");
        var ancestor = await RunAsync(git, repoPath, ["merge-base", "--is-ancestor", expectedCommit, MainRef], ct);
        if (ancestor.ExitCode == 1)
            throw new BuildRuntimeException("recipe_commit_not_on_main", "The expected commit is not reachable from origin/main.");
        if (ancestor.ExitCode != 0)
            throw new BuildRuntimeException("recipe_repo_unreadable", "git could not compare the commit with origin/main.");
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string git, string repo, string[] arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        try
        {
            using var process = Process.Start(start) ?? throw new BuildRuntimeException("git_unavailable", "git did not start.");
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(GitTimeout);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                return (process.ExitCode, await output);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                throw new BuildRuntimeException("git_timeout", "git did not answer in time.");
            }
            finally
            {
                _ = error.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new BuildRuntimeException("git_unavailable", "git is not installed on this node.");
        }
    }
}
