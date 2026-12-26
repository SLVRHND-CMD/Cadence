using System.Runtime.InteropServices;
using System.Security.Principal;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

internal sealed unsafe class MemoryMappedIpcStore : INativeIpcStore
{
    private nint _mappingHandle;
    private byte* _viewPtr;
    private uint _stabilitySequence;

    public bool IsInitialized => _viewPtr != null;

    public bool TryInitialize(IAppLogger logger)
    {
        if (_viewPtr != null)
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        nint securityDescriptor = 0;
        try
        {
            string? userSid = null;
            using (WindowsIdentity current = WindowsIdentity.GetCurrent())
            {
                userSid = current.User?.Value;
            }

            if (string.IsNullOrWhiteSpace(userSid))
            {
                logger.Error("NativeEngine", "Could not resolve current Windows user SID for shared-memory IPC ACL; failing closed.");
                return false;
            }

            // Grant full mapping access strictly to SYSTEM, Administrators, and the current user SID,
            // with a Medium Mandatory Integrity Label so standard-user (Medium IL) games owned by this
            // user can connect even when ConsoleMode Pro runs elevated (High IL).
            string sddl = $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{userSid})S:(ML;;NW;;;ME)";
            if (!NativeEngineWin32.ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    sddl,
                    NativeEngineWin32.SddlRevision1,
                    out securityDescriptor,
                    out _))
            {
                logger.Error("NativeEngine", $"Failed to build shared-memory IPC security descriptor (Win32 error {Marshal.GetLastWin32Error()}); failing closed.");
                return false;
            }

            uint size = (uint)sizeof(NativeIpcBlock);
            var sa = new NativeEngineWin32.SecurityAttributes
            {
                nLength = (uint)Marshal.SizeOf<NativeEngineWin32.SecurityAttributes>(),
                lpSecurityDescriptor = securityDescriptor,
                bInheritHandle = false
            };
            nint hMap = NativeEngineWin32.CreateFileMappingW(
                NativeEngineWin32.InvalidHandleValue,
                ref sa,
                NativeEngineWin32.PageReadWrite,
                0,
                size,
                NativeIpcBlock.SharedMemoryName);
            int createErr = Marshal.GetLastWin32Error();

            if (hMap == 0)
            {
                logger.Error("NativeEngine", $"CreateFileMappingW failed (Win32 error {createErr}).");
                return false;
            }

            if (createErr == NativeEngineWin32.ErrorAlreadyExists)
            {
                NativeEngineWin32.CloseHandle(hMap);
                logger.Error("NativeEngine", "Shared-memory IPC section already exists (possible squatting or another instance); refusing to attach.");
                return false;
            }

            nint view = NativeEngineWin32.MapViewOfFile(hMap, NativeEngineWin32.FileMapAllAccess, 0, 0, size);
            if (view == 0)
            {
                int err = Marshal.GetLastWin32Error();
                NativeEngineWin32.CloseHandle(hMap);
                logger.Error("NativeEngine", $"MapViewOfFile failed (Win32 error {err}).");
                return false;
            }

            _mappingHandle = hMap;
            _viewPtr = (byte*)view;
            return true;
        }
        catch (Exception ex)
        {
            logger.Error("NativeEngine", "Failed to create shared-memory IPC mapping.", ex);
            Dispose();
            return false;
        }
        finally
        {
            if (securityDescriptor != 0)
            {
                NativeEngineWin32.LocalFree(securityDescriptor);
            }
        }
    }

    public NativeIpcBlock Read()
    {
        if (_viewPtr == null)
        {
            return default;
        }

        Thread.MemoryBarrier();
        NativeIpcBlock snapshot = *(NativeIpcBlock*)_viewPtr;
        Thread.MemoryBarrier();
        return snapshot;
    }

    public void Write(in NativeIpcBlock block)
    {
        if (_viewPtr == null)
        {
            return;
        }

        *(NativeIpcBlock*)_viewPtr = block;
        Thread.MemoryBarrier();
    }

    public void WriteHostConfig(uint publishEvenSequence, in NativeHostConfigPayload payload, bool resetOverlayOverrides, uint targetSyncInterval = 0, uint overlayChordPreset = 0, uint overlayKeyboardHotkey = 0)
    {
        if (_viewPtr == null)
        {
            return;
        }

        // Odd/even seqlock: publish odd sequence before mutating bytes 12..31, 184..187, and 204..211,
        // then publish even sequence afterward so C++ never latches torn rational FPS pairs
        // and host writes never overwrite hook-owned telemetry (bytes 32..71, 96..139, 188..203).
        uint oddSeq = publishEvenSequence - 1u;
        Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.ConfigSequenceOffset), oddSeq);
        Thread.MemoryBarrier();

        *(NativeHostConfigPayload*)(_viewPtr + NativeIpcBlock.HostConfigPayloadOffset) = payload;
        Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.TargetSyncIntervalOffset), targetSyncInterval);
        Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.OverlayChordPresetOffset), overlayChordPreset);
        Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.OverlayKeyboardHotkeyOffset), overlayKeyboardHotkey);
        if (resetOverlayOverrides)
        {
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.OverlayCommandSequenceOffset), 0u);
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.OverlayVisibleOffset), 0u);
        }

        Thread.MemoryBarrier();
        Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.ConfigSequenceOffset), publishEvenSequence);
    }

    public void WriteStabilitySnapshot(in NativeStabilityIpcPayload payload)
    {
        if (_viewPtr == null)
        {
            return;
        }

        _stabilitySequence += 2u;
        uint oddSeq = _stabilitySequence - 1u;
        Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.StabilitySequenceOffset), oddSeq);
        Thread.MemoryBarrier();

        *(NativeStabilityIpcPayload*)(_viewPtr + NativeIpcBlock.StabilityPayloadOffset) = payload;

        Thread.MemoryBarrier();
        Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.StabilitySequenceOffset), _stabilitySequence);
    }

    public void Dispose()
    {
        if (_viewPtr != null)
        {
            NativeEngineWin32.UnmapViewOfFile((nint)_viewPtr);
            _viewPtr = null;
        }

        if (_mappingHandle != 0)
        {
            NativeEngineWin32.CloseHandle(_mappingHandle);
            _mappingHandle = 0;
        }
    }
}
