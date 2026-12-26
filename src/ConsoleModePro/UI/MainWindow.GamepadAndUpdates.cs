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
    private void OnGamepadActionTriggered(object? sender, GamepadAction action)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(() => HandleGamepadAction(action));
    }

    private void HandleGamepadAction(GamepadAction action)
    {
        if (!ShouldProcessGamepadInput(IsVisible, IsActive, WindowState == WindowState.Minimized))
        {
            return;
        }

        IInputElement? focused = Keyboard.FocusedElement;
        ComboBox? activeCombo = focused as ComboBox
            ?? (focused is ComboBoxItem comboItem
                ? ItemsControl.ItemsControlFromItemContainer(comboItem) as ComboBox
                : null);

        switch (action)
        {
            case GamepadAction.PrevSection:
                ProfilesListBox.Focus();
                break;

            case GamepadAction.NextSection:
                if (ProfileWorkspacePanel.Visibility == Visibility.Visible && !Mode60Radio.Focus())
                {
                    ProfileWorkspacePanel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                }
                break;

            case GamepadAction.MoveUp:
            case GamepadAction.MoveDown:
            {
                int delta = action == GamepadAction.MoveUp ? -1 : 1;
                if (activeCombo is { IsDropDownOpen: true } openCombo && openCombo.Items.Count > 0)
                {
                    openCombo.SelectedIndex = Math.Clamp(openCombo.SelectedIndex + delta, 0, openCombo.Items.Count - 1);
                }
                else if (ProfilesListBox.IsKeyboardFocusWithin && _profileItems.Count > 0)
                {
                    int next = Math.Clamp(ProfilesListBox.SelectedIndex + delta, 0, _profileItems.Count - 1);
                    ProfilesListBox.SelectedIndex = next;
                    ProfilesListBox.ScrollIntoView(ProfilesListBox.SelectedItem);
                }
                else if (focused is UIElement element)
                {
                    element.MoveFocus(new TraversalRequest(delta < 0 ? FocusNavigationDirection.Up : FocusNavigationDirection.Down));
                }
                else
                {
                    ProfilesListBox.Focus();
                }
                break;
            }

            case GamepadAction.MoveLeft:
            case GamepadAction.MoveRight:
            {
                int delta = action == GamepadAction.MoveLeft ? -1 : 1;
                if (activeCombo is not null && activeCombo.Items.Count > 0)
                {
                    activeCombo.SelectedIndex = Math.Clamp(activeCombo.SelectedIndex + delta, 0, activeCombo.Items.Count - 1);
                }
                else if (focused is UIElement element)
                {
                    element.MoveFocus(new TraversalRequest(delta < 0 ? FocusNavigationDirection.Left : FocusNavigationDirection.Right));
                }
                else
                {
                    ProfilesListBox.Focus();
                }
                break;
            }

            case GamepadAction.Confirm:
                if (activeCombo is not null)
                {
                    activeCombo.IsDropDownOpen = !activeCombo.IsDropDownOpen;
                }
                else if (focused is CheckBox check && check.IsEnabled)
                {
                    check.IsChecked = check.IsChecked != true;
                    check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                else if (focused is RadioButton radio && radio.IsEnabled)
                {
                    radio.IsChecked = true;
                }
                else if (focused is System.Windows.Controls.Primitives.ToggleButton toggle && toggle.IsEnabled)
                {
                    toggle.IsChecked = toggle.IsChecked != true;
                    toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                else if (focused is System.Windows.Controls.Button button && button.IsEnabled)
                {
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                else if (ProfilesListBox.IsKeyboardFocusWithin && ProfileWorkspacePanel.Visibility == Visibility.Visible)
                {
                    Mode60Radio.Focus();
                }
                break;

            case GamepadAction.Back:
                if (activeCombo is { IsDropDownOpen: true } expandedCombo)
                {
                    expandedCombo.IsDropDownOpen = false;
                }
                else
                {
                    ProfilesListBox.Focus();
                }
                break;

            case GamepadAction.LaunchSelected:
                if (LaunchGameButton.IsEnabled)
                {
                    LaunchGameButton_Click(LaunchGameButton, new RoutedEventArgs());
                }
                else if (ActivateToggleButton.IsEnabled)
                {
                    ActivateToggleButton_Click(ActivateToggleButton, new RoutedEventArgs());
                }
                break;
        }
    }

    private void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        _ = CheckForUpdatesAsync(manual: true);
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateService is null || _updateBusy)
        {
            return;
        }

        _updateBusy = true;
        CheckForUpdatesButton.IsEnabled = false;
        if (manual)
        {
            UpdateStatusText.Text = "Checking GitHub...";
        }

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();

        try
        {
            UpdateCheckResult result = await _updateService.CheckForUpdateAsync(_updateCts.Token);
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (result.UpdateAvailable)
            {
                _availableUpdate = result;
                UpdateStatusText.Text = $"Update {result.LatestVersion} available";
            }
            else if (manual)
            {
                UpdateStatusText.Text = result.Message;
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore shutdown cancellation.
        }
        finally
        {
            _updateBusy = false;
            if (!Dispatcher.HasShutdownStarted)
            {
                CheckForUpdatesButton.IsEnabled = true;
                RefreshUpdateBannerState();
            }
        }
    }

    internal static bool CanInstallUpdate(bool hasAvailableUpdate, bool updateBusy, SessionState sessionState)
        => hasAvailableUpdate && !updateBusy && sessionState == SessionState.Idle;

    private void RefreshUpdateBannerState()
    {
        if (_availableUpdate is null || !_availableUpdate.UpdateAvailable)
        {
            UpdateBannerBorder.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateBannerBorder.Visibility = Visibility.Visible;
        if (_updateBusy)
        {
            InstallUpdateButton.IsEnabled = false;
            return;
        }

        UpdateBannerText.Text = $"Update {_availableUpdate.LatestVersion} Ready";
        bool gameActive = _orchestrator.State != SessionState.Idle;
        InstallUpdateButton.IsEnabled = CanInstallUpdate(
            hasAvailableUpdate: _availableUpdate.UpdateAvailable,
            updateBusy: _updateBusy,
            sessionState: _orchestrator.State);
        if (gameActive)
        {
            UpdateBannerNoteText.Text = "Close your active game session to install this update.";
            UpdateBannerNoteText.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateBannerNoteText.Text = "Downloads, verifies SHA-256, swaps files, and restarts.";
            UpdateBannerNoteText.Visibility = Visibility.Visible;
        }
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateService is null || _availableUpdate is null || _updateBusy)
        {
            return;
        }

        if (_orchestrator.State != SessionState.Idle)
        {
            RefreshUpdateBannerState();
            return;
        }

        _updateBusy = true;
        InstallUpdateButton.IsEnabled = false;
        CheckForUpdatesButton.IsEnabled = false;
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateProgressBar.Value = 5;
        UpdateBannerNoteText.Text = $"Downloading {_availableUpdate.LatestVersion}...";
        UpdateBannerNoteText.Visibility = Visibility.Visible;

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (Dispatcher.HasShutdownStarted || !IsLoaded)
            {
                return;
            }

            UpdateProgressBar.Value = p.Percent;
            UpdateBannerNoteText.Text = p.StatusText;
        });

        try
        {
            UpdateApplyResult staged = await _updateService.DownloadAndStageUpdateAsync(
                _availableUpdate,
                progress,
                _updateCts.Token);

            if (Dispatcher.HasShutdownStarted || !IsLoaded)
            {
                return;
            }

            if (!staged.Succeeded)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateBannerNoteText.Text = staged.Message;
                _updateBusy = false;
                RefreshUpdateBannerState();
                CheckForUpdatesButton.IsEnabled = true;
                return;
            }

            string installDir = AppContext.BaseDirectory;
            bool started = _updateService.LaunchStagedUpdateAndRequestExit(
                staged.StagedDirectory,
                installDir,
                Environment.ProcessId,
                restartMinimizedToTray: false,
                out string launchError,
                targetVersionTag: _availableUpdate.LatestVersion);

            if (!started)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateBannerNoteText.Text = launchError;
                _updateBusy = false;
                RefreshUpdateBannerState();
                CheckForUpdatesButton.IsEnabled = true;
                return;
            }

            AllowRealClose();
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            if (Dispatcher.HasShutdownStarted || !IsLoaded)
            {
                return;
            }

            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateBannerNoteText.Text = $"Update failed: {ex.Message}";
            _updateBusy = false;
            RefreshUpdateBannerState();
            CheckForUpdatesButton.IsEnabled = true;
        }
    }
}
