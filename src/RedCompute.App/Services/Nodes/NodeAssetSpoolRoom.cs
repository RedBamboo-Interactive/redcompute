using System.Collections.Concurrent;
using System.IO;

namespace RedCompute.App.Services.Nodes;

/// <summary>
/// Room on the volume of RedCompute's node asset spool (S8 large media M5): a whole read or write is spooled to a file
/// there before it is answered or sent, so before its body is read each transfer reserves its bytes, and a transfer that
/// would leave the volume under its floor is refused unread (507 <c>compute_spool_full</c>). One instance per spool folder
/// in the process (<see cref="For"/>): every node and every slot draws from it. A reservation counts only what it has not
/// written yet (<see cref="Reservation.Wrote"/>): what it wrote is already gone from the volume's free space. A reservation
/// is released when disposed, whatever ended the transfer; the spool file itself is deleted on close.
/// </summary>
public sealed class NodeAssetSpoolRoom
{
    /// <summary>The floor's least value: free space never planned below 1 GiB.</summary>
    public const long MinimumFloorBytes = 1L << 30;

    /// <summary>The floor's share of the volume: 2%.</summary>
    public const int FloorPercent = 2;

    private static readonly ConcurrentDictionary<string, NodeAssetSpoolRoom> Shared =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly object _gate = new();
    private readonly HashSet<Reservation> _held = [];
    private readonly string _directory;
    private readonly Func<string, SpoolVolume?> _volume;

    /// <param name="directory">The spool folder (created when measured).</param>
    /// <param name="volume">Measures the folder's volume; null when it cannot (refused, never guessed). Tests inject it.</param>
    public NodeAssetSpoolRoom(string directory, Func<string, SpoolVolume?>? volume = null)
    {
        _directory = Path.GetFullPath(directory);
        _volume = volume ?? Measure;
    }

    /// <summary>The process's one room for <paramref name="directory"/>.</summary>
    public static NodeAssetSpoolRoom For(string directory)
        => Shared.GetOrAdd(Path.GetFullPath(directory), path => new NodeAssetSpoolRoom(path));

    /// <summary>Reservations held now.</summary>
    public int Held
    {
        get { lock (_gate) return _held.Count; }
    }

    /// <summary>Bytes reserved and not written yet, across every reservation.</summary>
    public long Outstanding
    {
        get { lock (_gate) return OutstandingLocked(); }
    }

    /// <summary>The floor for a volume of <paramref name="totalBytes"/>: the larger of 2% of it and 1 GiB.</summary>
    public static long FloorFor(long totalBytes) => Math.Max(totalBytes / 100 * FloorPercent, MinimumFloorBytes);

    /// <summary>
    /// Reserves <paramref name="bytes"/>, or null with the reason when the volume's free space, less what other transfers
    /// reserved and have not written yet, less these bytes, would fall under <see cref="FloorFor"/>; also null when the
    /// volume cannot be measured. The reason names sizes, never a file.
    /// </summary>
    public Reservation? TryReserve(long bytes, out string? problem)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate)
        {
            SpoolVolume? measured;
            try
            {
                measured = _volume(_directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
            {
                measured = null;
            }
            if (measured is not { TotalBytes: > 0 } volume)
            {
                problem = "RedCompute could not measure the free space of its spool volume.";
                return null;
            }
            var floor = FloorFor(volume.TotalBytes);
            var outstanding = OutstandingLocked();
            // Each term is at most a volume's size or a file's (4 GiB): no overflow.
            if (volume.FreeBytes - outstanding - bytes < floor)
            {
                problem = $"RedCompute's spool volume has {volume.FreeBytes} bytes free, {outstanding} reserved by transfers in flight; "
                          + $"{bytes} more would leave less than its floor of {floor}.";
                return null;
            }
            var reservation = new Reservation(this, bytes);
            _held.Add(reservation);
            problem = null;
            return reservation;
        }
    }

    private long OutstandingLocked()
    {
        long sum = 0;
        foreach (var reservation in _held) sum += reservation.Unwritten;
        return sum;
    }

    private void Release(Reservation reservation)
    {
        lock (_gate) _held.Remove(reservation);
    }

    /// <summary>
    /// The filesystem that holds <paramref name="directory"/> itself (created first): its free space for this user and its
    /// size, asked of the OS for that directory, never matched from a list of drives or mount points by path prefix (a
    /// folder with another volume mounted on it, or a link to one, would otherwise be measured on its parent's figures).
    /// <list type="bullet">
    /// <item>Windows: <c>GetDiskFreeSpaceExW</c> on the directory, which answers for the volume mounted there, follows a
    /// symbolic link or junction to its target, and counts this user's quota.</item>
    /// <item>Elsewhere: <c>statvfs</c> on the directory (.NET's <see cref="DriveInfo"/> built on a path calls it on that
    /// path as given), which resolves links and mount points in the kernel.</item>
    /// </list>
    /// Any shape the OS refuses (a path past MAX_PATH where long paths are off, a share that is gone) measures null, and so
    /// does a filesystem that reports no size (a pseudo filesystem such as <c>/proc</c>): the room then refuses
    /// (<see cref="TryReserve"/>), never falling back to another volume's figures.
    /// </summary>
    internal static SpoolVolume? Measure(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows())
        {
            if (!GetDiskFreeSpaceExW(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
                    out var available, out var total, out _))
                return null;
            return Volume(available, total);
        }
        var filesystem = new DriveInfo(directory);
        return Volume((ulong)Math.Max(0, filesystem.AvailableFreeSpace), (ulong)Math.Max(0, filesystem.TotalSize));
    }

    private static SpoolVolume? Volume(ulong available, ulong total)
        => total == 0 ? null : new SpoolVolume((long)Math.Min(available, long.MaxValue), (long)Math.Min(total, long.MaxValue));

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong availableToCaller, out ulong totalToCaller, out ulong totalFree);

    /// <summary>One transfer's bytes on the spool volume, released once when disposed.</summary>
    public sealed class Reservation : IDisposable
    {
        private readonly NodeAssetSpoolRoom _room;
        private long _written;
        private int _released;

        internal Reservation(NodeAssetSpoolRoom room, long bytes)
        {
            _room = room;
            Bytes = bytes;
        }

        public long Bytes { get; }

        /// <summary>What it reserved and has not written yet.</summary>
        public long Unwritten => Math.Max(0, Bytes - Volatile.Read(ref _written));

        /// <summary><paramref name="bytes"/> reached the spool file (no longer free on the volume, no longer counted here).</summary>
        public void Wrote(long bytes) => Interlocked.Add(ref _written, bytes);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) _room.Release(this);
        }
    }
}

/// <summary>A volume's free space (for this user) and size, in bytes.</summary>
public sealed record SpoolVolume(long FreeBytes, long TotalBytes);
