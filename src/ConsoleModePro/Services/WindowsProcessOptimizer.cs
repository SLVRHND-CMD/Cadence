using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class NoOpProcessOptimizer : IProcessOptimizer
{
    public ProcessOptimizationResult Apply(uint pid, string exeName) =>
        new(false, StabilityOptimizationFlags.None, "Process optimization disabled.");

    public bool Restore(uint pid) => false;

    public StabilityOptimizationFlags GetAppliedFlags(uint pid) => StabilityOptimizationFlags.None;
}

public sealed class WindowsProcessOptimizer : IProcessOptimizer
{
    private sealed class SavedProcessState
    {
        public StabilityOptimizationFlags Flags { get; set; }
        public nuint OriginalAffinityMask { get; set; }
        public bool AffinityModified { get; set; }
        public uint OriginalPriorityClass { get; set; }
        public bool PriorityModified { get; set; }
        public bool EcoQosModified { get; set; }
        public long StartTimeUtcTicks { get; set; }
    }

    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private const uint IdlePriorityClass = 0x00000040;
    private const uint BelowNormalPriorityClass = 0x00004000;
    private const uint NormalPriorityClass = 0x00000020;
    private const uint AboveNormalPriorityClass = 0x00008000;

    private const int ProcessPowerThrottlingClass = 4;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    private readonly IAppLogger _logger;
    private readonly Dictionary<uint, SavedProcessState> _savedStates = [];
    private readonly object _sync = new();

