using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

internal static class NativeDllInjector
{
    internal static long TryGetStartTimeUtcTicks(Process proc)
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

    internal static string CanonicalizeIfRooted(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        try
        {
            return Path.IsPathRooted(path) ? Path.GetFullPath(path) : path;
        }
        catch
        {
            return path;
        }
    }

    internal static bool IsReparsePointPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            string? current = CanonicalizeIfRooted(path);
            while (!string.IsNullOrWhiteSpace(current))
            {
                FileAttributes attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                DirectoryInfo? parent = Directory.GetParent(current);
                if (parent is null || string.Equals(parent.FullName, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = parent.FullName;
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    internal static FileStream? TryOpenHookReadLockStream(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch
        {
            return null;
        }
    }

    internal static string? ComputeStreamSha256(FileStream stream)
    {
        try
        {
            stream.Position = 0;
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash);
        }
        catch
        {
            return null;
        }
    }

    internal static string? ComputeFileSha256(string path)
    {
        using FileStream? stream = TryOpenHookReadLockStream(path);
        return stream is not null ? ComputeStreamSha256(stream) : null;
    }

    internal static string? TryGetProcessImagePathFromHandle(nint hProcess)
    {
        if (!OperatingSystem.IsWindows() || hProcess == 0)
        {
            return null;
        }

        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            if (NativeEngineWin32.QueryFullProcessImageNameW(hProcess, 0, sb, ref size) && size > 0)
            {
                return CanonicalizeIfRooted(sb.ToString(0, (int)Math.Min(size, (uint)sb.Length)));
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    internal static long? TryGetProcessStartTimeUtcTicksFromHandle(nint hProcess)
    {
        if (!OperatingSystem.IsWindows() || hProcess == 0)
        {
            return null;
        }

        try
        {
            if (NativeEngineWin32.GetProcessTimes(hProcess, out long creationFileTime, out _, out _, out _) && creationFileTime > 0)
            {
                return DateTime.FromFileTimeUtc(creationFileTime).Ticks;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    internal static string? TryGetProcessImagePath(uint pid)
    {
        if (!OperatingSystem.IsWindows() || pid == 0)
        {
            return null;
        }

        nint hProcess = NativeEngineWin32.OpenProcess(NativeEngineWin32.ProcessQueryLimitedInformation, false, pid);
        if (hProcess == 0)
        {
            return null;
        }

        try
        {
            return TryGetProcessImagePathFromHandle(hProcess);
        }
        finally
        {
            NativeEngineWin32.CloseHandle(hProcess);
        }
    }

    internal static bool VerifyOpenedProcessIdentity(
        long expectedStartTimeUtcTicks,
        long? actualStartTimeUtcTicks,
        string expectedExeName,
        string? expectedExePath,
        string? actualImagePath,
        out string error)
    {
        error = string.Empty;

        if (expectedStartTimeUtcTicks != 0 &&
            (!actualStartTimeUtcTicks.HasValue || actualStartTimeUtcTicks.Value != expectedStartTimeUtcTicks))
        {
            error = "Target process start time changed before injection (possible PID reuse); aborting.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(actualImagePath))
        {
            error = "Could not verify target process image path on the opened handle; aborting injection.";
            return false;
        }

        if (NativeEngineService.CheckProtectedExecutable(actualImagePath))
        {
            error = $"Target process '{NativeEngineService.NormalizeExeName(actualImagePath)}' is protected and cannot be hooked.";
            return false;
        }

        string expectedNormalized = NativeEngineService.NormalizeExeName(expectedExeName);
        string actualNormalized = NativeEngineService.NormalizeExeName(actualImagePath);
        if (!string.Equals(actualNormalized, expectedNormalized, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Target process executable changed from '{expectedNormalized}' to '{actualNormalized}'; aborting injection.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedExePath) && Path.IsPathRooted(expectedExePath))
        {
            string canonicalExpected = CanonicalizeIfRooted(expectedExePath);
            string canonicalActual = CanonicalizeIfRooted(actualImagePath);
            if (!string.Equals(canonicalActual, canonicalExpected, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Target process path '{canonicalActual}' does not match expected path '{canonicalExpected}'; aborting injection.";
                return false;
            }
        }

        return true;
    }

    internal static (uint Pid, long StartTimeUtcTicks)? FindRunningProcessIdentity(string normalizedExe, string? expectedExePath)
    {
        string targetNoExt = Path.GetFileNameWithoutExtension(normalizedExe);
        string? canonicalExpected = null;
        if (!string.IsNullOrWhiteSpace(expectedExePath) && Path.IsPathRooted(expectedExePath))
        {
            canonicalExpected = CanonicalizeIfRooted(expectedExePath);
        }

        (uint Pid, long StartTimeUtcTicks)? exactFallback = null;
        (uint Pid, long StartTimeUtcTicks)? fallback = null;

        try
        {
            foreach (Process proc in Process.GetProcessesByName(targetNoExt))
            {
                try
                {
                    if (proc.HasExited)
                    {
                        continue;
                    }

                    uint pid = (uint)proc.Id;
                    var identity = (pid, TryGetStartTimeUtcTicks(proc));
                    bool hasWindow = proc.MainWindowHandle != 0;

                    if (canonicalExpected is not null)
                    {
                        string? actualImagePath = TryGetProcessImagePath(pid);
                        if (string.IsNullOrWhiteSpace(actualImagePath) ||
                            !string.Equals(actualImagePath, canonicalExpected, StringComparison.OrdinalIgnoreCase))
                        {
                            // Fail closed when an explicit expectedExePath is configured.
                            continue;
                        }

                        if (hasWindow)
                        {
                            return identity;
                        }

                        exactFallback ??= identity;
                        continue;
                    }

                    if (hasWindow)
                    {
                        return identity;
                    }

                    fallback ??= identity;
                }
                catch
                {
                    // Ignore inaccessible processes
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore enumeration failure
        }

        return canonicalExpected is not null ? exactFallback : fallback;
    }

    internal static bool IsProcessAlive(uint pid, long startTimeUtcTicks)
    {
        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            return !proc.HasExited && TryGetStartTimeUtcTicks(proc) == startTimeUtcTicks;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryInjectDll(
        IAppLogger logger,
        uint pid,
        long expectedStartTimeUtcTicks,
        string expectedExeName,
        string? expectedExePath,
        string fullDllPath,
        out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            error = "Native DLL injection is only supported on Windows.";
            return false;
        }

        string dllFileName = Path.GetFileName(fullDllPath);
        if (IsModuleLoadedInProcess(pid, fullDllPath))
        {
            logger.Info("NativeEngine", $"Hook DLL '{fullDllPath}' is already loaded in PID {pid}; skipping re-injection.");
            return true;
        }

        nint hProcess = NativeEngineWin32.OpenProcess(
            NativeEngineWin32.ProcessCreateThread |
            NativeEngineWin32.ProcessQueryInformation |
            NativeEngineWin32.ProcessVmOperation |
            NativeEngineWin32.ProcessVmWrite,
            false,
            pid);
        if (hProcess == 0)
        {
            int winErr = Marshal.GetLastWin32Error();
            error = $"OpenProcess failed for PID {pid} (Win32 error {winErr}). Try running Cadence as Administrator if the game is elevated.";
            return false;
        }

        nint remoteMem = 0;
        nint hThread = 0;
        bool shouldFreeRemoteMem = true;
        try
        {
            string? actualImagePath = TryGetProcessImagePathFromHandle(hProcess);
            long? actualStartTicks = TryGetProcessStartTimeUtcTicksFromHandle(hProcess);
            if (!VerifyOpenedProcessIdentity(
                expectedStartTimeUtcTicks,
                actualStartTicks,
                expectedExeName,
                expectedExePath,
                actualImagePath,
                out error))
            {
                logger.Warn("NativeEngine", error);
                return false;
            }

            if (!IsTargetX64Process(hProcess, out string archError))
            {
                error = $"Target process (PID {pid}) is {archError}. Cadence supports x64 games only.";
                return false;
            }

            byte[] pathBytes = Encoding.Unicode.GetBytes(fullDllPath + "\0");
            remoteMem = NativeEngineWin32.VirtualAllocEx(
                hProcess,
                0,
                (nuint)pathBytes.Length,
                NativeEngineWin32.MemCommit | NativeEngineWin32.MemReserve,
                NativeEngineWin32.PageReadWrite);
            if (remoteMem == 0)
            {
                error = $"VirtualAllocEx failed (Win32 error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            if (!NativeEngineWin32.WriteProcessMemory(hProcess, remoteMem, pathBytes, (nuint)pathBytes.Length, out _))
            {
                error = $"WriteProcessMemory failed (Win32 error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            nint hKernel32 = NativeEngineWin32.GetModuleHandleW("kernel32.dll");
            nint loadLibraryAddr = NativeEngineWin32.GetProcAddress(hKernel32, "LoadLibraryW");
            if (loadLibraryAddr == 0)
            {
                error = "Could not resolve kernel32!LoadLibraryW.";
                return false;
            }

            hThread = NativeEngineWin32.CreateRemoteThread(hProcess, 0, 0, loadLibraryAddr, remoteMem, 0, out _);
            if (hThread == 0)
            {
                error = $"CreateRemoteThread failed (Win32 error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            uint waitResult = NativeEngineWin32.WaitForSingleObject(hThread, 3000);
            if (waitResult != NativeEngineWin32.WaitObject0)
            {
                shouldFreeRemoteMem = false;
                error = $"Remote LoadLibraryW thread for PID {pid} timed out or returned status {waitResult}.";
                logger.Warn("NativeEngine", error);
                return false;
            }

            // On x64, GetExitCodeThread truncates 64-bit HMODULEs to 32 bits, so verify module presence
            // via Toolhelp32 snapshot when available (falling back to exit code != 0 only if snapshot fails).
            if (!IsModuleLoadedInProcess(pid, fullDllPath, out bool snapshotSucceeded))
            {
                if (snapshotSucceeded || !NativeEngineWin32.GetExitCodeThread(hThread, out uint exitCode) || exitCode == 0)
                {
                    error = $"Target process (PID {pid}) failed to load '{dllFileName}'. Check antivirus quarantine or anti-cheat restrictions.";
                    logger.Warn("NativeEngine", error);
                    return false;
                }
            }

            return true;
        }
        finally
        {
            if (hThread != 0) NativeEngineWin32.CloseHandle(hThread);
            if (remoteMem != 0 && shouldFreeRemoteMem) NativeEngineWin32.VirtualFreeEx(hProcess, remoteMem, 0, NativeEngineWin32.MemRelease);
            NativeEngineWin32.CloseHandle(hProcess);
        }
    }

    internal static bool IsTargetX64Process(nint hProcess, out string archDescription)
    {
        archDescription = "not x64";
        try
        {
            if (NativeEngineWin32.IsWow64Process2(hProcess, out ushort processMachine, out ushort nativeMachine))
            {
                if (processMachine == NativeEngineWin32.ImageFileMachineUnknown)
                {
                    if (nativeMachine == NativeEngineWin32.ImageFileMachineAmd64)
                    {
                        return true;
                    }

                    archDescription = $"native architecture 0x{nativeMachine:X4}";
                    return false;
                }

                if (processMachine == NativeEngineWin32.ImageFileMachineAmd64)
                {
                    return true;
                }

                archDescription = processMachine == NativeEngineWin32.ImageFileMachineI386 ? "32-bit (x86)" : $"machine 0x{processMachine:X4}";
                return false;
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Fall back to IsWow64Process on older Windows builds.
        }

        if (NativeEngineWin32.IsWow64Process(hProcess, out bool isWow64) && isWow64)
        {
            archDescription = "32-bit (x86)";
            return false;
        }

        return true;
    }

    internal static bool IsModuleLoadedInProcess(uint pid, string expectedFullDllPath) =>
        IsModuleLoadedInProcess(pid, expectedFullDllPath, out _);

    internal static bool IsModuleLoadedInProcess(uint pid, string expectedFullDllPath, out bool snapshotSucceeded)
    {
        snapshotSucceeded = false;
        if (string.IsNullOrWhiteSpace(expectedFullDllPath))
        {
            return false;
        }

        string canonicalExpected = CanonicalizeIfRooted(expectedFullDllPath);
        nint snapshot = NativeEngineWin32.CreateToolhelp32Snapshot(NativeEngineWin32.Th32csSnapModule, pid);
        if (snapshot == 0 || snapshot == NativeEngineWin32.InvalidHandleValue)
        {
            return false;
        }

        try
        {
            snapshotSucceeded = true;
            var entry = new NativeEngineWin32.ModuleEntry32W
            {
                dwSize = (uint)Marshal.SizeOf<NativeEngineWin32.ModuleEntry32W>()
            };

            if (!NativeEngineWin32.Module32FirstW(snapshot, ref entry))
            {
                return false;
            }

            do
            {
                if (!string.IsNullOrWhiteSpace(entry.szExePath) &&
                    string.Equals(CanonicalizeIfRooted(entry.szExePath), canonicalExpected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            } while (NativeEngineWin32.Module32NextW(snapshot, ref entry));

            return false;
        }
        finally
        {
            NativeEngineWin32.CloseHandle(snapshot);
        }
    }
}
