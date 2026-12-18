using System.Diagnostics;
using RedCompute.Core.Storage;
using Xunit;
using Xunit.Abstractions;

namespace RedCompute.App.Tests;

/// <summary>
/// One test per error Windows was measured to give while another handle holds a file (see <see cref="TransientFileLocks"/>):
/// each first pins the raw error, so a Windows that answers otherwise shows here, then shows the helper waiting the hold out.
/// </summary>
public sealed class TransientFileLocksTests(ITestOutputHelper output) : IDisposable
{
    /// <summary>
    /// The retry budget these tests give the helper. The helper's deadline counts from its first call, so on a machine under load the wait for
    /// the holder (or the first attempt itself, starved of CPU) could use up <see cref="TransientFileLocks.SmallFile"/> before the file is
    /// released. What is pinned here is the order (fail, release, succeed), not how long a scheduler takes, so the budget is far beyond any stall.
    /// </summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int UnableToRemoveReplaced = unchecked((int)0x80070497);

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "transient-file-locks-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A scanner on its own thread: holds <paramref name="path"/> with <paramref name="share"/> until <paramref name="release"/> is set.</summary>
    private static Thread Hold(string path, FileShare share, ManualResetEventSlim release, Action? onClosed = null)
    {
        using var held = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, share))
            {
                held.Set();
                release.Wait();
            }
            onClosed?.Invoke();
        }) { IsBackground = true };
        holder.Start();
        held.Wait();
        return holder;
    }

    /// <summary>
    /// Holds <paramref name="path"/> until the first attempt of <paramref name="operation"/> has failed, then has the holder close its handle
    /// before that failure reaches the retry helper, so the next attempt finds the file free. No timer or thread-pool continuation is in the
    /// path: the release depends on the attempts alone, so a starved scheduler cannot push it past the helper's budget.
    /// </summary>
    private void RetriedWhileHeldUntilFirstFailure(string path, FileShare share, Action operation)
    {
        using var release = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        var clock = Stopwatch.StartNew();
        var attempts = new List<(TimeSpan At, int? HResult)>();
        TimeSpan releaseSignalledAt = default;
        TimeSpan handleClosedAt = default;
        var holder = Hold(path, share, release, () =>
        {
            handleClosedAt = clock.Elapsed;
            closed.Set();
        });
        var retryStartedAt = clock.Elapsed;
        try
        {
            TransientFileLocks.Retry(() =>
            {
                var attemptedAt = clock.Elapsed;
                try
                {
                    operation();
                    attempts.Add((attemptedAt, null));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    attempts.Add((attemptedAt, error.HResult));
                    if (attempts.Count == 1)
                    {
                        releaseSignalledAt = clock.Elapsed;
                        release.Set();
                        if (!closed.Wait(TimeSpan.FromSeconds(30)))
                            Assert.Fail("The holder thread did not close its handle within 30 s of the release signal.");
                    }
                    throw;
                }
            }, Budget);
        }
        finally
        {
            var retryEndedAt = clock.Elapsed;
            release.Set(); // never leave the holder waiting if the retry ended without a failed attempt
            holder.Join();

            output.WriteLine($"Retry from {retryStartedAt.TotalMilliseconds:F1} to {retryEndedAt.TotalMilliseconds:F1} ms. Release signalled at {releaseSignalledAt.TotalMilliseconds:F1} ms, handle closed by {handleClosedAt.TotalMilliseconds:F1} ms.");
            foreach (var attempt in attempts)
            {
                var result = attempt.HResult is { } hresult ? $"HRESULT 0x{hresult:X8}" : "success";
                output.WriteLine($"Attempt at {attempt.At.TotalMilliseconds:F1} ms: {result}");
            }
        }
        Assert.True(attempts.Count >= 2, $"{attempts.Count} attempts");
        Assert.NotNull(attempts[0].HResult);
        Assert.Null(attempts[^1].HResult);
    }

    private static int RawHResult(string path, FileShare share, Action operation)
    {
        using var release = new ManualResetEventSlim();
        var holder = Hold(path, share, release);
        try { return Assert.ThrowsAny<IOException>(operation).HResult; }
        finally
        {
            release.Set();
            holder.Join();
        }
    }

    private (string Temp, string Target, string Backup) Files(bool withBackup = false)
    {
        var target = Path.Combine(_root, "state.json");
        File.WriteAllText(target, "old");
        File.WriteAllText(target + ".tmp", "new");
        if (withBackup) File.WriteAllText(target + ".bak", "older");
        return (target + ".tmp", target, target + ".bak");
    }

    [Fact]
    public void Access_denied_a_move_over_a_held_destination_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return; // only Windows refuses to rename over a file another handle holds
        var (temp, target, _) = Files();
        // Access denied even when the holder shares everything: MoveFileEx never replaces an open file.
        var unauthorized = Assert.Throws<UnauthorizedAccessException>(() =>
        {
            using var release = new ManualResetEventSlim();
            var holder = Hold(target, FileShare.ReadWrite | FileShare.Delete, release);
            try { File.Move(temp, target, overwrite: true); }
            finally
            {
                release.Set();
                holder.Join();
            }
        });
        Assert.Equal(AccessDenied, unauthorized.HResult);

        RetriedWhileHeldUntilFirstFailure(target, FileShare.Read, () => File.Move(temp, target, overwrite: true));

        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void A_sharing_violation_a_move_of_a_held_source_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (temp, target, _) = Files();
        Assert.Equal(SharingViolation, RawHResult(temp, FileShare.Read, () => File.Move(temp, target, overwrite: true)));

        RetriedWhileHeldUntilFirstFailure(temp, FileShare.Read, () => File.Move(temp, target, overwrite: true));

        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void A_sharing_violation_a_replace_of_a_held_destination_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (temp, target, backup) = Files();
        Assert.Equal(SharingViolation, RawHResult(target, FileShare.Read, () => File.Replace(temp, target, backup, ignoreMetadataErrors: true)));
        Assert.Equal("old", File.ReadAllText(target)); // nothing moved

        RetriedWhileHeldUntilFirstFailure(target, FileShare.Read, () => File.Replace(temp, target, backup, ignoreMetadataErrors: true));

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(backup));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void Unable_to_remove_replaced_a_replace_whose_backup_is_held_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (temp, target, backup) = Files(withBackup: true);
        // Whatever the holder shares (here everything), a held backup fails the replace with ERROR_UNABLE_TO_REMOVE_REPLACED ...
        Assert.Equal(UnableToRemoveReplaced,
            RawHResult(backup, FileShare.ReadWrite | FileShare.Delete, () => File.Replace(temp, target, backup, ignoreMetadataErrors: true)));
        // ... and leaves all three files as they were, so trying again is safe.
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal("new", File.ReadAllText(temp));
        Assert.Equal("older", File.ReadAllText(backup));

        RetriedWhileHeldUntilFirstFailure(backup, FileShare.Read, () => File.Replace(temp, target, backup, ignoreMetadataErrors: true));

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(backup));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void A_replace_retries_after_the_held_backup_is_closed_before_the_next_attempt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (temp, target, backup) = Files(withBackup: true);
        using var held = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read);
        var clock = Stopwatch.StartNew();
        int? firstHResult = null;
        TimeSpan? handleClosedAt = null;
        var attempts = 0;
        try
        {
            TransientFileLocks.Retry(() =>
            {
                attempts++;
                try
                {
                    File.Replace(temp, target, backup, ignoreMetadataErrors: true);
                }
                catch (IOException error) when (attempts == 1)
                {
                    firstHResult = error.HResult;
                    // Dispose synchronously before the retry helper observes the first failure.
                    held.Dispose();
                    handleClosedAt = clock.Elapsed;
                    throw;
                }
            }, Budget);
        }
        finally
        {
            output.WriteLine($"First HRESULT 0x{firstHResult:X8}, backup handle closed at {handleClosedAt?.TotalMilliseconds:F1} ms, {attempts} attempts.");
        }

        Assert.Equal(UnableToRemoveReplaced, firstHResult);
        Assert.Equal(2, attempts);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(backup));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void Any_other_error_stands_at_once()
    {
        var missing = Path.Combine(_root, "missing.tmp");
        var calls = 0;
        var clock = Stopwatch.StartNew();
        Assert.Throws<FileNotFoundException>(() => TransientFileLocks.Retry(() =>
        {
            calls++;
            File.Move(missing, Path.Combine(_root, "target"), overwrite: true);
        }, TransientFileLocks.SmallFile));
        Assert.Equal(1, calls);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), clock.Elapsed.ToString());
    }

    [Fact]
    public void A_held_error_stands_at_once_off_Windows_and_after_the_budget_on_it()
    {
        var calls = 0;
        var clock = Stopwatch.StartNew();
        Assert.Throws<UnauthorizedAccessException>(() => TransientFileLocks.Retry(() =>
        {
            calls++;
            throw new UnauthorizedAccessException("held");
        }, TimeSpan.FromMilliseconds(200)));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(calls > 1, $"{calls} calls");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
        }
        else Assert.Equal(1, calls);
    }
}
