using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class SessionOrchestrator
{
    private static DateTime GetDefaultBootTimestampUtc()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                // SystemTimeOfDayInformation (class 3) returns the kernel BootTime FILETIME
                // which remains invariant across S3 Sleep and S4 Hibernate (unlike TickCount64).
                var info = new SystemTimeOfDayInformation();
                int status = NtQuerySystemInformation(
                    SystemTimeOfDayInformationClass,
                    ref info,
                    System.Runtime.InteropServices.Marshal.SizeOf<SystemTimeOfDayInformation>(),
                    out _);
                if (status == 0 && info.BootTime > 0)
                {
                    return DateTime.FromFileTimeUtc(info.BootTime);
                }
            }
            catch
            {
                // Fall back to TickCount64 estimate below.
            }
        }

        return DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
    }

    private const int SystemTimeOfDayInformationClass = 3;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SystemTimeOfDayInformation
    {
        public long BootTime;
        public long CurrentTime;
        public long TimeZoneBias;
        public uint TimeZoneId;
        public uint Reserved;
        public ulong BootTimeBias;
        public ulong SleepTimeBias;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        ref SystemTimeOfDayInformation systemInformation,
        int systemInformationLength,
        out int returnLength);

    public void RecoverIfNeeded()
    {
        lock (_sync)
        {
            RecoveryState? recovery = _configStore.LoadRecoveryState();
            if (recovery is null)
            {
                return;
            }

            _logger.Warn("Orchestrator", $"Found unclean recovery state for '{recovery.ActiveExeName}'. Restoring...");

            if (recovery.NativeEngineWasActive)
            {
                _nativeEngine.ClearActiveConfig();
            }

            bool isFromPreviousBoot = false;
            if (recovery.BootTimestampUtc.HasValue)
            {
                DateTime currentBootUtc = _bootTimestampProvider();
                if (Math.Abs((currentBootUtc - recovery.BootTimestampUtc.Value).TotalSeconds) > 60.0)
                {
                    isFromPreviousBoot = true;
                    _logger.Warn(
                        "Orchestrator",
                        $"Recovery state for '{recovery.ActiveExeName}' is from a previous OS boot (saved={recovery.BootTimestampUtc.Value:O}, current={currentBootUtc:O}); skipping transient refresh-rate switch while still restoring persistent audio, HDR, GPU VRR, and primary-display state if needed.");
                }
            }

            // Audio, HDR, GPU VRR, and primary-display (CDS_UPDATEREGISTRY) settings persist across OS reboots,
            // so restore them in reverse order even when the recovery file came from a previous boot session.
            if (recovery.AudioDeviceWasChanged &&
                !string.IsNullOrWhiteSpace(recovery.OriginalAudioDeviceId) &&
                _audioService is not null)
            {
                if (!_audioService.SetDefaultOutputDevice(recovery.OriginalAudioDeviceId))
                {
                    _logger.Warn("Orchestrator", $"Skipped audio endpoint recovery for '{recovery.ActiveExeName}' (previous output unavailable).");
                }
            }

            if (recovery.HdrWasChanged && !string.IsNullOrWhiteSpace(recovery.HdrDisplayDeviceName))
            {
                if (!_displayService.SetHdrEnabled(recovery.HdrDisplayDeviceName, recovery.OriginalHdrEnabled))
                {
                    _logger.Warn("Orchestrator", $"Skipped HDR recovery on '{recovery.HdrDisplayDeviceName}' (display unavailable or rejected toggle).");
                }
            }

            if (recovery.VrrWasChanged && _vrrProvider.IsSupported)
            {
                if (!_vrrProvider.TrySetVrrEnabled(recovery.OriginalVrrEnabled))
                {
                    _logger.Warn("Orchestrator", $"Skipped hardware VRR recovery for '{recovery.ActiveExeName}' (driver rejected toggle).");
                }
            }

            bool displayRestored = true;
            if (!isFromPreviousBoot && recovery.RefreshRateWasChanged && recovery.OriginalRefreshRateHz > 0)
            {
                string? targetDisplay = string.IsNullOrWhiteSpace(recovery.DisplayDeviceName)
                    ? null
                    : recovery.DisplayDeviceName;
                DisplayCapabilities caps = targetDisplay is null
                    ? _displayService.GetPrimaryDisplayCapabilities()
                    : _displayService.GetDisplayCapabilities(targetDisplay);
                if (!string.IsNullOrWhiteSpace(recovery.DisplayDeviceName) &&
                    !string.IsNullOrWhiteSpace(caps.DeviceName) &&
                    !string.Equals(recovery.DisplayDeviceName, caps.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Warn(
                        "Orchestrator",
                        $"Skipping refresh-rate recovery for '{recovery.ActiveExeName}': display changed from '{recovery.DisplayDeviceName}' to '{caps.DeviceName}'.");
                }
                else if (!recovery.AppliedRefreshRateHz.HasValue ||
                         DisplayService.IsMatchingOrNtscAliasHz(recovery.AppliedRefreshRateHz.Value, caps.CurrentRefreshRateHz))
                {
                    displayRestored = _displayService.SetRefreshRate(targetDisplay, recovery.OriginalRefreshRateHz);
                }
            }

            if (recovery.PrimaryDisplayWasChanged &&
                !string.IsNullOrWhiteSpace(recovery.OriginalPrimaryDisplayDeviceName))
            {
                if (!_displayService.SetPrimaryDisplay(recovery.OriginalPrimaryDisplayDeviceName))
                {
                    _logger.Warn("Orchestrator", $"Skipped primary-display recovery to '{recovery.OriginalPrimaryDisplayDeviceName}' (display disconnected or rejected switch).");
                    displayRestored = false;
                }
            }

            if (displayRestored)
            {
                _configStore.ClearRecoveryState();
            }
        }
    }

    private static string FormatDisplayLabel(DisplayCapabilities caps, int activeHz)
    {
        string name = string.IsNullOrWhiteSpace(caps.DeviceName) ? "Primary Display" : caps.DeviceName.Trim();
        int hz = activeHz > 0 ? activeHz : caps.CurrentRefreshRateHz;
        if (caps.Width > 0 && caps.Height > 0 && hz > 0)
        {
            return $"{name} ({caps.Width}x{caps.Height} @ {hz}Hz)";
        }
        return hz > 0 ? $"{name} ({hz}Hz)" : name;
    }

    private string ResolveTargetDisplayDeviceName(GameProfile profile, DisplayCapabilities primaryCaps)
    {
        if (string.IsNullOrWhiteSpace(profile.TargetDisplayDeviceName))
        {
            return primaryCaps.DeviceName;
        }

        IReadOnlyList<DisplayInfo> available = _displayService.GetAvailableDisplays();
        bool found = available.Any(d =>
            string.Equals(d.DeviceName, profile.TargetDisplayDeviceName, StringComparison.OrdinalIgnoreCase));
        if (found)
        {
            return profile.TargetDisplayDeviceName;
        }

        _logger.Warn("Orchestrator", $"Target display '{profile.TargetDisplayDeviceName}' is disconnected; falling back to primary display.");
        return primaryCaps.DeviceName;
    }

    private DisplayCapabilities GetActiveTargetDisplayCapabilities()
    {
        string target = !string.IsNullOrWhiteSpace(_preparedTargetDisplay)
            ? _preparedTargetDisplay
            : (_activeProfile?.TargetDisplayDeviceName ?? string.Empty);
        return string.IsNullOrWhiteSpace(target)
            ? _displayService.GetPrimaryDisplayCapabilities()
            : _displayService.GetDisplayCapabilities(target);
    }

    private bool ApplySessionEnvironmentLocked(GameProfile profile, string exeName, out string? errorMessage)
    {
        errorMessage = null;
        DisplayCapabilities primaryCaps = _displayService.GetPrimaryDisplayCapabilities();
        string targetDisplay = ResolveTargetDisplayDeviceName(profile, primaryCaps);
        string? targetDeviceArg = string.IsNullOrWhiteSpace(targetDisplay) ? null : targetDisplay;

        DisplayCapabilities caps = targetDeviceArg is null
            ? primaryCaps
            : _displayService.GetDisplayCapabilities(targetDeviceArg);
        if (!caps.IsModeSupported(profile.TargetFpsMode, profile.SyncStrategy))
        {
            errorMessage = $"Display does not support {profile.TargetFpsMode} ({profile.SyncStrategy}).";
            return false;
        }

        int? targetHz = profile.SyncStrategy == SyncStrategy.Vrr
            ? caps.GetBestVrrCeilingHz(profile.TargetFpsMode, profile.CustomTargetFps)
            : caps.GetBestRefreshRateHz(profile.TargetFpsMode, profile.SyncStrategy);

        bool needsPrimaryChange =
            profile.MakeTargetDisplayPrimary &&
            !string.IsNullOrWhiteSpace(targetDisplay) &&
            !string.IsNullOrWhiteSpace(primaryCaps.DeviceName) &&
            !string.Equals(targetDisplay, primaryCaps.DeviceName, StringComparison.OrdinalIgnoreCase);

        bool needsHzChange = targetHz.HasValue && targetHz.Value != caps.CurrentRefreshRateHz;
        bool desiredVrr = (profile.SyncStrategy == SyncStrategy.Vrr);
        bool originalVrr = _vrrProvider.IsSupported && _vrrProvider.IsVrrEnabled();
        bool needsVrrChange = _vrrProvider.IsSupported && (originalVrr != desiredVrr);

        bool needsHdrChange = false;
        bool originalHdr = false;
        bool desiredHdr = false;
        if (profile.HdrMode is ProfileHdrMode.ForceOn or ProfileHdrMode.ForceOff)
        {
            bool? currentHdr = _displayService.GetHdrEnabled(targetDeviceArg);
            if (currentHdr.HasValue)
            {
                originalHdr = currentHdr.Value;
                desiredHdr = profile.HdrMode == ProfileHdrMode.ForceOn;
                needsHdrChange = originalHdr != desiredHdr;
            }
        }

        bool needsAudioChange = false;
        string? originalAudioId = null;
        if (_audioService is not null && !string.IsNullOrWhiteSpace(profile.TargetAudioDeviceId))
        {
            IReadOnlyList<AudioEndpointInfo> outputs = _audioService.GetOutputDevices();
            bool exists = outputs.Any(o =>
                string.Equals(o.Id, profile.TargetAudioDeviceId, StringComparison.OrdinalIgnoreCase));
            if (exists)
            {
                originalAudioId = _audioService.GetDefaultOutputDeviceId();
                needsAudioChange = !string.Equals(originalAudioId, profile.TargetAudioDeviceId, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                _logger.Warn("Orchestrator", $"Target audio device '{profile.TargetAudioDeviceId}' not found; keeping system default.");
            }
        }

        var recovery = new RecoveryState
        {
            OriginalRefreshRateHz = caps.CurrentRefreshRateHz,
            AppliedRefreshRateHz = needsHzChange ? targetHz : null,
            ActiveExeName = exeName,
            RefreshRateWasChanged = needsHzChange,
            NativeEngineWasActive = false,
            VrrWasChanged = needsVrrChange,
            OriginalVrrEnabled = originalVrr,
            PrimaryDisplayWasChanged = needsPrimaryChange,
            OriginalPrimaryDisplayDeviceName = needsPrimaryChange ? primaryCaps.DeviceName : null,
            HdrWasChanged = needsHdrChange,
            OriginalHdrEnabled = originalHdr,
            HdrDisplayDeviceName = needsHdrChange ? targetDisplay : null,
            AudioDeviceWasChanged = needsAudioChange,
            OriginalAudioDeviceId = needsAudioChange ? originalAudioId : null,
            SavedAtUtc = DateTime.UtcNow,
            BootTimestampUtc = _bootTimestampProvider(),
            DisplayDeviceName = targetDisplay
        };
        _configStore.SaveRecoveryStateAtomic(recovery);

        // Exact apply order: Primary -> Hz -> VRR -> HDR -> Audio
        if (needsPrimaryChange && !_displayService.SetPrimaryDisplay(targetDisplay))
        {
            recovery.PrimaryDisplayWasChanged = false;
            recovery.OriginalPrimaryDisplayDeviceName = null;
            _configStore.SaveRecoveryStateAtomic(recovery);
            _logger.Warn("Orchestrator", $"Could not switch primary display to '{targetDisplay}'.");
        }

        DisplayCapabilities postCaps = caps;
        int activeHz = targetHz ?? (caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz);
        if (needsHzChange && targetHz.HasValue)
        {
            if (!_displayService.SetRefreshRate(targetDeviceArg, targetHz.Value))
            {
                recovery.RefreshRateWasChanged = false;
                recovery.AppliedRefreshRateHz = null;
                _configStore.SaveRecoveryStateAtomic(recovery);
                _logger.Warn("Orchestrator", $"Could not switch display to {targetHz.Value}Hz; continuing with native frame pacing.");
                activeHz = caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz;
            }
            else
            {
                // Re-query live display timing after switching Hz so NTSC TVs reporting nominal 60/120Hz
                // but running 59.94/119.88Hz get exact rational pacing (59.94 / 39.96 / 29.97 FPS).
                postCaps = targetDeviceArg is null
                    ? _displayService.GetPrimaryDisplayCapabilities()
                    : _displayService.GetDisplayCapabilities(targetDeviceArg);
                activeHz = postCaps.CurrentRefreshRateHz > 0 ? postCaps.CurrentRefreshRateHz : targetHz.Value;
            }
        }

        if (needsVrrChange && !_vrrProvider.TrySetVrrEnabled(desiredVrr))
        {
            recovery.VrrWasChanged = false;
            _configStore.SaveRecoveryStateAtomic(recovery);
            _logger.Warn("Orchestrator", $"Could not toggle hardware VRR to {desiredVrr}.");
        }

        if (needsHdrChange && !_displayService.SetHdrEnabled(targetDeviceArg, desiredHdr))
        {
            recovery.HdrWasChanged = false;
            recovery.HdrDisplayDeviceName = null;
            _configStore.SaveRecoveryStateAtomic(recovery);
            _logger.Warn("Orchestrator", $"Could not toggle HDR to {desiredHdr} on '{targetDisplay}'.");
        }

        if (needsAudioChange && _audioService is not null && !_audioService.SetDefaultOutputDevice(profile.TargetAudioDeviceId))
        {
            recovery.AudioDeviceWasChanged = false;
            recovery.OriginalAudioDeviceId = null;
            _configStore.SaveRecoveryStateAtomic(recovery);
            _logger.Warn("Orchestrator", $"Could not switch default audio device to '{profile.TargetAudioDeviceId}'.");
        }

        _environmentPreparedForExe = exeName;
        _preparedTargetDisplay = targetDisplay;
        _preparedTargetHz = targetHz;
        _preparedActiveHz = activeHz;
        _preparedDisplayCaps = postCaps;
        return true;
    }

    private void RestoreSessionEnvironmentLocked(bool restoreRefreshRate)
    {
        bool allRestored = true;
        RecoveryState? recovery = _configStore.LoadRecoveryState();
        if (recovery is not null)
        {
            // Exact reverse restore order: Audio -> HDR -> VRR -> Hz -> Primary
            if (recovery.AudioDeviceWasChanged)
            {
                if (string.IsNullOrWhiteSpace(recovery.OriginalAudioDeviceId) || _audioService is null)
                {
                    recovery.AudioDeviceWasChanged = false;
                    recovery.OriginalAudioDeviceId = null;
                }
                else if (_audioService.SetDefaultOutputDevice(recovery.OriginalAudioDeviceId))
                {
                    recovery.AudioDeviceWasChanged = false;
                    recovery.OriginalAudioDeviceId = null;
                }
                else
                {
                    _logger.Warn("Orchestrator", $"Failed restoring default audio output '{recovery.OriginalAudioDeviceId}'; preserving recovery state.");
                    allRestored = false;
                }
            }

            if (recovery.HdrWasChanged)
            {
                if (string.IsNullOrWhiteSpace(recovery.HdrDisplayDeviceName))
                {
                    recovery.HdrWasChanged = false;
                    recovery.HdrDisplayDeviceName = null;
                }
                else if (_displayService.SetHdrEnabled(recovery.HdrDisplayDeviceName, recovery.OriginalHdrEnabled))
                {
                    recovery.HdrWasChanged = false;
                    recovery.HdrDisplayDeviceName = null;
                }
                else
                {
                    _logger.Warn("Orchestrator", $"Failed restoring HDR state on '{recovery.HdrDisplayDeviceName}'; preserving recovery state.");
                    allRestored = false;
                }
            }

            if (recovery.VrrWasChanged)
            {
                if (!_vrrProvider.IsSupported)
                {
                    recovery.VrrWasChanged = false;
                }
                else if (_vrrProvider.TrySetVrrEnabled(recovery.OriginalVrrEnabled))
                {
                    recovery.VrrWasChanged = false;
                }
                else
                {
                    _logger.Warn("Orchestrator", $"Failed restoring hardware VRR to {recovery.OriginalVrrEnabled}; preserving recovery state.");
                    allRestored = false;
                }
            }

            if (recovery.RefreshRateWasChanged)
            {
                if (recovery.OriginalRefreshRateHz <= 0 || !restoreRefreshRate)
                {
                    recovery.RefreshRateWasChanged = false;
                    recovery.AppliedRefreshRateHz = null;
                }
                else
                {
                    string? targetDisplay = string.IsNullOrWhiteSpace(recovery.DisplayDeviceName)
                        ? null
                        : recovery.DisplayDeviceName;
                    if (_displayService.SetRefreshRate(targetDisplay, recovery.OriginalRefreshRateHz))
                    {
                        recovery.RefreshRateWasChanged = false;
                        recovery.AppliedRefreshRateHz = null;
                    }
                    else
                    {
                        _logger.Warn("Orchestrator", $"Failed restoring refresh rate {recovery.OriginalRefreshRateHz}Hz on '{targetDisplay ?? "primary"}'; preserving recovery state.");
                        allRestored = false;
                    }
                }
            }

            if (recovery.PrimaryDisplayWasChanged)
            {
                if (string.IsNullOrWhiteSpace(recovery.OriginalPrimaryDisplayDeviceName))
                {
                    recovery.PrimaryDisplayWasChanged = false;
                    recovery.OriginalPrimaryDisplayDeviceName = null;
                }
                else if (_displayService.SetPrimaryDisplay(recovery.OriginalPrimaryDisplayDeviceName))
                {
                    recovery.PrimaryDisplayWasChanged = false;
                    recovery.OriginalPrimaryDisplayDeviceName = null;
                }
                else
                {
                    _logger.Warn("Orchestrator", $"Failed restoring primary display to '{recovery.OriginalPrimaryDisplayDeviceName}'; preserving recovery state.");
                    allRestored = false;
                }
            }
        }

        if (recovery is null || allRestored)
        {
            _configStore.ClearRecoveryState();
        }
        else
        {
            _configStore.SaveRecoveryStateAtomic(recovery);
        }

        _environmentPreparedForExe = null;
        _preparedTargetDisplay = string.Empty;
        _preparedTargetHz = null;
        _preparedActiveHz = 0;
        _preparedDisplayCaps = null;
    }
}
