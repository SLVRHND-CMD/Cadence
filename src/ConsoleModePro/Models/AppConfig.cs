namespace ConsoleModePro.Models;

public sealed class GlobalSettings
{
    public bool StartWithWindows { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool RestoreRefreshRateOnExit { get; set; } = true;
    public bool ShowTrayNotifications { get; set; } = true;
    public bool EnableInGameOverlay { get; set; } = true;
    public bool ShowAmdUpscalerTools { get; set; } = false;
    public string OptiScalerLibraryDirectory { get; set; } = string.Empty;
    public string Fsr4OverrideLibraryDirectory { get; set; } = string.Empty;
    public string DlssLibraryDirectory { get; set; } = string.Empty;
    public Fsr4GpuTier PreferredFsr4GpuTier { get; set; } = Fsr4GpuTier.Rx6000;
    public SyncStrategy DefaultSyncStrategy { get; set; } = SyncStrategy.FixedIntegerRefresh;
    public int QuickActivateDelaySeconds { get; set; } = 5;
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public ControllerGlyphStyle ControllerGlyphs { get; set; } = ControllerGlyphStyle.Xbox;
    public OverlayChordPreset OverlayChordPreset { get; set; } = OverlayChordPreset.Default;
    public OverlayKeyboardHotkey OverlayKeyboardHotkey { get; set; } = OverlayKeyboardHotkey.AltC;
    public bool RedactBackgroundProcessInReports { get; set; } = false;
    public bool AdvancedUiMode { get; set; } = false;

    public GlobalSettings Clone() => (GlobalSettings)MemberwiseClone();
}

public sealed class AppConfig
{
    public GlobalSettings Global { get; set; } = new();
    public List<GameProfile> Profiles { get; set; } = [];
}

public sealed class RecoveryState
{
    public int OriginalRefreshRateHz { get; set; }
    public int? AppliedRefreshRateHz { get; set; }
    public string ActiveExeName { get; set; } = string.Empty;
    public bool RefreshRateWasChanged { get; set; }
    public bool NativeEngineWasActive { get; set; }
    public bool VrrWasChanged { get; set; }
    public bool OriginalVrrEnabled { get; set; }
    public bool PrimaryDisplayWasChanged { get; set; }
    public string? OriginalPrimaryDisplayDeviceName { get; set; }
    public bool HdrWasChanged { get; set; }
    public bool OriginalHdrEnabled { get; set; }
    public string? HdrDisplayDeviceName { get; set; }
    public bool AudioDeviceWasChanged { get; set; }
    public string? OriginalAudioDeviceId { get; set; }
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? BootTimestampUtc { get; set; }
    public string? DisplayDeviceName { get; set; }
}
