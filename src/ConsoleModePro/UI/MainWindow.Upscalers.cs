using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ConsoleModePro.Models;
using ConsoleModePro.Services;
using ConsoleModePro.Services.Interfaces;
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

namespace ConsoleModePro.UI;

public partial class MainWindow
{
    private (bool ShowAmd, bool ShowNvidia) GetUpscalerControlVisibility(GameProfile? profile)
    {
        GpuVrrVendor vendor = GpuVendorDetector.DetectPrimaryVendor(
            _vrrProvider,
            () => _upscalerManager.InspectGame(new GameProfile()).AmdDriverFsr4Detected);

        bool showAll = _config.Global.ShowAmdUpscalerTools;
        bool hasAmdProfile = profile is not null && profile.Fsr4OverrideVariant != Fsr4OverrideVariant.None;
        bool hasNvidiaProfile = profile is not null && profile.EnableDlssSwap;

        bool showAmd = showAll || vendor == GpuVrrVendor.Amd || hasAmdProfile;
        bool showNvidia = showAll || vendor == GpuVrrVendor.Nvidia || hasNvidiaProfile;
        return (showAmd, showNvidia);
    }

    private string GetDownloadUpscalersButtonLabel(GameProfile? profile)
    {
        (bool showAmd, bool showNvidia) = GetUpscalerControlVisibility(profile);
        if (showAmd && showNvidia)
        {
            return "⬇ Download OptiScaler, FSR 4 & DLSS";
        }
        if (showNvidia)
        {
            return "⬇ Download OptiScaler & NVIDIA DLSS";
        }
        return "⬇ Download OptiScaler & FSR 4 Files";
    }

    private void UpdateUpscalerCardVisibility(GameProfile? profile)
    {
        if (UpscalerExpander is null)
        {
            return;
        }

        (bool showAmd, bool showNvidia) = GetUpscalerControlVisibility(profile);
        bool show = showAmd ||
                    showNvidia ||
                    (profile is not null && profile.EnableOptiScaler);

        UpscalerExpander.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (UpscalerExpanderTitleText is not null)
        {
            UpscalerExpanderTitleText.Text = (showAmd, showNvidia) switch
            {
                (true, true) => "Upscaler Boost — AMD FSR 4, NVIDIA DLSS & OptiScaler (Optional)",
                (false, true) => "Upscaler Boost — NVIDIA DLSS & OptiScaler (Optional)",
                (true, false) => "Upscaler Boost — AMD FSR 4 & OptiScaler (Optional)",
                _ => "Upscaler Boost — OptiScaler (Optional)"
            };
        }

        Visibility amdVis = showAmd ? Visibility.Visible : Visibility.Collapsed;
        Visibility nvidiaVis = showNvidia ? Visibility.Visible : Visibility.Collapsed;

        if (Fsr4GpuTierPanel is not null) Fsr4GpuTierPanel.Visibility = amdVis;
        if (Fsr4ModePanel is not null) Fsr4ModePanel.Visibility = amdVis;
        if (SetFsr4FolderButton is not null) SetFsr4FolderButton.Visibility = amdVis;
        if (Fsr4LibraryText is not null) Fsr4LibraryText.Visibility = amdVis;
        if (CustomFsr4Panel is not null)
        {
            CustomFsr4Panel.Visibility = (showAmd && profile?.Fsr4OverrideVariant == Fsr4OverrideVariant.CustomFile)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (EnableDlssSwapCheck is not null) EnableDlssSwapCheck.Visibility = nvidiaVis;
        if (SetDlssFolderButton is not null) SetDlssFolderButton.Visibility = nvidiaVis;
        if (DlssLibraryText is not null) DlssLibraryText.Visibility = nvidiaVis;
        if (DlssPreviewBanner is not null && !showNvidia)
        {
            DlssPreviewBanner.Visibility = Visibility.Collapsed;
        }

        if (!_downloadInProgress && DownloadUpscalersButton is not null)
        {
            DownloadUpscalersButton.Content = GetDownloadUpscalersButtonLabel(profile);
        }
    }

    private void Fsr4OverrideCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CustomFsr4Panel is null || Fsr4OverrideCombo is null)
        {
            return;
        }