    public WindowsProcessOptimizer(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public ProcessOptimizationResult Apply(uint pid, string exeName)
    {
        if (!OperatingSystem.IsWindows() || pid == 0)
        {
            return new ProcessOptimizationResult(false, StabilityOptimizationFlags.None, "Unsupported platform or invalid PID.");
        }

        string normalized = NativeEngineService.NormalizeExeName(exeName);
        if (NativeEngineService.CheckProtectedExecutable(normalized))
        {
            _logger.Warn("Optimizer", $"Blocked process optimization on protected executable '{normalized}'.");
            return new ProcessOptimizationResult(false, StabilityOptimizationFlags.None, $"Blocked protected executable '{normalized}'.");
        }

        lock (_sync)
        {
            if (_savedStates.Count > 32)
            {
                PruneStaleStatesLocked();
            }

            nint handle = OpenTargetProcess(pid);
            if (handle == 0)
            {
                _logger.Warn("Optimizer", $"Unable to open '{normalized}' (PID {pid}) for scheduling optimization (error={Marshal.GetLastWin32Error()}).");
                return new ProcessOptimizationResult(false, StabilityOptimizationFlags.None, "Insufficient permissions to optimize process.");
            }

            var saved = new SavedProcessState();
            try
            {
                if (!TryGetProcessCreationTimeTicks(handle, out long startTicks))
                {
                    _logger.Warn("Optimizer", $"Unable to read creation time for '{normalized}' (PID {pid}); skipping optimization.");
                    return new ProcessOptimizationResult(false, StabilityOptimizationFlags.None, "Could not verify target process identity.");
                }

                string? actualImagePath = TryGetProcessImagePath(handle);
                if (!string.IsNullOrWhiteSpace(actualImagePath) && NativeEngineService.CheckProtectedExecutable(actualImagePath))
                {
                    _logger.Warn("Optimizer", $"Blocked process optimization on protected executable '{actualImagePath}' (PID {pid}).");
                    return new ProcessOptimizationResult(false, StabilityOptimizationFlags.None, $"Blocked protected executable '{NativeEngineService.NormalizeExeName(actualImagePath)}'.");
                }

                if (_savedStates.TryGetValue(pid, out SavedProcessState? existing))
                {
                    if (existing.StartTimeUtcTicks == startTicks)
                    {
                        return new ProcessOptimizationResult(
                            existing.Flags != StabilityOptimizationFlags.None,
                            existing.Flags,
                            FormatSummary(existing.Flags));
                    }

                    _savedStates.Remove(pid);
                }

                saved.StartTimeUtcTicks = startTicks;

                // 1. Pin to P-cores on hybrid Intel CPUs (leaves homogeneous CPUs unrestricted)
                IReadOnlyList<CpuCoreInfo> cores = QueryCpuSetTopology();
                (nuint pCoreMask, int pCoreCount, int totalCores, bool isHybrid) = CpuTopologyAnalyzer.ComputePCoreMask(cores);
                if (isHybrid && pCoreMask != 0 &&
                    GetProcessAffinityMask(handle, out nuint processAffinity, out nuint systemAffinity))
                {
                    nuint desiredMask = pCoreMask & systemAffinity;
                    if (desiredMask != 0 && desiredMask != processAffinity && SetProcessAffinityMask(handle, desiredMask))
                    {
                        saved.OriginalAffinityMask = processAffinity;
                        saved.AffinityModified = true;
                        saved.Flags |= StabilityOptimizationFlags.CpuAffinityOptimized;
                        _logger.Info("Optimizer", $"Pinned '{normalized}' (PID {pid}) to {pCoreCount}/{totalCores} P-core logical threads (mask=0x{desiredMask:X}).");
                    }
                }

                // 2. Boost Normal/BelowNormal/Idle priority -> AboveNormal (never downgrade High/Realtime)
                uint currentPriority = GetPriorityClass(handle);
                if (currentPriority is NormalPriorityClass or BelowNormalPriorityClass or IdlePriorityClass)
                {
                    if (SetPriorityClass(handle, AboveNormalPriorityClass))
                    {
                        saved.OriginalPriorityClass = currentPriority;
                        saved.PriorityModified = true;
                        saved.Flags |= StabilityOptimizationFlags.ProcessPriorityBoosted;
                    }
                }

                // 3. Disable Windows EcoQoS power throttling on the active game process
                var throttling = new ProcessPowerThrottlingState
                {
                    Version = 1,
                    ControlMask = ProcessPowerThrottlingExecutionSpeed,
                    StateMask = 0
                };
                if (SetProcessInformation(
                    handle,
                    ProcessPowerThrottlingClass,
                    ref throttling,
                    (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
                {
                    saved.EcoQosModified = true;
                    saved.Flags |= StabilityOptimizationFlags.EcoQosDisabled;
                }

                if (saved.Flags != StabilityOptimizationFlags.None)
                {
                    _savedStates[pid] = saved;
                }

                string summary = FormatSummary(saved.Flags);
                if (saved.Flags != StabilityOptimizationFlags.None)
                {
                    _logger.Info("Optimizer", $"Applied scheduling boost to '{normalized}' (PID {pid}): {summary}.");
                }

                return new ProcessOptimizationResult(saved.Flags != StabilityOptimizationFlags.None, saved.Flags, summary);
            }
            catch (Exception ex)
            {
                _logger.Warn("Optimizer", $"Process optimization failed for PID {pid}: {ex.Message}");
                return new ProcessOptimizationResult(false, StabilityOptimizationFlags.None, "Optimization failed safely.");
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    public bool Restore(uint pid)
    {
        if (!OperatingSystem.IsWindows() || pid == 0)
        {
            return false;
        }

        SavedProcessState? saved;
        lock (_sync)
        {
            if (!_savedStates.Remove(pid, out saved))
            {
                return false;
            }
        }

        nint handle = OpenTargetProcess(pid);
        if (handle == 0)
        {
            // Process already exited cleanly.
            return true;
        }

        try
        {
            if (!TryGetProcessCreationTimeTicks(handle, out long currentStartTicks) ||
                currentStartTicks != saved.StartTimeUtcTicks)
            {
                _logger.Warn("Optimizer", $"Skipping scheduling restore for PID {pid}: process creation time changed (PID reused).");
                return false;
            }

            if (saved.AffinityModified && saved.OriginalAffinityMask != 0)
            {
                SetProcessAffinityMask(handle, saved.OriginalAffinityMask);
            }

            if (saved.PriorityModified && saved.OriginalPriorityClass != 0)
            {
                SetPriorityClass(handle, saved.OriginalPriorityClass);
            }

            if (saved.EcoQosModified)
            {
                var resetThrottling = new ProcessPowerThrottlingState
                {
                    Version = 1,
                    ControlMask = 0,
                    StateMask = 0
                };
                SetProcessInformation(
                    handle,
                    ProcessPowerThrottlingClass,
                    ref resetThrottling,
                    (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
            }

            _logger.Info("Optimizer", $"Restored original scheduling state for PID {pid}.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("Optimizer", $"Could not restore scheduling state for PID {pid}: {ex.Message}");
            return false;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public StabilityOptimizationFlags GetAppliedFlags(uint pid)
    {
        lock (_sync)
        {
            return _savedStates.TryGetValue(pid, out SavedProcessState? saved)
                ? saved.Flags
                : StabilityOptimizationFlags.None;
        }
    }

    private static string FormatSummary(StabilityOptimizationFlags flags)
    {
        if (flags == StabilityOptimizationFlags.None)
        {
            return "Standard OS scheduling";
        }

        List<string> parts = [];
        if (flags.HasFlag(StabilityOptimizationFlags.CpuAffinityOptimized)) parts.Add("P-Core Affinity");
        if (flags.HasFlag(StabilityOptimizationFlags.ProcessPriorityBoosted)) parts.Add("AboveNormal Priority");
        if (flags.HasFlag(StabilityOptimizationFlags.EcoQosDisabled)) parts.Add("EcoQoS Off");
        return string.Join(" + ", parts);
    }

    private static nint OpenTargetProcess(uint pid)
    {
        nint handle = OpenProcess(ProcessQueryInformation | ProcessSetInformation, false, pid);
        if (handle == 0)
        {
            handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetInformation, false, pid);
        }
        return handle;
    }

    private static IReadOnlyList<CpuCoreInfo> QueryCpuSetTopology()
    {
        GetSystemCpuSetInformation(0, 0, out uint neededBytes, 0, 0);
        if (neededBytes == 0)
        {
            return [];
        }

        nint buffer = Marshal.AllocHGlobal((int)neededBytes);
        try
        {
            if (!GetSystemCpuSetInformation(buffer, neededBytes, out uint returnedBytes, 0, 0))
            {
                return [];
            }

            List<CpuCoreInfo> cores = [];
            int offset = 0;
            int total = (int)returnedBytes;
            while (offset + 20 <= total)
            {
                int entrySize = Marshal.ReadInt32(buffer, offset);
                int entryType = Marshal.ReadInt32(buffer, offset + 4);
                if (entrySize <= 0 || offset + entrySize > total)
                {
                    break;
                }

                if (entryType == 0) // CpuSetInformation
                {
                    uint id = unchecked((uint)Marshal.ReadInt32(buffer, offset + 8));
                    ushort group = unchecked((ushort)Marshal.ReadInt16(buffer, offset + 12));
                    byte logicalIdx = Marshal.ReadByte(buffer, offset + 14);
                    byte efficiencyClass = Marshal.ReadByte(buffer, offset + 18);
                    cores.Add(new CpuCoreInfo(id, group, logicalIdx, efficiencyClass));
                }

                offset += entrySize;
            }

            return cores;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(nint hProcess, out nuint lpProcessAffinityMask, out nuint lpSystemAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessAffinityMask(nint hProcess, nuint dwProcessAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetPriorityClass(nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(nint hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        nint hProcess,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        uint processInformationSize);

    private static bool TryGetProcessCreationTimeTicks(nint handle, out long creationTicks)
    {
        creationTicks = 0;
        if (!GetProcessTimes(handle, out long creation, out _, out _, out _))
        {
            return false;
        }
        creationTicks = creation;
        return creation > 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        nint hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    private void PruneStaleStatesLocked()
    {
        List<uint> stale = [];
        foreach ((uint pid, SavedProcessState state) in _savedStates)
        {
            nint handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == 0)
            {
                stale.Add(pid);
                continue;
            }

            try
            {
                if (!TryGetProcessCreationTimeTicks(handle, out long currentTicks) ||
                    currentTicks != state.StartTimeUtcTicks)
                {
                    stale.Add(pid);
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        foreach (uint pid in stale)
        {
            _savedStates.Remove(pid);
        }
    }

    private static string? TryGetProcessImagePath(nint handle)
    {
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, sb, ref size) && size > 0)
            {
                return sb.ToString(0, (int)Math.Min(size, (uint)sb.Length));
            }
        }
        catch
        {
            // Best-effort verification; fall through.
        }

        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        nint hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemCpuSetInformation(
        nint information,
        uint bufferLength,
        out uint returnedLength,
        nint process,
        uint flags);
}
