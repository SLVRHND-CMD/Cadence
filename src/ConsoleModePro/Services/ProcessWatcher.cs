using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public readonly record struct ProcessInstanceInfo(uint Pid, long StartTimeUtcTicks, string ExeName);

public sealed class ProcessWatcher : IProcessWatcher
{
    private readonly record struct ProcessIdentity(uint Pid, long StartTimeUtcTicks);

    // Protected executables (Cadence/ConsoleMode/explorer/LosslessScaling/etc.) are filtered via NativeEngineService.CheckProtectedExecutable.
    private static readonly HashSet<string> ExcludedWindowExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost.exe",
        "TextInputHost.exe",
        "SystemSettings.exe",
        "ShellExperienceHost.exe",
        "SearchHost.exe",
        "StartMenuExperienceHost.exe"
    };

    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _exitDebounce;
    private readonly Func<IReadOnlySet<string>, IReadOnlyCollection<ProcessInstanceInfo>> _runningProcessInstancesProvider;
    private readonly Func<DateTimeOffset> _clock;
    private readonly IAppLogger _logger;
    private readonly object _sync = new();

    private readonly Dictionary<string, HashSet<ProcessIdentity>> _activeInstancesByExe = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _missingSinceByExe = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _watchedExes = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private bool _disposed;

    public ProcessWatcher(IAppLogger? logger = null)
        : this(
            TimeSpan.FromMilliseconds(350),
            TimeSpan.FromSeconds(3),
            GetRunningProcessInstances,
            () => DateTimeOffset.UtcNow,
            logger)
    {
    }

    public ProcessWatcher(
        TimeSpan pollInterval,
        TimeSpan exitDebounce,
        Func<IReadOnlyCollection<string>> runningProcessNamesProvider,
        Func<DateTimeOffset> clock,
        IAppLogger? logger = null)
        : this(
            pollInterval,
            exitDebounce,
            _ => AdaptNamesToInstances(runningProcessNamesProvider()),
            clock,
            logger)
    {
    }

    public ProcessWatcher(
        TimeSpan pollInterval,
        TimeSpan exitDebounce,
        Func<IReadOnlyCollection<ProcessInstanceInfo>> runningProcessInstancesProvider,
        Func<DateTimeOffset> clock,
        IAppLogger? logger = null)
        : this(
            pollInterval,
            exitDebounce,
            _ => runningProcessInstancesProvider(),
            clock,
            logger)
    {
    }

    private ProcessWatcher(
        TimeSpan pollInterval,
        TimeSpan exitDebounce,
        Func<IReadOnlySet<string>, IReadOnlyCollection<ProcessInstanceInfo>> runningProcessInstancesProvider,
        Func<DateTimeOffset> clock,
        IAppLogger? logger)
    {
        _pollInterval = pollInterval;
        _exitDebounce = exitDebounce;
        _runningProcessInstancesProvider = runningProcessInstancesProvider;
        _clock = clock;
        _logger = logger ?? NullAppLogger.Instance;
    }

    public event EventHandler<string>? ProfileProcessStarted;
    public event EventHandler<string>? ProfileProcessExited;
    public event EventHandler<string>? ProfileProcessInstanceChanged;

    public void UpdateWatchedExecutables(IEnumerable<string> exeNames)
    {
        HashSet<string> updated;
        lock (_sync)
        {
            _watchedExes = exeNames
                .Select(NativeEngineService.NormalizeExeName)
                .Where(name => !string.IsNullOrWhiteSpace(name) && !NativeEngineService.CheckProtectedExecutable(name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string staleExe in _activeInstancesByExe.Keys.Where(exe => !_watchedExes.Contains(exe)).ToList())
            {
                _activeInstancesByExe.Remove(staleExe);
            }

            foreach (string staleExe in _missingSinceByExe.Keys.Where(exe => !_watchedExes.Contains(exe)).ToList())
            {
                _missingSinceByExe.Remove(staleExe);
            }

            updated = new HashSet<string>(_watchedExes, StringComparer.OrdinalIgnoreCase);
        }

        _logger.Info(
            "Watcher",
            updated.Count == 0
                ? "Updated watched executables: (none)."
                : $"Updated watched executables ({updated.Count}): {string.Join(", ", updated.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}");
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            if (_pollTask is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            _pollTask = Task.Run(() => PollLoopAsync(token), token);
        }

        _logger.Info("Watcher", $"ProcessWatcher started (poll={_pollInterval.TotalSeconds:0.#}s, exitDebounce={_exitDebounce.TotalSeconds:0.#}s).");
    }

    public void Stop()
    {
        CancellationTokenSource? ctsToDispose;
        Task? taskToWait;
        lock (_sync)
        {
            if (_cts is null)
            {
                return;
            }

            ctsToDispose = _cts;
            taskToWait = _pollTask;
            _cts = null;
            _pollTask = null;
        }

        try
        {
            ctsToDispose.Cancel();
            taskToWait?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore task cancellation exceptions during shutdown.
        }
        finally
        {
            ctsToDispose.Dispose();
        }

        _logger.Info("Watcher", "ProcessWatcher stopped.");
    }

    public void PollOnce()
    {
        HashSet<string> watchedSnapshot;
        lock (_sync)
        {
            if (_watchedExes.Count == 0)
            {
                _activeInstancesByExe.Clear();
                _missingSinceByExe.Clear();
                return;
            }

            watchedSnapshot = new HashSet<string>(_watchedExes, StringComparer.OrdinalIgnoreCase);
        }

        IReadOnlyCollection<ProcessInstanceInfo> runningInstances;
        try
        {
            runningInstances = _runningProcessInstancesProvider(watchedSnapshot);
        }
        catch (Exception ex)
        {
            _logger.Error("Watcher", "Failed to enumerate running processes during poll.", ex);
            return;
        }

        var runningByExe = new Dictionary<string, HashSet<ProcessIdentity>>(StringComparer.OrdinalIgnoreCase);
        foreach (ProcessInstanceInfo instance in runningInstances)
        {
            string normalizedExe = NativeEngineService.NormalizeExeName(instance.ExeName);
            if (string.IsNullOrWhiteSpace(normalizedExe) || NativeEngineService.CheckProtectedExecutable(normalizedExe))
            {
                continue;
            }

            if (!runningByExe.TryGetValue(normalizedExe, out HashSet<ProcessIdentity>? identities))
            {
                identities = [];
                runningByExe[normalizedExe] = identities;
            }

            identities.Add(new ProcessIdentity(instance.Pid, instance.StartTimeUtcTicks));
        }

        var startedExes = new List<string>();
        var exitedExes = new List<string>();
        var missingStartedExes = new List<string>();
        var recoveredBeforeDebounceExes = new List<(string Exe, int LiveCount)>();
        var handoffEvents = new List<(string Exe, int LiveCount)>();
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            foreach (string trackedExe in _activeInstancesByExe.Keys.ToList())
            {
                if (!_watchedExes.Contains(trackedExe))
                {
                    _activeInstancesByExe.Remove(trackedExe);
                    _missingSinceByExe.Remove(trackedExe);
                    continue;
                }

                if (runningByExe.TryGetValue(trackedExe, out HashSet<ProcessIdentity>? liveIdentities) &&
                    liveIdentities.Count > 0)
                {
                    HashSet<ProcessIdentity> previousIdentities = _activeInstancesByExe[trackedExe];
                    bool hadOverlap = previousIdentities.Overlaps(liveIdentities);
                    bool changed = !previousIdentities.SetEquals(liveIdentities);

                    _activeInstancesByExe[trackedExe] = new HashSet<ProcessIdentity>(liveIdentities);

                    if (_missingSinceByExe.Remove(trackedExe))
                    {
                        recoveredBeforeDebounceExes.Add((trackedExe, liveIdentities.Count));
                    }
                    else if (changed && !hadOverlap && previousIdentities.Count > 0)
                    {
                        handoffEvents.Add((trackedExe, liveIdentities.Count));
                    }
                }
                else
                {
                    _activeInstancesByExe[trackedExe].Clear();

                    if (!_missingSinceByExe.TryGetValue(trackedExe, out DateTimeOffset missingSince))
                    {
                        missingSince = now;
                        _missingSinceByExe[trackedExe] = missingSince;
                        missingStartedExes.Add(trackedExe);
                    }

                    if (now - missingSince >= _exitDebounce)
                    {
                        _activeInstancesByExe.Remove(trackedExe);
                        _missingSinceByExe.Remove(trackedExe);
                        missingStartedExes.Remove(trackedExe);
                        exitedExes.Add(trackedExe);
                    }
                }
            }

            foreach (string watchedExe in _watchedExes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (!_activeInstancesByExe.ContainsKey(watchedExe) &&
                    runningByExe.TryGetValue(watchedExe, out HashSet<ProcessIdentity>? liveIdentities) &&
                    liveIdentities.Count > 0)
                {
                    _activeInstancesByExe[watchedExe] = new HashSet<ProcessIdentity>(liveIdentities);
                    _missingSinceByExe.Remove(watchedExe);
                    startedExes.Add(watchedExe);
                }
            }
        }

        foreach ((string exe, int liveCount) in recoveredBeforeDebounceExes)
        {
            _logger.Info("Watcher", $"Process '{exe}' reappeared before exit debounce elapsed (active instances: {liveCount}).");
            ProfileProcessInstanceChanged?.Invoke(this, exe);
        }

        foreach ((string exe, int liveCount) in handoffEvents)
        {
            _logger.Info("Watcher", $"Adopted new PID instance for '{exe}' during process handoff (active instances: {liveCount}).");
            ProfileProcessInstanceChanged?.Invoke(this, exe);
        }

        foreach (string exe in missingStartedExes)
        {
            _logger.Info("Watcher", $"Process '{exe}' has no remaining instances; starting {_exitDebounce.TotalSeconds:0.#}s exit debounce.");
        }

        foreach (string exe in exitedExes)
        {
            _logger.Info("Watcher", $"Confirmed exit for '{exe}'.");
            ProfileProcessExited?.Invoke(this, exe);
        }

        foreach (string exe in startedExes)
        {
            _logger.Info("Watcher", $"Detected launch of watched executable '{exe}'.");
            ProfileProcessStarted?.Invoke(this, exe);
        }
    }

    public IReadOnlyList<RunningAppInfo> GetRunningWindowedApps()
    {
        var results = new List<RunningAppInfo>();
        var seenExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            int titleLength = GetWindowTextLengthW(hwnd);
            if (titleLength <= 0)
            {
                return true;
            }

            var titleBuilder = new StringBuilder(titleLength + 1);
            if (GetWindowTextW(hwnd, titleBuilder, titleBuilder.Capacity) <= 0)
            {
                return true;
            }

            string title = titleBuilder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0)
            {
                return true;
            }

            try
            {
                using Process proc = Process.GetProcessById((int)pid);
                string rawExeName = proc.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? proc.ProcessName
                    : $"{proc.ProcessName}.exe";
                string exeName = NativeEngineService.NormalizeExeName(rawExeName);

                if (ExcludedWindowExes.Contains(exeName) || NativeEngineService.CheckProtectedExecutable(exeName))
                {
                    return true;
                }

                if (seenExes.Add(exeName))
                {
                    results.Add(new RunningAppInfo(exeName, title, (int)pid));
                }
            }
            catch
            {
                // Process exited or access denied (elevated/system process).
            }

            return true;
        }, IntPtr.Zero);

        return results.OrderBy(app => app.WindowTitle, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        try
        {
            SafePollOnce();
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                SafePollOnce();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation on Stop().
        }
    }

    private void SafePollOnce()
    {
        try
        {
            PollOnce();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Error("Watcher", "Unhandled error in ProcessWatcher poll tick.", ex);
        }
    }

    private static IReadOnlyCollection<ProcessInstanceInfo> AdaptNamesToInstances(IReadOnlyCollection<string> names)
    {
        var instances = new List<ProcessInstanceInfo>(names.Count);
        foreach (string name in names)
        {
            string normalized = NativeEngineService.NormalizeExeName(name);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                instances.Add(new ProcessInstanceInfo(0u, 0L, normalized));
            }
        }

        return instances;
    }

    private static IReadOnlyCollection<ProcessInstanceInfo> GetRunningProcessInstances(IReadOnlySet<string> watchedExes)
    {
        if (OperatingSystem.IsWindows() &&
            TryGetProcessInstancesViaToolhelp(watchedExes, out List<ProcessInstanceInfo> fastInstances))
        {
            return fastInstances;
        }

        var instances = new List<ProcessInstanceInfo>();
        foreach (Process proc in Process.GetProcesses())
        {
            try
            {
                if (string.IsNullOrWhiteSpace(proc.ProcessName))
                {
                    continue;
                }

                string rawExe = proc.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? proc.ProcessName
                    : $"{proc.ProcessName}.exe";
                string exe = NativeEngineService.NormalizeExeName(rawExe);
                if (!watchedExes.Contains(exe))
                {
                    continue;
                }

                long startTimeUtcTicks = TryGetProcessStartTimeUtcTicks(proc);
                instances.Add(new ProcessInstanceInfo((uint)proc.Id, startTimeUtcTicks, exe));
            }
            catch
            {
                // Ignore transient errors.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return instances;
    }

    private static bool TryGetProcessInstancesViaToolhelp(
        IReadOnlySet<string> watchedExes,
        out List<ProcessInstanceInfo> instances)
    {
        instances = [];
        nint snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0u);
        if (snapshot == 0 || snapshot == -1)
        {
            return false;
        }

        try
        {
            var entry = new ProcessEntry32W
            {
                dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>()
            };

            if (!Process32FirstW(snapshot, ref entry))
            {
                return false;
            }

            do
            {
                if (string.IsNullOrWhiteSpace(entry.szExeFile))
                {
                    continue;
                }

                string rawExe = entry.szExeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? entry.szExeFile
                    : $"{entry.szExeFile}.exe";
                string exe = NativeEngineService.NormalizeExeName(rawExe);
                if (!watchedExes.Contains(exe))
                {
                    continue;
                }

                long startTimeUtcTicks = TryGetProcessStartTimeUtcTicks(entry.th32ProcessID);
                instances.Add(new ProcessInstanceInfo(entry.th32ProcessID, startTimeUtcTicks, exe));
            }
            while (Process32NextW(snapshot, ref entry));

            return true;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private static long TryGetProcessStartTimeUtcTicks(uint pid)
    {
        if (pid == 0 || !OperatingSystem.IsWindows())
        {
            return 0L;
        }

        nint hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProcess == 0)
        {
            // Access denied (e.g. elevated/protected process) or process already exited.
            return 0L;
        }

        try
        {
            if (GetProcessTimes(hProcess, out long creationTime, out _, out _, out _) && creationTime > 0)
            {
                return DateTime.FromFileTimeUtc(creationTime).Ticks;
            }
        }
        catch
        {
            // Fall back to 0L when start time cannot be converted or queried.
        }
        finally
        {
            CloseHandle(hProcess);
        }

        return 0L;
    }

    private static long TryGetProcessStartTimeUtcTicks(Process proc)
    {
        try
        {
            return proc.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return 0L;
        }
    }

    private const uint Th32csSnapProcess = 0x00000002u;
    private const uint ProcessQueryLimitedInformation = 0x1000u;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(nint hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(nint hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        nint hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);
}