        bool isCustom = Fsr4OverrideCombo.SelectedIndex == (int)Fsr4OverrideVariant.CustomFile;
        CustomFsr4Panel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        if (_suppressUiEvents)
        {
            return;
        }

        SaveEditorToSelectedProfile();
        RefreshUpscalerInspection();
    }

    private void BrowseCustomFsr4Button_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Select custom amd_fidelityfx_upscaler_dx12.dll file",
            Filter = "DLL files (*.dll)|*.dll|All files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dlg.ShowDialog(this) == true)
        {
            CustomFsr4TextBox.Text = dlg.FileName;
            Fsr4OverrideCombo.SelectedIndex = (int)Fsr4OverrideVariant.CustomFile;
            CustomFsr4Panel.Visibility = Visibility.Visible;
            SaveEditorToSelectedProfile();
            RefreshUpscalerInspection();
        }
    }

    private void SetOptiScalerFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select your downloaded OptiScaler folder (containing OptiScaler.dll or dxgi.dll)"
        };
        if (!string.IsNullOrWhiteSpace(_config.Global.OptiScalerLibraryDirectory) &&
            System.IO.Directory.Exists(_config.Global.OptiScalerLibraryDirectory))
        {
            dlg.InitialDirectory = _config.Global.OptiScalerLibraryDirectory;
        }

        if (dlg.ShowDialog(this) == true)
        {
            _config.Global.OptiScalerLibraryDirectory = dlg.FolderName;
            _configStore.SaveConfig(_config);
            LoadLibraryStatusUi();
            RefreshUpscalerInspection();
        }
    }

    private void SetFsr4FolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select your extracted FSR 4 Shader Overrides folder (containing exact / lossy / 4.1.2l-exact / 4.1.2l-lossy)"
        };
        if (!string.IsNullOrWhiteSpace(_config.Global.Fsr4OverrideLibraryDirectory) &&
            System.IO.Directory.Exists(_config.Global.Fsr4OverrideLibraryDirectory))
        {
            dlg.InitialDirectory = _config.Global.Fsr4OverrideLibraryDirectory;
        }

        if (dlg.ShowDialog(this) == true)
        {
            _config.Global.Fsr4OverrideLibraryDirectory = dlg.FolderName;
            _configStore.SaveConfig(_config);
            LoadLibraryStatusUi();
            RefreshUpscalerInspection();
        }
    }

    private void SetDlssFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select your local NVIDIA DLSS library folder (containing nvngx_dlss.dll / nvngx_dlssg.dll / nvngx_dlssd.dll)"
        };
        if (!string.IsNullOrWhiteSpace(_config.Global.DlssLibraryDirectory) &&
            System.IO.Directory.Exists(_config.Global.DlssLibraryDirectory))
        {
            dlg.InitialDirectory = _config.Global.DlssLibraryDirectory;
        }

        if (dlg.ShowDialog(this) == true)
        {
            _config.Global.DlssLibraryDirectory = dlg.FolderName;
            _configStore.SaveConfig(_config);
            LoadLibraryStatusUi();
            RefreshUpscalerInspection();
        }
    }

    private void ApplyUpscalerButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        SaveEditorToSelectedProfile();
        if (profile.EnableDlssSwap)
        {
            DlssSwapPreview preview = _upscalerManager.PreviewDlssSwap(profile, _config.Global);
            if (!preview.BlockedByAntiCheat && preview.MatchedSwapCount > 0)
            {
                string confirmText = BuildDlssApplyConfirmationMessage(preview);
                MessageBoxImage confirmIcon = preview.Warnings.Count > 0
                    ? MessageBoxImage.Warning
                    : MessageBoxImage.Question;
                MessageBoxResult answer = MessageBox.Show(
                    this,
                    confirmText,
                    "Confirm NVIDIA DLSS Swap",
                    MessageBoxButton.YesNo,
                    confirmIcon);
                if (answer != MessageBoxResult.Yes)
                {
                    return;
                }
            }
        }

        UpscalerActionResult result = _upscalerManager.ApplyToGame(profile, _config.Global);
        RefreshUpscalerInspection();

        if (!result.Succeeded)
        {
            _logger.Warn("Upscaler", result.Message);
            MessageBox.Show(this, result.Message, "FSR 4 & Upscaler Boost", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            _logger.Info("Upscaler", result.Message);
        }
    }

    private void VerifyUpscalerButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        SaveEditorToSelectedProfile();
        UpscalerVerificationReport verify = _upscalerManager.VerifyGame(profile, _config.Global);
        RefreshUpscalerInspection();

        string fileLines = verify.Files.Count > 0
            ? "\n\n" + string.Join("\n", verify.Files.Select(FormatVerificationFileLine))
            : string.Empty;

        string summaryMsg = $"{verify.Headline}\n\n{verify.Detail}{fileLines}";
        _logger.Info("Upscaler", $"File check for {profile.DisplayName}: {verify.Headline}");

        MessageBoxImage icon = verify.Health switch
        {
            UpscalerVerificationHealth.Broken => MessageBoxImage.Warning,
            UpscalerVerificationHealth.NeedsAttention or UpscalerVerificationHealth.NotInstalled => MessageBoxImage.Information,
            _ => MessageBoxImage.Information
        };
        MessageBox.Show(this, summaryMsg, "Verify Upscaler Files", MessageBoxButton.OK, icon);
    }

    private void RestoreUpscalerButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        UpscalerActionResult result = _upscalerManager.RestoreGame(profile);
        RefreshUpscalerInspection();

        if (!result.Succeeded)
        {
            _logger.Warn("Upscaler", result.Message);
            MessageBox.Show(this, result.Message, "Restore Original Files", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            _logger.Info("Upscaler", result.Message);
        }
    }

    private void AutoDetectDefaultDlssDirectoryIfUnset()
    {
        if (!string.IsNullOrWhiteSpace(_config.Global.DlssLibraryDirectory) &&
            System.IO.Directory.Exists(_config.Global.DlssLibraryDirectory))
        {
            return;
        }

        string baseDir = !string.IsNullOrWhiteSpace(_configStore.DataDirectory)
            ? _configStore.DataDirectory
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ConsoleModePro");

        string upscalersRoot = System.IO.Path.Combine(baseDir, "Upscalers");
        string[] candidates =
        [
            System.IO.Path.Combine(upscalersRoot, "DLSS"),
            upscalersRoot
        ];

        foreach (string dir in candidates)
        {
            try
            {
                if (!System.IO.Directory.Exists(dir))
                {
                    continue;
                }

                bool hasAnyDlss = UpscalerManager.DlssDllNames.Any(name =>
                    System.IO.File.Exists(System.IO.Path.Combine(dir, name)));
                if (hasAnyDlss)
                {
                    _config.Global.DlssLibraryDirectory = dir;
                    _configStore.SaveConfig(_config);
                    _logger.Info("Upscaler", $"Auto-detected NVIDIA DLSS library folder at '{dir}'.");
                    return;
                }
            }
            catch
            {
                // Ignore inaccessible paths during best-effort detection.
            }
        }
    }

    private void LoadLibraryStatusUi()
    {
        AutoDetectDefaultDlssDirectoryIfUnset();

        OptiScalerLibraryText.Text = string.IsNullOrWhiteSpace(_config.Global.OptiScalerLibraryDirectory)
            ? "OptiScaler folder: Not set"
            : $"OptiScaler folder: {_config.Global.OptiScalerLibraryDirectory}";

        Fsr4LibraryText.Text = string.IsNullOrWhiteSpace(_config.Global.Fsr4OverrideLibraryDirectory)
            ? "FSR 4 overrides folder: Not set"
            : $"FSR 4 overrides folder: {_config.Global.Fsr4OverrideLibraryDirectory}";

        DlssLibraryText.Text = string.IsNullOrWhiteSpace(_config.Global.DlssLibraryDirectory)
            ? "NVIDIA DLSS library folder: Not set"
            : $"NVIDIA DLSS library folder: {_config.Global.DlssLibraryDirectory}";
    }

    private CancellationTokenSource? _upscalerVerifyCts;

    private async void RefreshUpscalerInspection()
    {
        try { _upscalerVerifyCts?.Cancel(); } catch (ObjectDisposedException) { }
        _upscalerVerifyCts?.Dispose();
        _upscalerVerifyCts = null;

        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            UpscalerStatusText.Text = "Select a game with a located folder to inspect upscaler files.";
            ApplyOptiScalerCompatBanner(
                OptiScalerCompatibility.Unknown,
                "Locate the game's .exe first to check if OptiScaler is likely to work.");
            ApplyDlssSwapPreview(null, showWhenEmpty: false);
            UpscalerVerifyDetailText.Text = string.Empty;
            UpscalerVerifyDetailText.Visibility = Visibility.Collapsed;
            ApplyUpscalerButton.Content = "Apply Upscaler Files";
            ApplyUpscalerButton.IsEnabled = false;
            VerifyUpscalerButton.IsEnabled = false;
            RestoreUpscalerButton.IsEnabled = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _upscalerVerifyCts = cts;
        CancellationToken ct = cts.Token;
        GameProfile profileSnapshot = profile.Clone();
        GlobalSettings globalSnapshot = _config.Global.Clone();
        string expectedExe = profile.ExeName;

        GameUpscalerInspection inspection;
        UpscalerVerificationReport verify;
        DlssSwapPreview dlssPreview;
        try
        {
            (inspection, verify, dlssPreview) = await Task.Run(() =>
            {
                GameUpscalerInspection insp = _upscalerManager.InspectGame(profileSnapshot);
                UpscalerVerificationReport ver = _upscalerManager.VerifyGame(profileSnapshot, globalSnapshot);
                DlssSwapPreview dlss = _upscalerManager.PreviewDlssSwap(profileSnapshot, globalSnapshot);
                return (insp, ver, dlss);
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.Warn("Upscaler", $"Background upscaler inspection failed for '{expectedExe}': {ex.Message}");
            return;
        }

        if (ct.IsCancellationRequested || Dispatcher.HasShutdownStarted || !IsLoaded)
        {
            return;
        }

        GameProfile? current = SelectedProfile;
        if (current is null || !string.Equals(current.ExeName, expectedExe, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        UpscalerStatusText.Text = inspection.Summary;
        ApplyOptiScalerCompatBanner(inspection.OptiScalerCompatibility, inspection.OptiScalerGuidance);
        (_, bool showNvidia) = GetUpscalerControlVisibility(current);
        ApplyDlssSwapPreview(showNvidia ? dlssPreview : null, showWhenEmpty: showNvidia && current.EnableDlssSwap);

        if (verify.HasManagedDeployment || verify.Health != UpscalerVerificationHealth.NotConfigured)
        {
            List<string> lines = [verify.Headline];
            if (!string.IsNullOrWhiteSpace(verify.Detail) && verify.Files.Count == 0)
            {
                lines.Add(verify.Detail);
            }
            foreach (UpscalerFileCheckResult file in verify.Files)
            {
                lines.Add(FormatVerificationFileLine(file));
            }
            UpscalerVerifyDetailText.Text = string.Join("\n", lines);
            UpscalerVerifyDetailText.Visibility = Visibility.Visible;
        }
        else
        {
            UpscalerVerifyDetailText.Text = string.Empty;
            UpscalerVerifyDetailText.Visibility = Visibility.Collapsed;
        }

        bool hasAntiCheat = inspection.DetectedAntiCheatFiles.Count > 0;
        ApplyUpscalerButton.Content = verify.NeedsRepair && verify.HasManagedDeployment
            ? "Repair / Re-apply Files"
            : "Apply Upscaler Files";
        ApplyUpscalerButton.IsEnabled = inspection.HasGameDirectory && !hasAntiCheat;
        VerifyUpscalerButton.IsEnabled = inspection.HasGameDirectory;
        RestoreUpscalerButton.IsEnabled = inspection.HasManagedDeployment;
    }

    private void ApplyDlssSwapPreview(DlssSwapPreview? preview, bool showWhenEmpty)
    {
        if (DlssPreviewBanner is null ||
            DlssPreviewHeaderText is null ||
            DlssPreviewItemsText is null ||
            DlssPreviewWarningsText is null ||
            DlssPreviewCompatNoteText is null)
        {
            return;
        }

        if (preview is null || (preview.Items.Count == 0 && !showWhenEmpty))
        {
            DlssPreviewBanner.Visibility = Visibility.Collapsed;
            return;
        }

        DlssPreviewHeaderText.Text = preview.Headline;
        if (preview.Items.Count > 0)
        {
            DlssPreviewItemsText.Text = string.Join("\n", preview.Items.Select(FormatDlssSwapPreviewItem));
            DlssPreviewItemsText.Visibility = Visibility.Visible;
        }
        else
        {
            DlssPreviewItemsText.Text = string.Empty;
            DlssPreviewItemsText.Visibility = Visibility.Collapsed;
        }

        if (preview.Warnings.Count > 0)
        {
            DlssPreviewWarningsText.Text = string.Join("\n", preview.Warnings.Select(w => $"⚠ {w}"));
            DlssPreviewWarningsText.Visibility = Visibility.Visible;
        }
        else
        {
            DlssPreviewWarningsText.Text = string.Empty;
            DlssPreviewWarningsText.Visibility = Visibility.Collapsed;
        }

        DlssPreviewCompatNoteText.Text = preview.CompatibilityNote;
        DlssPreviewBanner.BorderBrush = (Brush)FindResource(
            preview.BlockedByAntiCheat || preview.Warnings.Count > 0 ? "WarningBrush" : "BorderSubtleBrush");
        DlssPreviewBanner.Visibility = Visibility.Visible;
    }

    internal static string FormatDlssSwapPreviewItem(DlssSwapPlanItem item)
    {
        string badge = item.VersionComparison switch
        {
            DlssVersionComparison.Upgrade => "↑",
            DlssVersionComparison.Same => "=",
            DlssVersionComparison.Downgrade => "↓",
            DlssVersionComparison.MissingReplacement => "–",
            _ => "?"
        };
        return $"[{badge}] {item.ActionSummary}";
    }

    internal static string BuildDlssApplyConfirmationMessage(DlssSwapPreview preview)
    {
        List<string> lines =
        [
            preview.Headline,
            string.Empty,
            .. preview.Items.Select(FormatDlssSwapPreviewItem)
        ];

        if (preview.Warnings.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Warnings:");
            lines.AddRange(preview.Warnings.Select(w => $"• {w}"));
        }

        lines.Add(string.Empty);
        lines.Add(preview.CompatibilityNote);
        lines.Add(string.Empty);
        lines.Add("Apply these changes now?");
        return string.Join("\n", lines);
    }

    private void ApplyOptiScalerCompatBanner(OptiScalerCompatibility status, string guidance)
    {
        if (OptiScalerCompatBanner is null || OptiScalerCompatText is null)
        {
            return;
        }

        OptiScalerCompatText.Text = string.IsNullOrWhiteSpace(guidance)
            ? "Locate the game's .exe first to check if OptiScaler is likely to work."
            : guidance;

        (string borderKey, string textKey) = status switch
        {
            OptiScalerCompatibility.LikelySupported => ("SuccessBrush", "SuccessBrush"),
            OptiScalerCompatibility.Unlikely => ("WarningBrush", "WarningBrush"),
            OptiScalerCompatibility.Blocked => ("DangerBrush", "DangerBrush"),
            _ => ("BorderSubtleBrush", "TextSecondaryBrush")
        };

        if (TryFindResource(borderKey) is Brush borderBrush)
        {
            OptiScalerCompatBanner.BorderBrush = borderBrush;
        }

        if (TryFindResource(textKey) is Brush textBrush)
        {
            OptiScalerCompatText.Foreground = textBrush;
        }
    }

    private void OpenOptiScalerWikiButton_Click(object sender, RoutedEventArgs e)
    {
        const string wikiUrl = "https://github.com/optiscaler/OptiScaler/wiki";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(wikiUrl)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Warn("Upscaler", $"Could not open OptiScaler wiki URL: {ex.Message}");
            MessageBox.Show(this, $"Could not open browser. Visit:\n{wikiUrl}", "OptiScaler Compatibility List", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private static string FormatVerificationFileLine(UpscalerFileCheckResult file)
    {
        string icon = file.Status switch
        {
            UpscalerFileVerificationStatus.Ok => "✓",
            UpscalerFileVerificationStatus.Outdated => "!",
            UpscalerFileVerificationStatus.Modified when file.IsUserConfig => "!",
            _ => "✕"
        };
        return $"{icon} {file.RelativePath}: {file.Detail}";
    }

    private void Fsr4GpuTierCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || Fsr4GpuTierCombo is null || Fsr4GpuTierCombo.SelectedIndex < 0)
        {
            return;
        }

        _config.Global.PreferredFsr4GpuTier = (Fsr4GpuTier)Math.Clamp(Fsr4GpuTierCombo.SelectedIndex, 0, 3);
        _configStore.SaveConfig(_config);
    }

    private async void DownloadUpscalersButton_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadInProgress)
        {
            try { _downloadCts?.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }

        _downloadInProgress = true;
        using var cts = new CancellationTokenSource();
        _downloadCts = cts;
        CancellationToken ct = cts.Token;

        (bool showAmd, bool showNvidia) = GetUpscalerControlVisibility(SelectedProfile);
        bool downloadFsr4 = showAmd;
        bool downloadDlss = showNvidia;
        if (!downloadFsr4 && !downloadDlss)
        {
            downloadFsr4 = true;
        }

        int totalSteps = 1 + (downloadFsr4 ? 1 : 0) + (downloadDlss ? 1 : 0);
        int currentStep = 1;

        DownloadUpscalersButton.Content = "Cancel Download";
        DownloadProgressBar.Value = 0;
        DownloadProgressBar.Visibility = Visibility.Visible;
        DownloadStatusText.Text = "Starting official GitHub downloads...";
        DownloadStatusText.Visibility = Visibility.Visible;

        UpscalerDownloadResult? optiResult = null;
        UpscalerDownloadResult? fsrResult = null;
        UpscalerDownloadResult? dlssResult = null;

        try
        {
            string baseDir = !string.IsNullOrWhiteSpace(_configStore.DataDirectory)
                ? _configStore.DataDirectory
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ConsoleModePro");

            double stepSlice = 100.0 / totalSteps;
            int stepIndex = 0;

            var optiProgress = new Progress<UpscalerDownloadProgress>(p =>
            {
                if (Dispatcher.HasShutdownStarted || !IsLoaded) return;
                DownloadProgressBar.Value = Math.Clamp(p.Percent * stepSlice / 100.0, 0, 100);
                DownloadStatusText.Text = $"[1/{totalSteps} {p.Stage}] {p.Detail}";
            });

            optiResult = await _upscalerDownloader.DownloadOptiScalerAsync(baseDir, optiProgress, ct);
            if (optiResult.Succeeded)
            {
                _config.Global.OptiScalerLibraryDirectory = optiResult.InstalledDirectory;
                _configStore.SaveConfig(_config);
                if (!Dispatcher.HasShutdownStarted && IsLoaded)
                {
                    LoadLibraryStatusUi();
                }
                _logger.Info("Upscaler", $"Downloaded OptiScaler ({optiResult.VersionTag}) from {optiResult.SourceName}.");
            }
            else if (!ct.IsCancellationRequested)
            {
                _logger.Warn("Upscaler", optiResult.Message);
            }

            if (downloadFsr4 && !ct.IsCancellationRequested)
            {
                stepIndex++;
                currentStep++;
                int capturedStep = currentStep;
                double capturedOffset = stepIndex * stepSlice;
                var fsrProgress = new Progress<UpscalerDownloadProgress>(p =>
                {
                    if (Dispatcher.HasShutdownStarted || !IsLoaded) return;
                    DownloadProgressBar.Value = Math.Clamp(capturedOffset + (p.Percent * stepSlice / 100.0), 0, 100);
                    DownloadStatusText.Text = $"[{capturedStep}/{totalSteps} {p.Stage}] {p.Detail}";
                });

                fsrResult = await _upscalerDownloader.DownloadFsr4OverridesAsync(
                    baseDir,
                    _config.Global.PreferredFsr4GpuTier,
                    fsrProgress,
                    ct);

                if (fsrResult.Succeeded)
                {
                    _config.Global.Fsr4OverrideLibraryDirectory = fsrResult.InstalledDirectory;
                    _configStore.SaveConfig(_config);
                    if (!Dispatcher.HasShutdownStarted && IsLoaded)
                    {
                        LoadLibraryStatusUi();
                    }
                    _logger.Info("Upscaler", $"Downloaded FSR 4 overrides ({fsrResult.VersionTag}) from {fsrResult.SourceName}.");
                }
                else if (!ct.IsCancellationRequested)
                {
                    _logger.Warn("Upscaler", fsrResult.Message);
                }
            }

            if (downloadDlss && !ct.IsCancellationRequested)
            {
                stepIndex++;
                currentStep++;
                int capturedStep = currentStep;
                double capturedOffset = stepIndex * stepSlice;
                var dlssProgress = new Progress<UpscalerDownloadProgress>(p =>
                {
                    if (Dispatcher.HasShutdownStarted || !IsLoaded) return;
                    DownloadProgressBar.Value = Math.Clamp(capturedOffset + (p.Percent * stepSlice / 100.0), 0, 100);
                    DownloadStatusText.Text = $"[{capturedStep}/{totalSteps} {p.Stage}] {p.Detail}";
                });

                dlssResult = await _upscalerDownloader.DownloadNvidiaDlssAsync(baseDir, dlssProgress, ct);
                if (dlssResult.Succeeded)
                {
                    _config.Global.DlssLibraryDirectory = dlssResult.InstalledDirectory;
                    _configStore.SaveConfig(_config);
                    if (!Dispatcher.HasShutdownStarted && IsLoaded)
                    {
                        LoadLibraryStatusUi();
                    }
                    _logger.Info("Upscaler", $"Downloaded NVIDIA DLSS ({dlssResult.VersionTag}) from {dlssResult.SourceName}.");
                }
                else if (!ct.IsCancellationRequested)
                {
                    _logger.Warn("Upscaler", dlssResult.Message);
                }
            }

            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                if (ct.IsCancellationRequested)
                {
                    DownloadStatusText.Text = "Download canceled.";
                }
                else
                {
                    bool allOk = optiResult.Succeeded &&
                                 (!downloadFsr4 || fsrResult is { Succeeded: true }) &&
                                 (!downloadDlss || dlssResult is { Succeeded: true });

                    if (allOk)
                    {
                        var parts = new List<string> { $"OptiScaler {optiResult.VersionTag} ({optiResult.SourceName})" };
                        if (downloadFsr4 && fsrResult is not null)
                        {
                            parts.Add($"FSR 4 overrides ({fsrResult.VersionTag})");
                        }
                        if (downloadDlss && dlssResult is not null)
                        {
                            parts.Add($"NVIDIA DLSS ({dlssResult.VersionTag})");
                        }
                        DownloadStatusText.Text = $"Ready! Downloaded {string.Join(" + ", parts)}.";
                    }
                    else
                    {
                        var messages = new List<string>();
                        if (!string.IsNullOrWhiteSpace(optiResult.Message)) messages.Add(optiResult.Message);
                        if (downloadFsr4 && fsrResult is not null && !string.IsNullOrWhiteSpace(fsrResult.Message)) messages.Add(fsrResult.Message);
                        if (downloadDlss && dlssResult is not null && !string.IsNullOrWhiteSpace(dlssResult.Message)) messages.Add(dlssResult.Message);
                        string summary = string.Join(" ", messages).Trim();
                        DownloadStatusText.Text = summary;
                        MessageBox.Show(this, summary, "Upscaler Download", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                DownloadStatusText.Text = "Download canceled.";
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Upscaler", "Unexpected download error.", ex);
            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                DownloadStatusText.Text = $"Download error: {ex.Message}";
                MessageBox.Show(this, ex.Message, "Upscaler Download", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
            }
            _downloadInProgress = false;

            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                DownloadProgressBar.Visibility = Visibility.Collapsed;
                DownloadUpscalersButton.Content = GetDownloadUpscalersButtonLabel(SelectedProfile);
                LoadLibraryStatusUi();
                RefreshUpscalerInspection();
            }
        }
    }
}
