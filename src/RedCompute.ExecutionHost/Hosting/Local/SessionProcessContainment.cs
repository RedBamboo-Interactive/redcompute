using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RedCompute.Core.Storage;

namespace RedCompute.PluginSdk.Hosting.Local;

/// <summary>
/// Makes a session's whole process tree die with the session. A PPID walk (<see
/// cref="Process.Kill(bool)"/>, the harness's TaskStop) cannot find a process whose launching shell
/// already exited: <c>nohup x &amp;</c>, <c>(x &amp;)</c>, <c>start /b</c> and <c>Start-Process</c>
/// from a foreground tool call all return at once and leave the server parented to a dead PID
/// (proven 2026-11-12, memory/artifacts/7e8aa955). So every session root goes into its own Windows
/// Job Object, which every descendant inherits however it detaches, with kill-on-close so a
/// RedCompute crash takes the tree down too.
/// <para>
/// Some processes start outside every job anyway: Windows activates a packaged app (the Store
/// PowerShell 7 that the agent's PowerShell tool runs) outside its caller's job, and everything it
/// starts follows it out. So the tree also tracks descendants by parentage. Every member and every
/// tracked descendant has its handle held from first sighting until its exit has been examined, so
/// its PID cannot be reused in between: a live process whose parent PID is a tracked process and
/// which was created after it is provably its child. Scans run every 100 ms for a few seconds after
/// any job activity (a tool call starts a member), then every 2 s. These escapees are written to a
/// ledger for a restart and reaped with the tree.
/// </para>
/// <para>
/// The root's exit is the end of the session, whatever caused it: stop, park, forced interrupt,
/// rollback, the CLI exiting on its own. A server meant to outlive its session must be started
/// through RedCompute's long-lived process registry, outside every session job; <see
/// cref="IsProtected"/> lets that registry also shield an adopted escapee.
/// </para>
/// <para>
/// Internal to node zero's execution host: everything else reaches it through
/// <see cref="IHostProcesses"/> (<see cref="ContainmentMode.Session"/> launches, identity kills) and
/// <see cref="IHostContainment"/>.
/// </para>
/// </summary>
internal static class SessionProcessContainment
{
    private static readonly ConcurrentDictionary<nuint, ContainedProcessTree> Trees = new();
    private static readonly object PortGate = new();
    private static SafeFileHandle? _port;
    private static Thread? _scanner;
    private static long _nextKey;
    private static long _ticks;
    private static int _scanning;
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(100);
    private const int ColdScanEveryTicks = 20;

    /// <summary>Diagnostics sink; RedCompute points it at its log.</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>
    /// True when (pid, creation time UTC ticks) is a registered long-lived process that a reap
    /// must leave alone.
    /// </summary>
    public static Func<int, long, bool>? IsProtected { get; set; }

    /// <summary>Where escapee ledgers survive a RedCompute restart.</summary>
    public static string LedgerDirectory { get; set; } = ComputeStorage.Current.SessionProcesses;

    /// <summary>
    /// <see cref="Process.Start(ProcessStartInfo)"/>, then contain the new process. Containment
    /// failing never fails the launch: the session runs exactly as it did before this existed.
    /// </summary>
    public static Process? Start(ProcessStartInfo startInfo, string owner) => Start(startInfo, owner, null);

    internal static Process? Start(ProcessStartInfo startInfo, string owner, Action? onReaped,
        Action<bool>? onExitConfirmed = null)
    {
        if (OperatingSystem.IsLinux())
            return SessionScopes.Start(startInfo, owner, onExitConfirmed is null ? onReaped : UnconfirmedExit);
        var process = Process.Start(startInfo);
        if (process is null) return null;
        var tree = Contain(process, owner, onReaped);
        if (tree is null)
        {
            if (onReaped is not null || onExitConfirmed is not null)
                ObserveRootExit(process, _ => UnconfirmedExit());
        }
        else if (onExitConfirmed is not null)
        {
            tree.ReportExitConfirmation(onExitConfirmed);
        }
        return process;

        void UnconfirmedExit()
        {
            try { onReaped?.Invoke(); }
            finally { onExitConfirmed?.Invoke(false); }
        }
    }

    /// <summary>
    /// Runs <paramref name="onExit"/> once the root has exited, on a Process of its own so it fires whether or not the
    /// provider still holds its wrapper. The exit code is the started process's, null when it can no longer be read.
    /// </summary>
    internal static void ObserveRootExit(Process process, Action<int?> onExit)
    {
        int? ExitCodeOrNull()
        {
            try { return process.ExitCode; }
            catch (Exception) { return null; }
        }
        try
        {
            var observer = Process.GetProcessById(process.Id);
            observer.Exited += (_, _) =>
            {
                try { onExit(ExitCodeOrNull()); }
                finally { observer.Dispose(); }
            };
            observer.EnableRaisingEvents = true;
        }
        catch (ArgumentException) when (process.HasExited) { onExit(ExitCodeOrNull()); }
    }

    /// <summary>Contain an already started root. Null off Windows or when the OS refuses.</summary>
    public static ContainedProcessTree? Contain(Process root, string owner) => Contain(root, owner, null);

