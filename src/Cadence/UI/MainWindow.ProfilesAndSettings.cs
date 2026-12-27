using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Cadence.Models;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Microsoft.Win32;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using CheckBox = System.Windows.Controls.CheckBox;
using Clipboard = System.Windows.Clipboard;
using ComboBox = System.Windows.Controls.ComboBox;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;
using RadioButton = System.Windows.Controls.RadioButton;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace Cadence.UI;

public partial class MainWindow
{
    private void LoadGlobalSettingsUi()
    {
        _suppressUiEvents = true;
        StartWithWindowsCheck.IsChecked = _startupService.IsStartWithWindowsEnabled();
        RestoreRefreshCheck.IsChecked = _config.Global.RestoreRefreshRateOnExit;
        GlobalOverlayEnableCheck.IsChecked = _config.Global.EnableInGameOverlay;
        RedactReportProcessCheck.IsChecked = _config.Global.RedactBackgroundProcessInReports;
        CheckForUpdatesOnStartupCheck.IsChecked = _config.Global.CheckForUpdatesOnStartup;
        SelectComboByTag(ControllerGlyphsCombo, _config.Global.ControllerGlyphs.ToString());
        SelectComboByTag(OverlayKeyboardHotkeyCombo, _config.Global.OverlayKeyboardHotkey.ToString());
        if (AdvancedModeToggle is not null)
        {
            AdvancedModeToggle.IsChecked = _config.Global.AdvancedUiMode;
        }
        _suppressUiEvents = false;
        RefreshControllerHintAndChordOptions();
        ApplyUiComplexityMode();
    }

