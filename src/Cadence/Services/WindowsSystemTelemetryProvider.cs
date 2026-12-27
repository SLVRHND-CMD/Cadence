using System.Diagnostics;
using System.Runtime.InteropServices;
using Cadence.Models;
using Cadence.Services.Interfaces;

namespace Cadence.Services;

public sealed class NoOpSystemTelemetryProvider : ISystemTelemetryProvider
{
    public SystemTelemetrySample? Sample(uint targetPid) => null;
    public void Reset() { }
    public void Dispose() { }
}

public sealed class WindowsSystemTelemetryProvider : ISystemTelemetryProvider
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTimeRaw
    {
        public uint Low;
        public uint High;
        public ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PdhFmtCounterValueItemW
    {
        [FieldOffset(0)] public nint NamePtr;
        [FieldOffset(8)] public uint Status;
        [FieldOffset(16)] public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseComFn(nint instance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Fn(nint factory, uint adapterIndex, out nint adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDesc1Fn(nint adapter, out DxgiAdapterDesc1 desc);

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessVmRead = 0x0010;
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const uint DxgiAdapterFlagSoftware = 2;
    private static readonly Guid PowerSaverSchemeGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    private static readonly HashSet<string> IgnoredBackgroundNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Registry",
        "Memory Compression",
        "ConsoleModePro",
        "Cadence"
    };

    private readonly IAppLogger _logger;
    private readonly int _currentPid = Environment.ProcessId;
    private readonly object _sync = new();

    private uint _lastTargetPid;
    private DateTimeOffset _lastSampleTime;
    private double _lastTargetCpuMs;
    private uint _lastPageFaultCount;
    private ulong _lastSysIdle;
    private ulong _lastSysKernel;
    private ulong _lastSysUser;
    private bool _hasBaseline;

    private Dictionary<int, double> _prevThreadCpuMs = [];
    private Dictionary<int, (string Name, double CpuMs)> _prevBackgroundCpuMs = [];

    private nint _pdhQuery;
    private nint _gpuEngineCounter;
    private nint _gpuVramCounter;
    private bool _pdhInitAttempted;
    private bool _pdhPrimed;
    private ulong _totalDedicatedVramBytes;
    private string _primaryAdapterLuidToken = string.Empty;
    private bool _disposed;

    public WindowsSystemTelemetryProvider(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public void Reset()
    {
        lock (_sync)
        {
            _lastTargetPid = 0;
            _lastSampleTime = default;
            _lastTargetCpuMs = 0;
            _lastPageFaultCount = 0;
            _lastSysIdle = 0;
            _lastSysKernel = 0;
            _lastSysUser = 0;
            _hasBaseline = false;
            _prevThreadCpuMs.Clear();
            _prevBackgroundCpuMs.Clear();
            _pdhPrimed = false;
        }
    }

    public SystemTelemetrySample? Sample(uint targetPid)
    {
        if (!OperatingSystem.IsWindows() || targetPid == 0 || _disposed)
        {
            return null;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            if (_lastTargetPid != targetPid)
            {
                Reset();
                _lastTargetPid = targetPid;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            EnsurePdhInitialized();

            (double systemCpuPct, ulong sysIdle, ulong sysKernel, ulong sysUser) = SampleSystemCpu();
            (double ramPct, ulong availRamMb) = SampleSystemMemory();
            bool powerSaverActive = IsPowerSaverSchemeActive();
            (double? gpuPct, double? vramPct) = SampleGpuAndVram();

            double targetCpuMs = 0;
            double workingSetMb = 0;
            uint pageFaultCount = 0;
            double peakThreadCpuPct = 0;
            Dictionary<int, double> nextThreadCpuMs = [];
            bool targetAlive = false;

            try
            {
                using Process targetProc = Process.GetProcessById((int)targetPid);
                targetAlive = true;
                targetCpuMs = targetProc.TotalProcessorTime.TotalMilliseconds;
                workingSetMb = targetProc.WorkingSet64 / (1024.0 * 1024.0);

                TrySampleProcessMemoryCounters(targetPid, out pageFaultCount, out double win32WorkingSetMb);
                if (win32WorkingSetMb > 0)
                {
                    workingSetMb = win32WorkingSetMb;
                }

                double elapsedMs = _hasBaseline ? (now - _lastSampleTime).TotalMilliseconds : 0.0;
                foreach (ProcessThread thread in targetProc.Threads)
                {
                    using (thread)
                    {
                        try
                        {
                            double tMs = thread.TotalProcessorTime.TotalMilliseconds;
                            nextThreadCpuMs[thread.Id] = tMs;
                            if (_hasBaseline && elapsedMs >= 200.0 && _prevThreadCpuMs.TryGetValue(thread.Id, out double prevMs))
                            {
                                double pct = ((tMs - prevMs) / elapsedMs) * 100.0;
                                if (pct > peakThreadCpuPct)
                                {
                                    peakThreadCpuPct = pct;
                                }
                            }
                        }
                        catch
                        {
                            // Individual thread may have exited mid-enumeration.
                        }
                    }
                }
            }
            catch
            {
                return null;
            }

            if (!targetAlive)
            {
                return null;
            }

            (string topBgName, double topBgCpuPct, Dictionary<int, (string Name, double CpuMs)> nextBgMap) =
                SampleBackgroundProcesses(targetPid, _hasBaseline ? (now - _lastSampleTime).TotalMilliseconds : 0.0);

            double elapsedSec = _hasBaseline ? (now - _lastSampleTime).TotalSeconds : 0.0;
            double targetCpuPct = 0;
            double pageFaultsPerSec = 0;

            if (_hasBaseline && elapsedSec >= 0.2)
            {
                double deltaTargetMs = Math.Max(0.0, targetCpuMs - _lastTargetCpuMs);
                targetCpuPct = Math.Clamp((deltaTargetMs / (elapsedSec * 1000.0 * Environment.ProcessorCount)) * 100.0, 0.0, 100.0);

                if (pageFaultCount >= _lastPageFaultCount)
                {
                    pageFaultsPerSec = (pageFaultCount - _lastPageFaultCount) / elapsedSec;
                }
            }

            bool hadBaseline = _hasBaseline;
            _hasBaseline = true;
            _lastSampleTime = now;
            _lastTargetCpuMs = targetCpuMs;
            _lastPageFaultCount = pageFaultCount;
            _lastSysIdle = sysIdle;
            _lastSysKernel = sysKernel;
            _lastSysUser = sysUser;
            _prevThreadCpuMs = nextThreadCpuMs;
            _prevBackgroundCpuMs = nextBgMap;

            if (!hadBaseline)
            {
                return null;
            }

            return new SystemTelemetrySample(
                TargetProcessCpuPercent: Math.Round(targetCpuPct, 1),
                TargetPeakThreadCpuPercent: Math.Clamp(Math.Round(peakThreadCpuPct, 1), 0.0, 100.0),
                SystemCpuPercent: Math.Clamp(Math.Round(systemCpuPct, 1), 0.0, 100.0),
                TargetWorkingSetMb: Math.Round(workingSetMb, 1),
                TargetPageFaultsPerSec: Math.Round(pageFaultsPerSec, 0),
                RamUsagePercent: Math.Clamp(ramPct, 0.0, 100.0),
                AvailableRamMb: availRamMb,
                GpuUtilizationPercent: gpuPct.HasValue ? Math.Clamp(Math.Round(gpuPct.Value, 1), 0.0, 100.0) : null,
                VramUsagePercent: vramPct.HasValue ? Math.Clamp(Math.Round(vramPct.Value, 1), 0.0, 100.0) : null,
                TopBackgroundProcessName: topBgName,
                TopBackgroundProcessCpuPercent: Math.Clamp(Math.Round(topBgCpuPct, 1), 0.0, 100.0),
                IsPowerSaverPlanActive: powerSaverActive,
                SampledAtUtc: now,
                SamplingIntervalMs: Math.Round(elapsedSec * 1000.0, 0),
                GpuUtilizationStatus: gpuPct.HasValue ? InstrumentationStatus.Available : InstrumentationStatus.Unavailable,
                VramUsageStatus: vramPct.HasValue ? InstrumentationStatus.Available : InstrumentationStatus.Unavailable);
        }
    }

    private (double SystemCpuPct, ulong Idle, ulong Kernel, ulong User) SampleSystemCpu()
    {
        if (!GetSystemTimes(out FileTimeRaw idleRaw, out FileTimeRaw kernelRaw, out FileTimeRaw userRaw))
        {
            return (0.0, _lastSysIdle, _lastSysKernel, _lastSysUser);
        }

        ulong idle = idleRaw.ToUInt64();
        ulong kernel = kernelRaw.ToUInt64();
        ulong user = userRaw.ToUInt64();

        if (!_hasBaseline || kernel < _lastSysKernel || user < _lastSysUser || idle < _lastSysIdle)
        {
            return (0.0, idle, kernel, user);
        }

        ulong deltaIdle = idle - _lastSysIdle;
        ulong deltaTotal = (kernel - _lastSysKernel) + (user - _lastSysUser);
        if (deltaTotal == 0)
        {
            return (0.0, idle, kernel, user);
        }

        double busy = deltaTotal >= deltaIdle ? (deltaTotal - deltaIdle) / (double)deltaTotal : 0.0;
        return (Math.Clamp(busy * 100.0, 0.0, 100.0), idle, kernel, user);
    }

    private static (double RamPercent, ulong AvailableRamMb) SampleSystemMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return (0.0, 0);
        }

        return (status.MemoryLoad, status.AvailPhys / (1024UL * 1024UL));
    }

    private static bool TrySampleProcessMemoryCounters(uint pid, out uint pageFaultCount, out double workingSetMb)
    {
        pageFaultCount = 0;
        workingSetMb = 0;

        nint handle = OpenProcess(ProcessQueryLimitedInformation | ProcessVmRead, false, pid);
        if (handle == 0)
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        }

        if (handle == 0)
        {
            return false;
        }

        try
        {
            var counters = new ProcessMemoryCounters { Cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
            if (!K32GetProcessMemoryInfo(handle, out counters, counters.Cb))
            {
                return false;
            }

            pageFaultCount = counters.PageFaultCount;
            workingSetMb = counters.WorkingSetSize / (1024.0 * 1024.0);
            return true;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private (string TopName, double TopCpuPct, Dictionary<int, (string Name, double CpuMs)> NextMap) SampleBackgroundProcesses(
        uint targetPid,
        double elapsedMs)
    {
        Dictionary<int, (string Name, double CpuMs)> next = [];
        string topName = string.Empty;
        double topCpu = 0.0;
        double denom = elapsedMs * Environment.ProcessorCount;

        Process[] processes = Process.GetProcesses();
        foreach (Process proc in processes)
        {
            using (proc)
            {
                try
                {
                    int pid = proc.Id;
                    if (pid <= 4 || pid == _currentPid || pid == (int)targetPid)
                    {
                        continue;
                    }

                    string name = proc.ProcessName;
                    if (string.IsNullOrWhiteSpace(name) || IgnoredBackgroundNames.Contains(name))
                    {
                        continue;
                    }

                    double cpuMs = proc.TotalProcessorTime.TotalMilliseconds;
                    next[pid] = (name, cpuMs);

                    if (_hasBaseline &&
                        denom >= 200.0 &&
                        _prevBackgroundCpuMs.TryGetValue(pid, out var prev) &&
                        string.Equals(prev.Name, name, StringComparison.OrdinalIgnoreCase) &&
                        cpuMs >= prev.CpuMs)
                    {
                        double pct = ((cpuMs - prev.CpuMs) / denom) * 100.0;
                        if (pct > topCpu)
                        {
                            topCpu = pct;
                            topName = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.exe";
                        }
                    }
                }
                catch
                {
                    // System/protected processes may deny TotalProcessorTime access; skip safely.
                }
            }
        }

        return (topName, Math.Clamp(topCpu, 0.0, 100.0), next);
    }

    private static bool IsPowerSaverSchemeActive()
    {
        nint ptr = 0;
        try
        {
            if (PowerGetActiveScheme(0, out ptr) == 0 && ptr != 0)
            {
                Guid active = Marshal.PtrToStructure<Guid>(ptr);
                return active == PowerSaverSchemeGuid;
            }
        }
        catch
        {
            // Ignore power-scheme query failures.
        }
        finally
        {
            if (ptr != 0)
            {
                LocalFree(ptr);
            }
        }

        return false;
    }

    private void EnsurePdhInitialized()
    {
        if (_pdhInitAttempted)
        {
            return;
        }

        _pdhInitAttempted = true;
        try
        {
            (_totalDedicatedVramBytes, _primaryAdapterLuidToken) = QueryPrimaryAdapterVramBytes();
            if (PdhOpenQueryW(null, 0, out _pdhQuery) == 0 && _pdhQuery != 0)
            {
                PdhAddEnglishCounterW(_pdhQuery, @"\GPU Engine(*engtype_3D)\Utilization Percentage", 0, out _gpuEngineCounter);
                PdhAddEnglishCounterW(_pdhQuery, @"\GPU Adapter Memory(*)\Dedicated Usage", 0, out _gpuVramCounter);
                PdhCollectQueryData(_pdhQuery);
                _pdhPrimed = false;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Telemetry", $"Optional GPU PDH counters unavailable: {ex.Message}");
            CleanupPdh();
        }
    }

    private (double? GpuPct, double? VramPct) SampleGpuAndVram()
    {
        if (_pdhQuery == 0)
        {
            return (null, null);
        }

        try
        {
            if (PdhCollectQueryData(_pdhQuery) != 0)
            {
                return (null, null);
            }

            if (!_pdhPrimed)
            {
                _pdhPrimed = true;
                return (null, null);
            }

            double? gpuPct = null;
            if (_gpuEngineCounter != 0)
            {
                double sum = 0.0;
                int validCount = 0;
                foreach ((string name, double val) in ReadPdhCounterArray(_gpuEngineCounter))
                {
                    if (!string.IsNullOrEmpty(_primaryAdapterLuidToken) &&
                        !name.Contains(_primaryAdapterLuidToken, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    sum += val;
                    validCount++;
                }

                if (validCount > 0)
                {
                    gpuPct = Math.Clamp(sum, 0.0, 100.0);
                }
            }

            double? vramPct = null;
            if (_gpuVramCounter != 0 && _totalDedicatedVramBytes > 0)
            {
                double maxUsageBytes = -1.0;
                foreach ((string name, double val) in ReadPdhCounterArray(_gpuVramCounter))
                {
                    if (!string.IsNullOrEmpty(_primaryAdapterLuidToken) &&
                        name.Contains(_primaryAdapterLuidToken, StringComparison.OrdinalIgnoreCase))
                    {
                        maxUsageBytes = Math.Max(maxUsageBytes, val);
                    }
                    else if (string.IsNullOrEmpty(_primaryAdapterLuidToken))
                    {
                        maxUsageBytes = Math.Max(maxUsageBytes, val);
                    }
                }

                if (maxUsageBytes >= 0.0)
                {
                    vramPct = Math.Clamp((maxUsageBytes / _totalDedicatedVramBytes) * 100.0, 0.0, 100.0);
                }
            }

            return (gpuPct, vramPct);
        }
        catch
        {
            return (null, null);
        }
    }

    private static IReadOnlyList<(string Name, double Value)> ReadPdhCounterArray(nint counter)
    {
        uint bufferSize = 0;
        uint itemCount = 0;
        uint status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, 0);
        if (status != PdhMoreData || bufferSize == 0)
        {
            return [];
        }

        nint buffer = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
            status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref bufferSize, ref itemCount, buffer);
            if (status != 0 || itemCount == 0)
            {
                return [];
            }

            int stride = Marshal.SizeOf<PdhFmtCounterValueItemW>();
            List<(string, double)> items = new((int)itemCount);
            for (int i = 0; i < (int)itemCount; i++)
            {
                PdhFmtCounterValueItemW item = Marshal.PtrToStructure<PdhFmtCounterValueItemW>(buffer + (i * stride));
                if (item.Status is 0 or 1)
                {
                    string name = item.NamePtr != 0 ? (Marshal.PtrToStringUni(item.NamePtr) ?? string.Empty) : string.Empty;
                    items.Add((name, item.DoubleValue));
                }
            }
            return items;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (ulong VramBytes, string LuidToken) QueryPrimaryAdapterVramBytes()
    {
        Guid iidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
        nint factory = 0;
        try
        {
            if (CreateDXGIFactory1(ref iidFactory1, out factory) != 0 || factory == 0)
            {
                return (0, string.Empty);
            }

            nint vtable = Marshal.ReadIntPtr(factory);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Fn>(
                Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size));

            ulong bestVram = 0;
            string bestToken = string.Empty;

            for (uint idx = 0; idx < 8; idx++)
            {
                if (enumAdapters1(factory, idx, out nint adapter) != 0 || adapter == 0)
                {
                    break;
                }

                try
                {
                    nint adapterVtbl = Marshal.ReadIntPtr(adapter);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetAdapterDesc1Fn>(
                        Marshal.ReadIntPtr(adapterVtbl, 10 * IntPtr.Size));

                    if (getDesc1(adapter, out DxgiAdapterDesc1 desc) == 0 &&
                        (desc.Flags & DxgiAdapterFlagSoftware) == 0)
                    {
                        ulong vram = desc.DedicatedVideoMemory;
                        if (vram > bestVram)
                        {
                            bestVram = vram;
                            bestToken = $"luid_0x{desc.LuidHigh:X8}_0x{desc.LuidLow:X8}";
                        }
                    }
                }
                finally
                {
                    ReleaseComObject(adapter);
                }
            }

            return (bestVram, bestToken);
        }
        catch
        {
            return (0, string.Empty);
        }
        finally
        {
            if (factory != 0)
            {
                ReleaseComObject(factory);
            }
        }
    }

    private static void ReleaseComObject(nint instance)
    {
        if (instance == 0)
        {
            return;
        }

        nint vtable = Marshal.ReadIntPtr(instance);
        var release = Marshal.GetDelegateForFunctionPointer<ReleaseComFn>(
            Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size));
        release(instance);
    }

    private void CleanupPdh()
    {
        if (_pdhQuery != 0)
        {
            try
            {
                PdhCloseQuery(_pdhQuery);
            }
            catch
            {
                // Ignore PDH cleanup error.
            }
            _pdhQuery = 0;
            _gpuEngineCounter = 0;
            _gpuVramCounter = 0;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CleanupPdh();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FileTimeRaw lpIdleTime,
        out FileTimeRaw lpKernelTime,
        out FileTimeRaw lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(nint process, out ProcessMemoryCounters counters, uint cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(nint userRootPowerKey, out nint activePolicyGuid);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, nuint userData, out nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string fullCounterPath, nuint userData, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        nint counter,
        uint format,
        ref uint bufferSize,
        ref uint itemCount,
        nint itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out nint factory);
}