    private static ContainedProcessTree? Contain(Process root, string owner, Action? onReaped)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return ContainCore(root, owner, keepLedger: null, onReaped);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"[Containment] Could not contain {owner} PID {SafeId(root)}: {ex.Message}");
            return null;
        }
    }

    /// <summary>True when a live session job holds this process.</summary>
    public static bool IsSessionMember(int pid)
        => OperatingSystem.IsLinux()
            ? SessionScopes.IsMember(pid)
            : OperatingSystem.IsWindows() && Trees.Values.Any(tree => !tree.IsKept && tree.Contains(pid));

    /// <summary>The live contained tree whose root is this PID, if any.</summary>
    public static IContainedTree? FindByRoot(int rootPid)
        => OperatingSystem.IsLinux()
            ? SessionScopes.FindByRoot(rootPid)
            : Trees.Values.FirstOrDefault(tree => tree.RootPid == rootPid && !tree.IsReaped);

    /// <summary>
    /// Boot: reap the escapees a previous RedCompute recorded. Its jobs closed with it, so their
    /// members are already gone; only processes matching a recorded identity exactly are killed.
    /// </summary>
    public static int SweepLedgers()
    {
        // Linux: the session scopes an earlier RedCompute left (they outlive it, so they are reaped here).
        if (OperatingSystem.IsLinux()) return SessionScopes.Sweep();
        if (!OperatingSystem.IsWindows() || !Directory.Exists(LedgerDirectory)) return 0;
        var killed = 0;
        foreach (var file in Directory.EnumerateFiles(LedgerDirectory, "*.json"))
        {
            try
            {
                var ledger = JsonSerializer.Deserialize<EscapeeLedger>(File.ReadAllText(file));
                if (ledger is not null && ledger.WriterPid == Writer.Pid && ledger.WriterCreatedUtcTicks == Writer.CreatedUtcTicks)
                    continue;
                if (ledger is not null)
                    foreach (var escapee in ledger.Escapees)
                        if (KillIdentity(escapee.Pid, escapee.CreatedUtcTicks, ledger.Owner)) killed++;
                File.Delete(file);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[Containment] Ledger {Path.GetFileName(file)} unreadable: {ex.Message}");
            }
        }
        if (killed > 0) Log?.Invoke($"[Containment] Boot sweep reaped {killed} escaped process tree(s)");
        return killed;
    }

    /// <summary>The process creation time as UTC ticks, the identity the reaper and registry share.</summary>
    public static long CreationUtcTicks(Process process)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? Native.CreationTicks(process.SafeHandle)
                : process.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Keep a deliberately long-lived tree: its own job without kill-on-close, tracked by parentage
    /// like a session, but never reaped when its root exits (a launcher that returns at once is
    /// normal). Every live identity is written to <paramref name="ledgerPath"/>, so a later
    /// RedCompute can <see cref="Resume"/> it. It ends only through <see cref="ContainedProcessTree.Stop"/>
    /// or <see cref="ContainedProcessTree.Reap"/>.
    /// </summary>
    public static ContainedProcessTree? Keep(Process root, string owner, string ledgerPath)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return ContainCore(root, owner, ledgerPath);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"[Containment] Could not keep {owner} PID {SafeId(root)}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Resume a kept tree after a restart from the identities its owner recorded (its root) and its
    /// ledger: only processes whose PID and creation time both still match are taken back, then what
    /// provably descends from them. Null when none of them is alive. The root counts even when the
    /// ledger does not name it: until 2026-12-30 a resume left a ledger naming a single process.
    /// </summary>
    public static ContainedProcessTree? Resume(string owner, string ledgerPath, IEnumerable<(int Pid, long CreatedUtcTicks)> identities)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return ResumeCore(owner, ledgerPath, identities.Concat(LedgerIdentities(owner, ledgerPath)).Distinct());
        }
        catch (Exception ex)
        {
            Log?.Invoke($"[Containment] Could not resume {owner}: {ex.Message}");
            return null;
        }
    }

    private static IEnumerable<(int Pid, long CreatedUtcTicks)> LedgerIdentities(string owner, string ledgerPath)
    {
        if (!File.Exists(ledgerPath)) return [];
        try
        {
            return JsonSerializer.Deserialize<EscapeeLedger>(File.ReadAllText(ledgerPath))?.Escapees
                .Select(entry => (entry.Pid, entry.CreatedUtcTicks)).ToArray() ?? [];
        }
        catch (Exception ex)
        {
            Log?.Invoke($"[Containment] Could not read the ledger of {owner} ({Path.GetFileName(ledgerPath)}): {ex.Message}");
            return [];
        }
    }

    [SupportedOSPlatform("windows")]
    private static ContainedProcessTree? ResumeCore(string owner, string ledgerPath, IEnumerable<(int Pid, long CreatedUtcTicks)> identities)
    {
        var alive = new List<(int Pid, IntPtr Handle, long Created)>();
        foreach (var (pid, created) in identities)
        {
            var handle = Native.OpenForIdentity(pid);
            if (handle == IntPtr.Zero) continue;
            if (!Native.HasExited(handle) && Native.Times(handle).Created == created) alive.Add((pid, handle, created));
            else Native.Close(handle);
        }
        if (alive.Count == 0)
        {
            try { File.Delete(ledgerPath); } catch { }
            return null;
        }

        var port = EnsurePort();
        var job = Native.CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception();
        var key = (nuint)Interlocked.Increment(ref _nextKey);
        var tree = new ContainedProcessTree(job, key, owner, alive[0].Pid, alive[0].Created, ledgerPath);
        Native.AssociatePort(job, port, key);
        // Every process is tracked before the first one joins the job: joining rewrites the ledger with what is tracked,
        // and a ledger naming only some of them loses the others at the next restart (2026-12-30).
        foreach (var (pid, handle, created) in alive) tree.Seed(pid, handle, created, member: false);
        foreach (var (pid, _, _) in alive)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (Native.AssignProcessToJobObject(job, process.SafeHandle)) tree.OnMemberAdded(pid);
            }
            catch { }
        }
        // Only now visible to the scanner, which releases handles: until here each one kept its PID from being reused.
        Trees[key] = tree;
        tree.Scan(Native.Snapshot());
        tree.PersistLedger();
        Log?.Invoke($"[Containment] Resumed {owner}: {alive.Count} live process(es)");
        return tree;
    }

    [SupportedOSPlatform("windows")]
    private static ContainedProcessTree ContainCore(Process root, string owner, string? keepLedger, Action? onReaped = null)
    {
        var rootHandle = root.SafeHandle;
        var rootCreated = Native.CreationTicks(rootHandle);
        if (rootCreated <= 0) throw new Win32Exception("Could not determine session root creation time.");
        var port = EnsurePort();
        var job = Native.CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception();
        var key = (nuint)Interlocked.Increment(ref _nextKey);
        var tree = new ContainedProcessTree(job, key, owner, root.Id, rootCreated, keepLedger);
        if (onReaped is not null) tree.Reaped += _ => onReaped();
        try
        {
            // A session dies with RedCompute; a kept server must not.
            if (keepLedger is null) Native.SetKillOnClose(job);
            Native.AssociatePort(job, port, key);
            Trees[key] = tree;
            tree.AssignRoot(rootHandle);
            // A child the root spawned before assignment is not a member; adopt it by ancestry.
            tree.Scan(Native.Snapshot());
        }
        catch
        {
            Trees.TryRemove(key, out _);
            tree.Abandon();
            throw;
        }
        return tree;
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle EnsurePort()
    {
        lock (PortGate)
        {
            if (_port is not null) return _port;
            var port = Native.CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
            if (port.IsInvalid) throw new Win32Exception();
            var thread = new Thread(() => Pump(port)) { IsBackground = true, Name = "Session process containment" };
            thread.Start();
            // Its own thread, not the thread pool: a starved pool would delay scans past the life of
            // a short-lived packaged pwsh, and its children would then be unprovable.
            _scanner = new Thread(() =>
            {
                while (true)
                {
                    Thread.Sleep(ScanInterval);
                    ScanTick();
                }
            }) { IsBackground = true, Name = "Session process scan" };
            _scanner.Start();
            _port = port;
            return port;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Pump(SafeFileHandle port)
    {
        while (true)
        {
            if (!Native.GetQueuedCompletionStatus(port, out var message, out var key, out var overlapped, uint.MaxValue))
            {
                if (port.IsClosed) return;
                continue;
            }
            if (!Trees.TryGetValue(key, out var tree)) continue;
            var pid = unchecked((int)overlapped.ToInt64());
            try
            {
                switch (message)
                {
                    case Native.MsgNewProcess: tree.OnMemberAdded(pid); break;
                    case Native.MsgExitProcess:
                    case Native.MsgAbnormalExitProcess:
                        tree.OnMemberExited(pid);
                        break;
                    case Native.MsgActiveProcessZero:
                        if (tree.IsReaped && Trees.TryRemove(key, out _)) tree.Abandon();
                        break;
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[Containment] {tree.Owner} PID {tree.RootPid}: {ex.Message}");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ScanTick()
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            var tick = Interlocked.Increment(ref _ticks);
            var due = Trees.Values.Where(tree => !tree.IsReaped && (tree.IsHot || tick % ColdScanEveryTicks == 0)).ToArray();
            if (due.Length == 0) return;
            var snapshot = Native.Snapshot();
            foreach (var tree in due)
            {
                try { tree.Scan(snapshot); }
                catch (Exception ex) { Log?.Invoke($"[Containment] {tree.Owner} PID {tree.RootPid} scan: {ex.Message}"); }
            }
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }

    internal static void Forget(ContainedProcessTree tree) => Trees.TryRemove(tree.Key, out _);

    /// <summary>Kill a process tree only when PID and creation time both still match.</summary>
    internal static bool KillIdentity(int pid, long createdUtcTicks, string owner, bool ignoreProtection = false)
    {
        if (!ignoreProtection && IsProtected?.Invoke(pid, createdUtcTicks) == true)
        {
            Log?.Invoke($"[Containment] Leaving PID {pid} ({owner}): registered long-lived process");
            return false;
        }
        try
        {
            using var process = Process.GetProcessById(pid);
            if (Native.CreationTicks(process.SafeHandle) != createdUtcTicks) return false;
            var name = process.ProcessName;
            process.Kill(entireProcessTree: true);
            Log?.Invoke($"[Containment] Reaped escaped {name} PID {pid} of {owner}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SafeId(Process process)
    {
        try { return process.Id.ToString(); } catch { return "?"; }
    }

    internal sealed record EscapeeIdentity(int Pid, long CreatedUtcTicks);

    internal sealed record EscapeeLedger(string Owner, int RootPid, long RootCreatedUtcTicks, List<EscapeeIdentity> Escapees,
        int WriterPid = 0, long WriterCreatedUtcTicks = 0);

    /// <summary>This RedCompute process, so a sweep never touches the ledgers of its own live trees.</summary>
    internal static (int Pid, long CreatedUtcTicks) Writer { get; } = CurrentWriter();

    private static (int, long) CurrentWriter()
    {
        using var current = Process.GetCurrentProcess();
        return (current.Id, CreationUtcTicks(current));
    }

    [SupportedOSPlatform("windows")]
    internal static class Native
    {
        // JOB_OBJECT_MSG_* completion-port message ids.
        public const uint MsgActiveProcessZero = 4;
        public const uint MsgNewProcess = 6;
        public const uint MsgExitProcess = 7;
        public const uint MsgAbnormalExitProcess = 8;
        private const uint QueryLimitedInformation = 0x1000;
        private const uint Synchronize = 0x00100000;
        private const uint KillOnJobClose = 0x2000;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicAccounting
        {
            public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass,
            out BasicAccounting result, int length, IntPtr returnLength);

        public static bool JobIsEmpty(SafeFileHandle job)
            => QueryInformationJobObject(job, 1, out var result, Marshal.SizeOf<BasicAccounting>(), IntPtr.Zero)
                && result.ActiveProcesses == 0;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr sourceHandle, IntPtr targetProcess,
            out SafeFileHandle copy, uint access, bool inherit, uint options);

        public static SafeFileHandle? Duplicate(IntPtr handle)
        {
            var process = GetCurrentProcess();
            if (DuplicateHandle(process, handle, process, out var copy, 0, false, 2)) return copy;
            copy?.Dispose();
            return null;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessInJob(IntPtr process, SafeFileHandle job, out bool result);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeFileHandle CreateIoCompletionPort(IntPtr file, IntPtr existingPort, UIntPtr key, uint threads);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetQueuedCompletionStatus(SafeFileHandle port, out uint bytes, out nuint key, out IntPtr overlapped, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExeFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimit
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimit
        {
            public BasicLimit Basic;
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AssociateCompletionPort
        {
            public nuint CompletionKey;
            public IntPtr CompletionPort;
        }

        public static void SetKillOnClose(SafeFileHandle job) => SetLimits(job, KillOnJobClose);

        public static void SetLimits(SafeFileHandle job, uint flags)
        {
            var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = flags } };
            SetInfo(job, 9, info);
        }

        public static void AssociatePort(SafeFileHandle job, SafeFileHandle port, nuint key)
            => SetInfo(job, 7, new AssociateCompletionPort { CompletionKey = key, CompletionPort = port.DangerousGetHandle() });

        private static void SetInfo<T>(SafeFileHandle job, int infoClass, T info) where T : struct
        {
            var length = Marshal.SizeOf<T>();
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(job, infoClass, buffer, (uint)length)) throw new Win32Exception();
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>A query-and-wait handle; holding it keeps the PID from being reused.</summary>
        public static IntPtr OpenForIdentity(int pid) => OpenProcess(QueryLimitedInformation | Synchronize, false, pid);

        public static void Close(IntPtr handle)
        {
            if (handle != IntPtr.Zero) CloseHandle(handle);
        }

        public static (long Created, long Exited) Times(IntPtr process)
            => GetProcessTimes(process, out var created, out var exited, out _, out _)
                ? (FileTimeToUtcTicks(created), exited == 0 ? 0 : FileTimeToUtcTicks(exited))
                : (0, 0);

        public static long CreationTicks(SafeProcessHandle process)
            => GetProcessTimes(process.DangerousGetHandle(), out var created, out _, out _, out _)
                ? FileTimeToUtcTicks(created)
                : 0;

        public static bool InJob(IntPtr process, SafeFileHandle job)
            => IsProcessInJob(process, job, out var result) && result;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        private const uint StillActive = 259;

        /// <summary>
        /// Exited, or being torn down: TerminateProcess sets the exit code at once, but the process
        /// is signalled only when its threads are gone. A dying process must never be taken back.
        /// </summary>
        public static bool IsSignaled(IntPtr process) => WaitForSingleObject(process, 0) == 0;

        public static bool HasExited(IntPtr process)
            => IsSignaled(process)
               || (GetExitCodeProcess(process, out var exitCode) && exitCode != StillActive);

        private static long FileTimeToUtcTicks(long fileTime) => DateTime.FromFileTimeUtc(fileTime).Ticks;

        /// <summary>(pid, parent pid) of every process now.</summary>
        public static List<(int Pid, int ParentPid)> Snapshot()
            => BasicProcesses(static (pid, parent, _) => (pid, parent)) ?? ToolhelpSnapshot();

        /// <summary>
        /// The name of every process now, as <see cref="Process.ProcessName"/> gives it, or null where Windows has no
        /// light list. Asking a Process instead costs a full process and thread listing for each protected one.
        /// </summary>
        public static Dictionary<int, string>? ProcessNames()
            => BasicProcesses(static (pid, _, name) => (Pid: pid, Name: ShortName(name)))?.ToDictionary(row => row.Pid, row => row.Name);

        private static string ShortName(UnicodeString image)
        {
            if (image.Length == 0 || image.Buffer == IntPtr.Zero) return "";
            var name = Marshal.PtrToStringUni(image.Buffer, image.Length / 2);
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        }

        // SystemBasicProcessInformation: every process without its threads. Toolhelp lists the threads too, which on a busy
        // PC is nearly all of its cost (2026-12-30, 676 processes and 7,764 threads: 31 ms of kernel time against 0.1 ms).
        private const int SystemBasicProcessInformation = 252;
        private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        private static int _basicBuffer = 128 * 1024;
        private static bool _basicUnavailable = !Environment.Is64BitProcess;

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeString
        {
            public ushort Length, MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicProcess
        {
            public uint NextEntryOffset;
            public IntPtr ProcessId, ParentProcessId;
            public ulong SequenceNumber;
            public UnicodeString ImageName;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int needed);

        /// <summary>
        /// Every process in one light query, or null when this Windows does not know it (older ones refuse the class) or
        /// its answer is not one this layout reads: a list without this very process is not believed.
        /// </summary>
        private static List<T>? BasicProcesses<T>(Func<int, int, UnicodeString, T> row)
        {
            if (Volatile.Read(ref _basicUnavailable)) return null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var length = Volatile.Read(ref _basicBuffer);
                var buffer = Marshal.AllocHGlobal(length);
                try
                {
                    var status = NtQuerySystemInformation(SystemBasicProcessInformation, buffer, length, out var used);
                    if (status == StatusInfoLengthMismatch)
                    {
                        // Processes start between two calls: ask for room to spare.
                        Volatile.Write(ref _basicBuffer, Math.Max(used, length) + 64 * 1024);
                        continue;
                    }
                    var rows = new List<T>();
                    var self = false;
                    for (long offset = 0; status == 0 && offset + Marshal.SizeOf<BasicProcess>() <= used;)
                    {
                        var entry = Marshal.PtrToStructure<BasicProcess>(buffer + (nint)offset);
                        rows.Add(row((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ImageName));
                        self |= (int)entry.ProcessId == Environment.ProcessId;
                        if (entry.NextEntryOffset == 0) break;
                        offset += entry.NextEntryOffset;
                    }
                    if (self) return rows;
                    Volatile.Write(ref _basicUnavailable, true);
                    return null;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            return null;
        }

        /// <summary>The documented listing, for a Windows without the light one.</summary>
        internal static List<(int Pid, int ParentPid)> ToolhelpSnapshot()
        {
            var result = new List<(int, int)>();
            var snapshot = CreateToolhelp32Snapshot(0x2, 0);
            if (snapshot == new IntPtr(-1)) return result;
            try
            {
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
                if (!Process32FirstW(snapshot, ref entry)) return result;
                do result.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
                while (Process32NextW(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return result;
        }
    }
}

/// <summary>
/// One session root's job and everything proven to descend from it: job members and the
/// descendants that started outside the job. Reaped when the root exits.
/// </summary>
internal sealed class ContainedProcessTree : IContainedTree
{
    private static readonly long HotTicks = TimeSpan.FromSeconds(5).Ticks;
    private readonly object _gate = new();
    private readonly SafeFileHandle _job;
    private readonly Dictionary<int, Tracked> _tracked = new();
    private readonly Dictionary<int, long> _escapees = new();
    private readonly string? _keepLedger;
    private readonly TaskCompletionSource<bool> _exitConfirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastActivity = DateTime.UtcNow.Ticks;
    private long _lastExitUtcTicks;
    private string _persisted = "";
    private bool _reaped;

    internal ContainedProcessTree(SafeFileHandle job, nuint key, string owner, int rootPid, long rootCreatedUtcTicks,
        string? keepLedger = null)
    {
        _job = job;
        _keepLedger = keepLedger;
        Key = key;
        Owner = owner;
        RootPid = rootPid;
        RootCreatedUtcTicks = rootCreatedUtcTicks;
    }

    internal nuint Key { get; }
    public string Owner { get; }
    public int RootPid { get; }
    public long RootCreatedUtcTicks { get; }

    public bool IsReaped
    {
        get { lock (_gate) return _reaped; }
    }

    /// <summary>A registered long-lived tree, not a session: never reaped when its root exits.</summary>
    public bool IsKept => _keepLedger is not null;

    /// <summary>Every tracked process still running (pid, creation UTC ticks).</summary>
    public IReadOnlyList<(int Pid, long CreatedUtcTicks)> LiveProcesses
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return [];
            lock (_gate)
                return _tracked.Where(pair => !SessionProcessContainment.Native.HasExited(pair.Value.Handle))
                    .Select(pair => (pair.Key, pair.Value.Created)).ToArray();
        }
    }

    /// <summary>
    /// When the last process of this tree to end had exited, as the OS recorded it: the ones a scan released, and the
    /// ones that have exited but no scan has released yet, which <see cref="LiveProcesses"/> already leaves out
    /// (2026-11-26: a tree could read empty with no exit time). Once every process of a kept tree is gone, this is
    /// when the tree ended.
    /// </summary>
    public DateTimeOffset? LastExitAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastExitUtcTicks);
            if (OperatingSystem.IsWindows())
                lock (_gate)
                    foreach (var tracked in _tracked.Values)
                        if (SessionProcessContainment.Native.HasExited(tracked.Handle))
                            ticks = Math.Max(ticks, SessionProcessContainment.Native.Times(tracked.Handle).Exited);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>Scan now, then return what is still running (a kept tree is otherwise scanned every 2 s).</summary>
    public IReadOnlyList<(int Pid, long CreatedUtcTicks)> Refresh()
    {
        if (!OperatingSystem.IsWindows()) return [];
        Scan(SessionProcessContainment.Native.Snapshot());
        return LiveProcesses;
    }

    /// <summary>
    /// Let go of a kept tree without killing anything: its handles and its job (which has no
    /// kill-on-close) are closed, so whatever still runs keeps running. Used when the tree has
    /// ended, with its ledger deleted, and when RedCompute stops, with its ledger kept for the
    /// next RedCompute to resume.
    /// </summary>
    public void Release(bool deleteLedger)
    {
        if (!IsKept) throw new InvalidOperationException("only a kept tree is released; a session tree is reaped");
        lock (_gate)
        {
            if (_reaped) return;
            _reaped = true;
        }
        if (deleteLedger)
            try { File.Delete(LedgerPath); } catch { }
        Abandon();
    }

    /// <summary>True when this exact identity is, or was until its exit was examined, part of the tree.</summary>
    public bool Tracks(int pid, long createdUtcTicks)
    {
        lock (_gate) return !_reaped && _tracked.TryGetValue(pid, out var tracked) && tracked.Created == createdUtcTicks;
    }

    /// <summary>Recently active: a member started or ended within the last few seconds.</summary>
    internal bool IsHot => DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastActivity) < HotTicks;

    /// <summary>Raised once, after the root exited and the tree was reaped.</summary>
    public event Action<ContainedProcessTree>? Reaped;

    private Action<IContainedTree>? _reapedAsHostTree;

    event Action<IContainedTree>? IContainedTree.Reaped
    {
        add => _reapedAsHostTree += value;
        remove => _reapedAsHostTree -= value;
    }

    /// <summary>Live descendants outside the job, tracked by parentage (pid, creation UTC ticks).</summary>
    public IReadOnlyList<(int Pid, long CreatedUtcTicks)> Escapees
    {
        get { lock (_gate) return _escapees.Select(pair => (pair.Key, pair.Value)).ToArray(); }
    }

    internal bool Contains(int pid)
    {
        lock (_gate) return !_reaped && _tracked.TryGetValue(pid, out var tracked) && tracked.Member;
    }

    private string LedgerPath => _keepLedger ?? Path.Combine(SessionProcessContainment.LedgerDirectory,
        $"{Sanitize(Owner)}-{RootPid}-{RootCreatedUtcTicks}.json");

    /// <summary>Take back a live process after a restart, its handle already open.</summary>
    internal void Seed(int pid, IntPtr handle, long created, bool member)
    {
        lock (_gate)
        {
            if (_reaped || !_tracked.TryAdd(pid, new Tracked(handle, created, member)))
            {
                if (OperatingSystem.IsWindows()) SessionProcessContainment.Native.Close(handle);
                return;
            }
            if (!member) _escapees[pid] = created;
        }
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivity, DateTime.UtcNow.Ticks);

    /// <summary>
    /// Assign and track the root using its original process handle. A kept root whose
    /// existing job refuses the assignment is still a verified identity outside this job.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal void AssignRoot(SafeProcessHandle rootHandle)
    {
        lock (_gate)
        {
            // Seed before the pump can handle the root's asynchronous job notifications.
            using var identity = SessionProcessContainment.Native.Duplicate(rootHandle.DangerousGetHandle())
                ?? throw new Win32Exception("Could not retain the session root handle.");
            var member = SessionProcessContainment.Native.AssignProcessToJobObject(_job, rootHandle);
            if (!member && !IsKept) throw new Win32Exception();
            _tracked.Add(RootPid, new Tracked(identity.DangerousGetHandle(), RootCreatedUtcTicks, member));
            identity.SetHandleAsInvalid();
            if (!member) _escapees.Add(RootPid, RootCreatedUtcTicks);
        }
        if (IsKept) PersistLedger();
    }

    [SupportedOSPlatform("windows")]
    internal void OnMemberAdded(int pid)
    {
        Touch();
        var removedEscapee = false;
        lock (_gate)
        {
            if (_reaped) return;
            if (_tracked.TryGetValue(pid, out var known))
            {
                // A retained handle pins the known identity. Promotion still requires membership.
                if (known.Member || known.Created <= 0
                    || !SessionProcessContainment.Native.InJob(known.Handle, _job)) return;
                _tracked[pid] = known with { Member = true };
                removedEscapee = _escapees.Remove(pid);
            }
            else
            {
                // A completion packet carries only a PID, which can already have been reused.
                using var opened = new SafeFileHandle(SessionProcessContainment.Native.OpenForIdentity(pid), ownsHandle: true);
                if (opened.IsInvalid) return;
                var handle = opened.DangerousGetHandle();
                var (created, _) = SessionProcessContainment.Native.Times(handle);
                if (created <= 0 || (pid == RootPid && created != RootCreatedUtcTicks)
                    || !SessionProcessContainment.Native.InJob(handle, _job)) return;
                _tracked.Add(pid, new Tracked(handle, created, Member: true));
                opened.SetHandleAsInvalid();
            }
        }
        if (removedEscapee || IsKept) PersistLedger();
    }

    [SupportedOSPlatform("windows")]
    internal void OnMemberExited(int pid)
    {
        Touch();
        if (pid == RootPid && !IsKept)
        {
            Reap();
            return;
        }
        // Examine its children while its handle still reserves the PID; the scan then releases it.
        Scan(SessionProcessContainment.Native.Snapshot());
    }

    /// <summary>
    /// Track every live process whose parent is tracked and which was created after that parent,
    /// then release processes that had already exited before the snapshot: their children, if
    /// any are alive, are in it.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal void Scan(IReadOnlyList<(int Pid, int ParentPid)> snapshot)
    {
        var changed = false;
        lock (_gate)
        {
            if (_reaped) return;
            // Keep the handle through teardown so a later reap can confirm that a tracked
            // escapee has really left and released its operating system resources.
            var exitedBeforeSnapshot = _tracked.Where(pair => SessionProcessContainment.Native.IsSignaled(pair.Value.Handle))
                .Select(pair => pair.Key).ToHashSet();
            // A fresh snapshot after the exit check, so an exited parent's children are all in it.
            if (exitedBeforeSnapshot.Count > 0) snapshot = SessionProcessContainment.Native.Snapshot();

            bool grew;
            do
            {
                grew = false;
                foreach (var (pid, parentPid) in snapshot)
                {
                    if (pid == parentPid || _tracked.ContainsKey(pid) || !_tracked.TryGetValue(parentPid, out var parent)) continue;
                    var handle = SessionProcessContainment.Native.OpenForIdentity(pid);
                    if (handle == IntPtr.Zero) continue;
                    var (created, _) = SessionProcessContainment.Native.Times(handle);
                    // The parent's handle is held, so its PID is its own: a later-created process
                    // naming it as parent is its child.
                    if (created < parent.Created)
                    {
                        SessionProcessContainment.Native.Close(handle);
                        continue;
                    }
                    var member = SessionProcessContainment.Native.InJob(handle, _job);
                    _tracked[pid] = new Tracked(handle, created, member);
                    if (!member) _escapees[pid] = created;
                    changed |= !member || IsKept;
                    grew = true;
                }
            } while (grew);

            foreach (var pid in exitedBeforeSnapshot)
            {
                // A session's root is released by its reap; a kept tree's root is just another process.
                if ((pid == RootPid && !IsKept) || !_tracked.Remove(pid, out var gone)) continue;
                var (_, exitedAt) = SessionProcessContainment.Native.Times(gone.Handle);
                if (exitedAt > _lastExitUtcTicks) _lastExitUtcTicks = exitedAt;
                SessionProcessContainment.Native.Close(gone.Handle);
                changed |= _escapees.Remove(pid) || IsKept;
            }
        }
        if (changed) PersistLedger();
    }

    internal void ReportExitConfirmation(Action<bool> callback) => _ = ReportAsync(callback);

    private async Task ReportAsync(Action<bool> callback)
    {
        try { callback(await _exitConfirmed.Task.ConfigureAwait(false)); }
        catch (Exception error) { SessionProcessContainment.Log?.Invoke($"[Containment] Exit confirmation callback: {error.Message}"); }
    }

    public async Task<bool> TryReapAndConfirmExitAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || IsKept) return false;
        ct.ThrowIfCancellationRequested();
        if (!IsReaped) Reap();
        return await _exitConfirmed.Task.WaitAsync(ct);
    }

    /// <summary>
    /// End a kept tree and say what is left of it. Its job is terminated and whatever is still alive is
    /// killed by exact identity, again and again until every process has really gone (then the tree is
    /// released and its ledger deleted) or <paramref name="grace"/> has passed. What survives stays
    /// tracked and in the ledger, so it can be stopped again.
    /// </summary>
    public IReadOnlyList<(int Pid, long CreatedUtcTicks)> Stop(TimeSpan grace)
    {
        if (!IsKept) throw new InvalidOperationException("only a kept tree is stopped; a session tree is reaped");
        if (!OperatingSystem.IsWindows()) return [];
        var waited = Stopwatch.StartNew();
        var refused = false;
        while (true)
        {
            Scan(SessionProcessContainment.Native.Snapshot());
            (int Pid, long Created)[] left;
            lock (_gate)
                // Not merely given an exit code: a process being torn down still holds its port and files.
                left = _tracked.Where(pair => !SessionProcessContainment.Native.IsSignaled(pair.Value.Handle))
                    .Select(pair => (pair.Key, pair.Value.Created)).ToArray();
            if (left.Length == 0)
            {
                Release(deleteLedger: true);
                return [];
            }
            if (waited.Elapsed >= grace) return left;

            lock (_gate)
            {
                if (!_reaped && !SessionProcessContainment.Native.TerminateJobObject(_job, 1) && !refused)
                {
                    refused = true;
                    SessionProcessContainment.Log?.Invoke(
                        $"[Containment] {Owner} root {RootPid}: its job could not be terminated ({new Win32Exception().Message}); ending its processes one by one");
                }
            }
            foreach (var (pid, created) in LiveProcesses)
                SessionProcessContainment.KillIdentity(pid, created, $"{Owner} root {RootPid}", ignoreProtection: true);
            Thread.Sleep(50);
        }
    }

    /// <summary>Kill every member and every tracked escapee, leaving registered long-lived processes.</summary>
    [SupportedOSPlatform("windows")]
    public void Reap()
    {
        Scan(SessionProcessContainment.Native.Snapshot());
        (int Pid, long Created)[] escapees;
        int members;
        SafeFileHandle? exitJob = null;
        List<SafeFileHandle?> processes = [];
        lock (_gate)
        {
            if (_reaped) return;
            _reaped = true;
            members = _tracked.Count(pair => pair.Value.Member && pair.Key != RootPid
                && !SessionProcessContainment.Native.HasExited(pair.Value.Handle));
            escapees = _escapees.Select(pair => (pair.Key, pair.Value)).ToArray();
            if (!IsKept)
            {
                // The root's automatic reap and an explicit wait share the same exit proof.
                // Hold independent handles across the active-process-zero notification.
                exitJob = SessionProcessContainment.Native.Duplicate(_job.DangerousGetHandle());
                // Job accounting may reach zero before a member's process handle signals.
                foreach (var tracked in _tracked.Values)
                    processes.Add(SessionProcessContainment.Native.Duplicate(tracked.Handle));
            }
        }

        try
        {
            SessionProcessContainment.Native.TerminateJobObject(exitJob ?? _job, 1);
            var killed = escapees.Count(escapee =>
                SessionProcessContainment.KillIdentity(escapee.Pid, escapee.Created, $"{Owner} root {RootPid}", ignoreProtection: IsKept));
            // After any persist that was already writing: _reaped stops the next ones, this removes what the last wrote.
            lock (_persistGate)
            {
                try { File.Delete(LedgerPath); } catch { }
            }
            ReleaseHandles();

            if (members > 0 || escapees.Length > 0)
                SessionProcessContainment.Log?.Invoke(
                    $"[Containment] {Owner} root {RootPid} ended: reaped {members} job member(s) and {killed} of {escapees.Length} escaped process(es)");
            Reaped?.Invoke(this);
            _reapedAsHostTree?.Invoke(this);
        }
        finally
        {
            // Reaped also releases the working-directory Scratch lease. Wait for that callback
            // as well as the processes before a caller may delete the directory.
            if (!IsKept) _ = ConfirmExitAsync(exitJob, processes);
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task ConfirmExitAsync(SafeFileHandle? job, List<SafeFileHandle?> processes)
    {
        var confirmed = false;
        try
        {
            if (job is null || processes.Any(process => process is null)) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!SessionProcessContainment.Native.JobIsEmpty(job)
                || processes.Any(process => !SessionProcessContainment.Native.IsSignaled(process!.DangerousGetHandle())))
                await Task.Delay(25, deadline.Token);
            confirmed = true;
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var process in processes) process?.Dispose();
            job?.Dispose();
            _exitConfirmed.TrySetResult(confirmed);
        }
    }

    /// <summary>Release everything once the job is empty, or when containment never took.</summary>
    internal void Abandon()
    {
        lock (_gate) _reaped = true;
        ReleaseHandles();
        _job.Dispose();
        SessionProcessContainment.Forget(this);
    }

    private void ReleaseHandles()
    {
        Tracked[] tracked;
        lock (_gate)
        {
            tracked = _tracked.Values.ToArray();
            _tracked.Clear();
        }
        if (OperatingSystem.IsWindows())
            foreach (var entry in tracked) SessionProcessContainment.Native.Close(entry.Handle);
    }

    // Snapshot and write are one step: two callers (the scan thread and a Track) that each took a snapshot under _gate
    // could otherwise write them in the other order, leaving an older ledger on disk while _persisted names the newer.
    private readonly object _persistGate = new();

    internal void PersistLedger()
    {
        lock (_persistGate) PersistLedgerSerialized();
    }

    private void PersistLedgerSerialized()
    {
        SessionProcessContainment.EscapeeLedger ledger;
        lock (_gate)
        {
            if (_reaped) return;
            // A session records what escaped its job (for the boot sweep); a kept tree records every
            // live process (for its resume).
            var identities = (IsKept
                    ? _tracked.Select(pair => (pair.Key, pair.Value.Created))
                    : _escapees.Select(pair => (pair.Key, pair.Value)))
                .OrderBy(entry => entry.Item1).ToList();
            var fingerprint = string.Join(",", identities.Select(entry => $"{entry.Item1}:{entry.Item2}"));
            if (fingerprint == _persisted) return;
            _persisted = fingerprint;
            if (identities.Count == 0 && !IsKept)
            {
                try { File.Delete(LedgerPath); } catch { }
                return;
            }
            ledger = new SessionProcessContainment.EscapeeLedger(Owner, RootPid, RootCreatedUtcTicks,
                identities.Select(entry => new SessionProcessContainment.EscapeeIdentity(entry.Item1, entry.Item2)).ToList(),
                SessionProcessContainment.Writer.Pid, SessionProcessContainment.Writer.CreatedUtcTicks);
        }
        try
        {
            DurableFile.WriteAllText(LedgerPath, JsonSerializer.Serialize(ledger));
        }
        catch (Exception ex)
        {
            SessionProcessContainment.Log?.Invoke($"[Containment] Could not write escapee ledger: {ex.Message}");
        }
    }

    private static string Sanitize(string value)
        => string.Concat(value.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_'));

    private sealed record Tracked(IntPtr Handle, long Created, bool Member);
}