    private void RefreshCouchPcDeviceLists(GameProfile? profile)
    {
        if (TargetDisplayCombo is null || TargetAudioCombo is null)
        {
            return;
        }

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            TargetDisplayCombo.Items.Clear();
            TargetDisplayCombo.Items.Add(new ComboBoxItem
            {
                Content = "Primary Display (Default)",
                Tag = string.Empty
            });

            IReadOnlyList<DisplayInfo> displays = [];
            try
            {
                displays = _displayService.GetAvailableDisplays();
            }
            catch (Exception ex)
            {
                _logger.Warn("Display", $"Failed to enumerate displays: {ex.Message}");
            }

            string targetDisplay = profile?.TargetDisplayDeviceName?.Trim() ?? string.Empty;
            bool targetDisplayFound = string.IsNullOrEmpty(targetDisplay);
            foreach (DisplayInfo info in displays)
            {
                TargetDisplayCombo.Items.Add(new ComboBoxItem
                {
                    Content = FormatDisplayOptionLabel(info),
                    Tag = info.DeviceName
                });
                if (!targetDisplayFound &&
                    string.Equals(info.DeviceName, targetDisplay, StringComparison.OrdinalIgnoreCase))
                {
                    targetDisplayFound = true;
                }
            }

            if (!targetDisplayFound)
            {
                TargetDisplayCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{targetDisplay} (Disconnected)",
                    Tag = targetDisplay
                });
            }

            SelectComboByTag(TargetDisplayCombo, targetDisplay);

            TargetAudioCombo.Items.Clear();
            TargetAudioCombo.Items.Add(new ComboBoxItem
            {
                Content = "System Default",
                Tag = string.Empty
            });

            IReadOnlyList<AudioEndpointInfo> endpoints = [];
            if (_audioService is not null)
            {
                try
                {
                    endpoints = _audioService.GetOutputDevices();
                }
                catch (Exception ex)
                {
                    _logger.Warn("Audio", $"Failed to enumerate audio output devices: {ex.Message}");
                }
            }

            string targetAudio = profile?.TargetAudioDeviceId?.Trim() ?? string.Empty;
            bool targetAudioFound = string.IsNullOrEmpty(targetAudio);
            foreach (AudioEndpointInfo ep in endpoints)
            {
                string label = ep.IsDefault ? $"{ep.FriendlyName} [Default]" : ep.FriendlyName;
                TargetAudioCombo.Items.Add(new ComboBoxItem
                {
                    Content = label,
                    Tag = ep.Id
                });
                if (!targetAudioFound &&
                    string.Equals(ep.Id, targetAudio, StringComparison.OrdinalIgnoreCase))
                {
                    targetAudioFound = true;
                }
            }

            if (!targetAudioFound)
            {
                TargetAudioCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{targetAudio} (Disconnected)",
                    Tag = targetAudio
                });
            }

            SelectComboByTag(TargetAudioCombo, targetAudio);
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private void RefreshControllerHintAndChordOptions()
    {
        if (OverlayChordCombo is null || ControllerHintBarText is null)
        {
            return;
        }

        ControllerGlyphStyle style = _config.Global.ControllerGlyphs;
        OverlayChordPreset selectedPreset = _config.Global.OverlayChordPreset;

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            OverlayChordPreset[] presets = Enum.GetValues<OverlayChordPreset>();
            bool rebuild = OverlayChordCombo.Items.Count != presets.Length;
            if (rebuild)
            {
                OverlayChordCombo.Items.Clear();
            }

            for (int i = 0; i < presets.Length; i++)
            {
                OverlayChordPreset preset = presets[i];
                string label = preset == OverlayChordPreset.Default
                    ? $"Default ({ControllerGlyphFormatter.FormatChordPreset(preset, style)})"
                    : ControllerGlyphFormatter.FormatChordPreset(preset, style);

                if (rebuild)
                {
                    OverlayChordCombo.Items.Add(new ComboBoxItem
                    {
                        Content = label,
                        Tag = preset.ToString()
                    });
                }
                else if (OverlayChordCombo.Items[i] is ComboBoxItem existing)
                {
                    existing.Content = label;
                    existing.Tag = preset.ToString();
                }
            }

            SelectComboByTag(OverlayChordCombo, selectedPreset.ToString());
            ControllerHintBarText.Text = ControllerGlyphFormatter.FormatHintBar(style, selectedPreset);
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }

        combo.SelectedIndex = combo.Items.Count > 0 ? 0 : -1;
    }

    private static string GetSelectedComboTag(System.Windows.Controls.ComboBox combo)
    {
        return (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
    }

    private void ReloadProfilesList(int selectIndex = -1)
    {
        _suppressUiEvents = true;
        _profileItems.Clear();
        foreach (GameProfile profile in _config.Profiles)
        {
            _profileItems.Add(new ProfileItemViewModel { Profile = profile });
        }

        if (_profileItems.Count > 0)
        {
            int idx = Math.Clamp(selectIndex, 0, _profileItems.Count - 1);
            ProfilesListBox.SelectedIndex = idx;
        }
        _suppressUiEvents = false;

        LoadSelectedProfileIntoEditor();
        RefreshPreflight();
    }

    private GameProfile? SelectedProfile => (ProfilesListBox.SelectedItem as ProfileItemViewModel)?.Profile;

    private void LoadSelectedProfileIntoEditor()
    {
        _suppressUiEvents = true;
        GameProfile? profile = SelectedProfile;
        RemoveGameButton.IsEnabled = profile is not null;
        EmptyStateCard.Visibility = profile is null ? Visibility.Visible : Visibility.Collapsed;
        ProfileWorkspacePanel.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;

        if (profile is null)
        {
            _suppressUiEvents = false;
            return;
        }

        Mode60Radio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Performance60;
        Mode40Radio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Balanced40;
        Mode30Radio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Cinematic30;
        ModeCustomRadio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Custom;
        ModeOffRadio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Off;

        CustomFpsPanel.Visibility = profile.TargetFpsMode == TargetFpsMode.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;
        CustomFpsTextBox.Text = profile.CustomTargetFps.ToString();

        SyncFixedRadio.IsChecked = profile.SyncStrategy == SyncStrategy.FixedIntegerRefresh;
        SyncVrrRadio.IsChecked = profile.SyncStrategy == SyncStrategy.Vrr;

        PacingModeCombo.SelectedIndex = (int)profile.PacingMode;
        OverlayHudModeCombo.SelectedIndex = Math.Clamp((int)profile.DefaultOverlayHudMode, 0, 2);
        ForceFlipModelCheck.IsChecked = profile.ForceFlipModel;
        AllowTearingCheck.IsChecked = profile.AllowTearing;
        GpuFencePacingCheck.IsChecked = profile.EnableGpuFencePacing;
        VrrSafeCapCheck.IsChecked = profile.EnableVrrSafeCap;
        FrameGenCoordCheck.IsChecked = profile.EnableFrameGenCoordination;
        if (GpuTimestampsCheck is not null) GpuTimestampsCheck.IsChecked = profile.EnableGpuExecutionTimestamps;
        if (ResourceInspectorCheck is not null) ResourceInspectorCheck.IsChecked = profile.EnableResourceInspector;
        EnableOverlayCheck.IsChecked = profile.EnableOverlay;
        AutoApplyCheck.IsChecked = profile.AutoApply;
        OptimizeCpuCheck.IsChecked = profile.OptimizeCpuScheduling;
        SmartAutoTierCheck.IsChecked = profile.EnableSmartAutoTier;
        SteamAppIdTextBox.Text = profile.SteamAppId;
        ProfileExePathText.Text = string.IsNullOrWhiteSpace(profile.ExePath)
            ? "Game file: Not set"
            : $"Game file: {profile.ExePath}";

        RefreshCouchPcDeviceLists(profile);
        MakePrimaryDisplayCheck.IsChecked = profile.MakeTargetDisplayPrimary;
        SelectComboByTag(HdrModeCombo, profile.HdrMode.ToString());

        AdaptiveQualityCheck.IsChecked = profile.EnableAdaptiveQuality;
        SelectComboByTag(ConsoleMotionPresetCombo, profile.ConsoleMotionPreset.ToString());
        SelectComboByTag(MotionBlurPreferenceCombo, profile.MotionBlurPreference.ToString());
        AdaptiveMinScaleTextBox.Text = profile.AdaptiveMinScalePercent.ToString("0.#");
        AdaptiveMaxScaleTextBox.Text = profile.AdaptiveMaxScalePercent.ToString("0.#");

        _suppressUiEvents = false;
        ApplyUiComplexityMode();
        RefreshStabilityGuardUi();
        RefreshAdaptiveQualityUi(profile);
    }

    private void ApplyUiComplexityMode()
    {
        bool advanced = _config.Global.AdvancedUiMode;
        Visibility advVis = advanced ? Visibility.Visible : Visibility.Collapsed;

        if (StabilityExpander is not null)
        {
            StabilityExpander.Visibility = advVis;
        }
        if (AdvancedExpander is not null)
        {
            AdvancedExpander.Visibility = advVis;
        }
        if (SwitchToAdvancedHintButton is not null)
        {
            SwitchToAdvancedHintButton.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;
        }
        if (AdvancedModeToggle is not null && AdvancedModeToggle.IsChecked != advanced)
        {
            bool prev = _suppressUiEvents;
            _suppressUiEvents = true;
            AdvancedModeToggle.IsChecked = advanced;
            _suppressUiEvents = prev;
        }
    }

    private void AdvancedModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _config.Global.AdvancedUiMode = AdvancedModeToggle.IsChecked == true;
        _configStore.SaveConfig(_config);
        ApplyUiComplexityMode();
    }

    private void SwitchToAdvancedHintButton_Click(object sender, RoutedEventArgs e)
    {
        _config.Global.AdvancedUiMode = true;
        _configStore.SaveConfig(_config);
        ApplyUiComplexityMode();
    }

    private void ProfilesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents)
        {
            LoadSelectedProfileIntoEditor();
            RefreshPreflight();
        }
    }

    private void AddGameButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AddGameDialog(_processWatcher, _nativeEngine, _gameLibraryScanner) { Owner = this };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.SelectedExeName))
        {
            return;
        }

        string exe = NativeEngineService.NormalizeExeName(dialog.SelectedExeName);
        if (_config.Profiles.Any(p => string.Equals(p.ExeName, exe, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show($"'{exe}' is already in your game list.", "Cadence", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _config.Profiles.Add(new GameProfile
        {
            ExeName = exe,
            DisplayName = string.IsNullOrWhiteSpace(dialog.SelectedDisplayName) ? exe : dialog.SelectedDisplayName,
            ExePath = dialog.SelectedExePath,
            SteamAppId = dialog.SelectedSteamAppId,
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = _config.Global.DefaultSyncStrategy
        });

        _configStore.SaveConfig(_config);
        _orchestrator.SyncWatchedProcesses();
        ReloadProfilesList(_config.Profiles.Count - 1);
    }

    private void RemoveGameButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        _config.Profiles.Remove(profile);
        _configStore.SaveConfig(_config);
        _orchestrator.SyncWatchedProcesses();
        ReloadProfilesList(0);
    }

    private void ProfileOptionChanged(object sender, RoutedEventArgs e)
        => SaveEditorToSelectedProfile(reloadProfileList: !ReferenceEquals(sender, MakePrimaryDisplayCheck));
    private void PacingModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => SaveEditorToSelectedProfile();
    private void CouchPcProfileOption_Changed(object sender, SelectionChangedEventArgs e)
        => SaveEditorToSelectedProfile(reloadProfileList: false);
    private void CustomFpsTextBox_LostFocus(object sender, RoutedEventArgs e) => SaveEditorToSelectedProfile();
    private void SteamAppIdTextBox_LostFocus(object sender, RoutedEventArgs e) => SaveEditorToSelectedProfile();
    private void AdaptiveQualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => SaveEditorToSelectedProfile(reloadProfileList: false);
    private void AdaptiveScaleTextBox_LostFocus(object sender, RoutedEventArgs e)
        => SaveEditorToSelectedProfile(reloadProfileList: false);

    private void SaveEditorToSelectedProfile(bool reloadProfileList = true)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        if (Mode60Radio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Performance60;
        else if (Mode40Radio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Balanced40;
        else if (Mode30Radio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Cinematic30;
        else if (ModeCustomRadio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Custom;
        else if (ModeOffRadio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Off;

        CustomFpsPanel.Visibility = profile.TargetFpsMode == TargetFpsMode.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (int.TryParse(CustomFpsTextBox.Text, out int customFps))
        {
            profile.CustomTargetFps = Math.Clamp(customFps, 15, 360);
        }

        profile.SyncStrategy = SyncVrrRadio.IsChecked == true
            ? SyncStrategy.Vrr
            : SyncStrategy.FixedIntegerRefresh;

        if (PacingModeCombo.SelectedIndex >= 0)
        {
            profile.PacingMode = (NativePacingMode)PacingModeCombo.SelectedIndex;
        }

        if (OverlayHudModeCombo.SelectedIndex >= 0)
        {
            profile.DefaultOverlayHudMode = (NativeOverlayHudMode)OverlayHudModeCombo.SelectedIndex;
        }

        profile.ForceFlipModel = ForceFlipModelCheck.IsChecked == true;
        profile.AllowTearing = AllowTearingCheck.IsChecked == true;
        profile.EnableGpuFencePacing = GpuFencePacingCheck.IsChecked == true;
        profile.EnableVrrSafeCap = VrrSafeCapCheck.IsChecked == true;
        profile.EnableFrameGenCoordination = FrameGenCoordCheck.IsChecked == true;
        profile.EnableGpuExecutionTimestamps = GpuTimestampsCheck?.IsChecked == true;
        profile.EnableResourceInspector = ResourceInspectorCheck?.IsChecked == true;
        profile.EnableOverlay = EnableOverlayCheck.IsChecked == true;
        profile.AutoApply = AutoApplyCheck.IsChecked == true;
        profile.OptimizeCpuScheduling = OptimizeCpuCheck.IsChecked == true;
        profile.EnableSmartAutoTier = SmartAutoTierCheck.IsChecked == true;
        profile.SteamAppId = SteamAppIdTextBox.Text?.Trim() ?? string.Empty;
        profile.TargetDisplayDeviceName = GetSelectedComboTag(TargetDisplayCombo);
        profile.MakeTargetDisplayPrimary = MakePrimaryDisplayCheck.IsChecked == true;
        if (Enum.TryParse<ProfileHdrMode>(GetSelectedComboTag(HdrModeCombo), out ProfileHdrMode hdrMode))
        {
            profile.HdrMode = hdrMode;
        }
        profile.TargetAudioDeviceId = GetSelectedComboTag(TargetAudioCombo);

        if (AdaptiveQualityCheck.IsEnabled)
        {
            profile.EnableAdaptiveQuality = AdaptiveQualityCheck.IsChecked == true;
        }
        if (Enum.TryParse<ConsoleMotionPreset>(GetSelectedComboTag(ConsoleMotionPresetCombo), out ConsoleMotionPreset motionPreset))
        {
            profile.ConsoleMotionPreset = motionPreset;
        }
        if (Enum.TryParse<MotionBlurPreference>(GetSelectedComboTag(MotionBlurPreferenceCombo), out MotionBlurPreference blurPref))
        {
            profile.MotionBlurPreference = blurPref;
        }
        if (double.TryParse(AdaptiveMinScaleTextBox.Text, out double minScale) && double.IsFinite(minScale))
        {
            profile.AdaptiveMinScalePercent = Math.Clamp(minScale, 50.0, 100.0);
        }
        if (double.TryParse(AdaptiveMaxScaleTextBox.Text, out double maxScale) && double.IsFinite(maxScale))
        {
            profile.AdaptiveMaxScalePercent = Math.Clamp(maxScale, profile.AdaptiveMinScalePercent, 100.0);
        }
        else
        {
            profile.AdaptiveMaxScalePercent = Math.Max(profile.AdaptiveMinScalePercent, profile.AdaptiveMaxScalePercent);
        }

        _configStore.SaveConfig(_config);
        _orchestrator.SyncWatchedProcesses();
        _orchestrator.UpdateActiveProfileIfMatching(profile);
        RefreshAdaptiveQualityUi(profile);

        if (reloadProfileList)
        {
            int selectedIdx = ProfilesListBox.SelectedIndex;
            ReloadProfilesList(selectedIdx);
        }
    }

    private void RefreshAdaptiveQualityUi(GameProfile? profile)
    {
        if (AdaptiveQualityCheck is null || AdaptiveQualityStatusText is null)
        {
            return;
        }

        if (profile is null)
        {
            AdaptiveQualityCheck.IsEnabled = false;
            AdaptiveQualityBadgeText.Text = "Off";
            AdaptiveQualityStatusText.Text = "Select a game profile.";
            if (MotionBlurPreferenceCombo is not null) MotionBlurPreferenceCombo.IsEnabled = false;
            if (AdaptiveMinScaleTextBox is not null) AdaptiveMinScaleTextBox.IsEnabled = false;
            if (AdaptiveMaxScaleTextBox is not null) AdaptiveMaxScaleTextBox.IsEnabled = false;
            if (AdaptiveAdapterInfoText is not null) AdaptiveAdapterInfoText.Text = "Adapter: None";
            if (AdaptivePreviewSummaryText is not null) AdaptivePreviewSummaryText.Text = string.Empty;
            return;
        }

        var identity = new GameIdentity(
            ExeName: profile.ExeName,
            NormalizedExePath: string.IsNullOrWhiteSpace(profile.ExePath) ? null : profile.ExePath,
            DisplayName: profile.DisplayName);

        IntegrationCapabilityReport report = _integrationRegistry.Inspect(identity);
        ConsoleMotionProfilePreview preview = _motionProfileService.BuildPreview(
            profile,
            profile.ConsoleMotionPreset,
            report,
            profile.MotionBlurPreference,
            profile.AdaptiveMinScalePercent,
            profile.AdaptiveMaxScalePercent);
        AdaptiveQualityStatusPresentation status = _motionProfileService.ResolveStatus(
            profile.EnableAdaptiveQuality,
            report,
            latestDiagnosis: _stabilityGuard?.CurrentDiagnosis);

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        AdaptiveQualityCheck.IsEnabled = status.CanEnableAdaptiveQuality;
        if (!status.CanEnableAdaptiveQuality && AdaptiveQualityCheck.IsChecked == true)
        {
            AdaptiveQualityCheck.IsChecked = false;
        }
        _suppressUiEvents = prevSuppress;

        AdaptiveQualityBadgeText.Text = status.BadgeText;
        AdaptiveQualityStatusText.Text = status.PlainLanguageMessage;
        string badgeBrushKey = status.Status switch
        {
            AdaptiveQualityUiStatus.Active => "SuccessBrush",
            AdaptiveQualityUiStatus.PausedManualSettingsChanged => "WarningBrush",
            AdaptiveQualityUiStatus.RestorationNeeded => "DangerBrush",
            _ => "TextSecondaryBrush"
        };
        AdaptiveQualityBadgeText.Foreground = (Brush)FindResource(badgeBrushKey);

        if (MotionBlurPreferenceCombo is not null)
        {
            MotionBlurPreferenceCombo.IsEnabled = preview.NativeMotionBlurSupported;
        }
        if (AdaptiveMinScaleTextBox is not null)
        {
            AdaptiveMinScaleTextBox.IsEnabled = preview.IsAdaptiveQualitySupported;
        }
        if (AdaptiveMaxScaleTextBox is not null)
        {
            AdaptiveMaxScaleTextBox.IsEnabled = preview.IsAdaptiveQualitySupported;
        }

        if (AdaptiveAdapterInfoText is not null)
        {
            string supportedFlags = report.Capabilities.Count == 0
                ? "None"
                : string.Join(", ", report.Capabilities.Where(c => c.IsSupported).Select(c => $"{c.Kind} ({c.ApplicationMode})"));
            AdaptiveAdapterInfoText.Text =
                $"Adapter: {report.AdapterDisplayName} ({report.AdapterId} v{report.AdapterVersion}) • Match: {report.Match.Confidence} • Capabilities: {(string.IsNullOrEmpty(supportedFlags) ? "None" : supportedFlags)}";
        }

        if (AdaptivePreviewSummaryText is not null)
        {
            var lines = new List<string> { preview.PlainLanguageSummary };
            if (preview.SkippedUnsupportedItems.Count > 0)
            {
                lines.Add($"Skipped: {string.Join(" | ", preview.SkippedUnsupportedItems)}");
            }
            lines.Add(preview.FrameGenCoordinationNote);
            lines.Add(preview.ExternalUpscalerNote);
            AdaptivePreviewSummaryText.Text = string.Join("\n", lines);
        }
    }

    private void GlobalOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _startupService.SetStartWithWindows(StartWithWindowsCheck.IsChecked == true);
        _config.Global.RestoreRefreshRateOnExit = RestoreRefreshCheck.IsChecked == true;
        _config.Global.EnableInGameOverlay = GlobalOverlayEnableCheck.IsChecked == true;
        _config.Global.RedactBackgroundProcessInReports = RedactReportProcessCheck.IsChecked == true;
        _config.Global.CheckForUpdatesOnStartup = CheckForUpdatesOnStartupCheck.IsChecked == true;
        _configStore.SaveConfig(_config);
        _orchestrator.RefreshActiveGlobalSettings();
    }

    private void GlobalControllerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        if (Enum.TryParse<ControllerGlyphStyle>(GetSelectedComboTag(ControllerGlyphsCombo), out ControllerGlyphStyle style))
        {
            _config.Global.ControllerGlyphs = style;
        }

        if (Enum.TryParse<OverlayChordPreset>(GetSelectedComboTag(OverlayChordCombo), out OverlayChordPreset preset))
        {
            _config.Global.OverlayChordPreset = preset;
        }

        if (Enum.TryParse<OverlayKeyboardHotkey>(GetSelectedComboTag(OverlayKeyboardHotkeyCombo), out OverlayKeyboardHotkey hotkey))
        {
            _config.Global.OverlayKeyboardHotkey = hotkey;
        }

        RefreshControllerHintAndChordOptions();
        _configStore.SaveConfig(_config);
        _orchestrator.RefreshActiveGlobalSettings();
    }

    private void ExportProfilesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_config.Profiles.Count == 0)
        {
            MessageBox.Show(this, "No game profiles to export yet.", "Export Profiles", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Export Cadence Game Profiles",
            Filter = "JSON Files (*.json)|*.json",
            DefaultExt = ".json",
            FileName = $"Cadence-Profiles-{DateTime.Now:yyyyMMdd}.json"
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            string json = ProfilePortabilityService.ExportProfilesToJson(_config.Profiles);
            File.WriteAllText(dlg.FileName, json);
            _logger.Info("Config", $"Exported {_config.Profiles.Count} portable profile(s) to '{dlg.FileName}'.");
            MessageBox.Show(
                this,
                $"Exported {_config.Profiles.Count} profile(s).\nLocal paths and display/audio device IDs were stripped for portability.",
                "Export Profiles",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.Error("Config", "Failed to export profiles.", ex);
            MessageBox.Show(this, $"Could not export profiles: {ex.Message}", "Export Profiles", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportProfilesButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Cadence Game Profiles",
            Filter = "JSON Files (*.json)|*.json",
            DefaultExt = ".json"
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var fileInfo = new FileInfo(dlg.FileName);
            if (fileInfo.Length > ProfilePortabilityService.MaxImportBytes)
            {
                throw new InvalidDataException($"Import file exceeds the {ProfilePortabilityService.MaxImportBytes / (1024 * 1024)} MB safety limit.");
            }

            string json = File.ReadAllText(dlg.FileName);
            ProfileImportResult result = ProfilePortabilityService.ImportProfilesFromJson(json, _config.Profiles);
            if (result.ImportedCount > 0 || result.UpdatedCount > 0)
            {
                _configStore.SaveConfig(_config);
                _orchestrator.SyncWatchedProcesses();
                ReloadProfilesList(ProfilesListBox.SelectedIndex >= 0 ? ProfilesListBox.SelectedIndex : 0);
            }

            string warningText = result.Warnings.Count > 0
                ? $"\n\nWarnings:\n- {string.Join("\n- ", result.Warnings.Take(5))}"
                : string.Empty;
            _logger.Info("Config", $"Imported profiles from '{dlg.FileName}': added={result.ImportedCount}, updated={result.UpdatedCount}, skipped={result.SkippedCount}.");
            MessageBox.Show(
                this,
                $"Imported {result.ImportedCount} new, updated {result.UpdatedCount} existing, skipped {result.SkippedCount}.{warningText}",
                "Import Profiles",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.Error("Config", "Failed to import profiles.", ex);
            MessageBox.Show(this, $"Could not import profiles: {ex.Message}", "Import Profiles", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
