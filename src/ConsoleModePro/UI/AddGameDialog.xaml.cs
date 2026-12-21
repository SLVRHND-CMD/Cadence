using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace ConsoleModePro.UI;

public partial class AddGameDialog : Window
{
    private sealed class SteamGameItemViewModel
    {
        public required DiscoveredGame Game { get; init; }
        public string DisplayName => Game.DisplayName;
        public string Subtitle => !string.IsNullOrWhiteSpace(Game.SteamAppId)
            ? $"{Game.ExeName}  •  Steam App {Game.SteamAppId}"
            : string.IsNullOrWhiteSpace(Game.Storefront)
                ? Game.ExeName
                : $"{Game.ExeName}  •  {Game.Storefront}";
        public Visibility AntiCheatBadgeVisibility => Game.HasAntiCheatWarning ? Visibility.Visible : Visibility.Collapsed;
        public string AntiCheatNote => Game.AntiCheatNote ?? string.Empty;
    }

    private readonly IProcessWatcher _processWatcher;
    private readonly INativeEngineService _nativeEngine;
    private readonly IGameLibraryScanner? _gameLibraryScanner;

    private IReadOnlyList<SteamGameItemViewModel> _allSteamGames = [];
    private IReadOnlyList<RunningAppInfo> _allRunningApps = [];
    private string _lastAutoFilledDisplayName = string.Empty;
    private string _candidateExePath = string.Empty;
    private string _candidateSteamAppId = string.Empty;

    public AddGameDialog(
        IProcessWatcher processWatcher,
        INativeEngineService nativeEngine,
        IGameLibraryScanner? gameLibraryScanner = null)
    {
        _processWatcher = processWatcher;
        _nativeEngine = nativeEngine;
        _gameLibraryScanner = gameLibraryScanner;

        InitializeComponent();

        LoadSteamGames();
        LoadRunningApps();

        if (_allSteamGames.Count > 0)
        {
            SteamTabRadio.IsChecked = true;
        }
        else
        {
            RunningTabRadio.IsChecked = true;
        }

        UpdateActiveListView();
    }

    public string SelectedExeName { get; private set; } = string.Empty;
    public string SelectedDisplayName { get; private set; } = string.Empty;

    /// <summary>Full executable path when known (Steam scan, Browse, or resolved from the running process); otherwise empty.</summary>
    public string SelectedExePath { get; private set; } = string.Empty;

    /// <summary>Steam App ID when selected from the Steam Library tab; otherwise empty.</summary>
    public string SelectedSteamAppId { get; private set; } = string.Empty;

    internal static string ResolveExePathForName(string candidatePath, string exeName) =>
        !string.IsNullOrWhiteSpace(candidatePath) &&
        string.Equals(Path.GetFileName(candidatePath), Path.GetFileName(exeName?.Trim() ?? string.Empty), StringComparison.OrdinalIgnoreCase)
            ? candidatePath
            : string.Empty;

    internal static string ResolveSteamAppIdForName(string candidateSteamAppId, string candidateExePath, string exeName) =>
        !string.IsNullOrWhiteSpace(candidateSteamAppId) &&
        !string.IsNullOrWhiteSpace(candidateExePath) &&
        string.Equals(Path.GetFileName(candidateExePath), Path.GetFileName(exeName?.Trim() ?? string.Empty), StringComparison.OrdinalIgnoreCase)
            ? candidateSteamAppId.Trim()
            : string.Empty;

    private static string TryGetProcessPath(int processId)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(processId);
            return proc.MainModule?.FileName ?? string.Empty;
        }
        catch
        {
            // Access denied (elevated / protected process) or process exited.
            return string.Empty;
        }
    }

    internal static (bool IsValid, string? NormalizedExe, string? ErrorMessage) ValidateExeInput(
        string? rawInput,
        Func<string, bool> isProtectedExecutable,
        bool showEmptyError)
    {
        string trimmed = rawInput?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return (false, null, showEmptyError ? "Choose a Steam game, running app, or browse for a .exe file." : null);
        }

        string normalizedExe = Path.GetFileName(trimmed);
        if (!normalizedExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(normalizedExe)) ||
            normalizedExe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return (false, null, "Please select a valid .exe executable name (for example, eldenring.exe).");
        }

        if (isProtectedExecutable(normalizedExe))
        {
            return (false, null, $"'{normalizedExe}' is protected and cannot be hooked by Cadence.");
        }

        return (true, normalizedExe, null);
    }

    private void LoadSteamGames()
    {
        if (_gameLibraryScanner is null)
        {
            _allSteamGames = [];
            return;
        }

        try
        {
            _allSteamGames = _gameLibraryScanner.ScanInstalledGames()
                .Select(g => new SteamGameItemViewModel { Game = g })
                .ToList();
        }
        catch
        {
            _allSteamGames = [];
        }
    }

    private void LoadRunningApps()
    {
        _allRunningApps = _processWatcher.GetRunningWindowedApps();
    }

    private void ApplyFilterAndEmptyHint()
    {
        if (SteamGamesList is null || RunningAppsList is null || EmptyListHintText is null)
        {
            return;
        }

        string query = SearchTextBox?.Text?.Trim() ?? string.Empty;
        bool showSteam = SteamTabRadio?.IsChecked == true;

        if (showSteam)
        {
            List<SteamGameItemViewModel> filtered = string.IsNullOrWhiteSpace(query)
                ? _allSteamGames.ToList()
                : _allSteamGames.Where(item =>
                    item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Game.ExeName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.Game.Storefront.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            SteamGamesList.ItemsSource = filtered;
            EmptyListHintText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyListHintText.Text = _allSteamGames.Count == 0
                ? "No installed games detected (Steam, Epic, GOG, Xbox, Playnite) — switch to Running Apps or click Browse .exe…"
                : "No installed games match your filter.";
        }
        else
        {
            List<RunningAppInfo> filtered = string.IsNullOrWhiteSpace(query)
                ? _allRunningApps.ToList()
                : _allRunningApps.Where(app =>
                    app.WindowTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    app.ExeName.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToList();

            RunningAppsList.ItemsSource = filtered;
            EmptyListHintText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyListHintText.Text = _allRunningApps.Count == 0
                ? "No running windows found — launch your game or click Browse .exe…"
                : "No running apps match your filter.";
        }
    }

    private void UpdateActiveListView()
    {
        if (SteamGamesList is null || RunningAppsList is null)
        {
            return;
        }

        bool showSteam = SteamTabRadio?.IsChecked == true;
        SteamGamesList.Visibility = showSteam ? Visibility.Visible : Visibility.Collapsed;
        RunningAppsList.Visibility = showSteam ? Visibility.Collapsed : Visibility.Visible;
        ApplyFilterAndEmptyHint();
    }

    private void SourceTab_Changed(object sender, RoutedEventArgs e)
    {
        UpdateActiveListView();
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchPlaceholderText is not null)
        {
            SearchPlaceholderText.Visibility = string.IsNullOrEmpty(SearchTextBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        ApplyFilterAndEmptyHint();
    }

    private void RefreshAppsButton_Click(object sender, RoutedEventArgs e)
    {
        if (SteamTabRadio?.IsChecked == true)
        {
            LoadSteamGames();
        }
        else
        {
            LoadRunningApps();
        }

        ApplyFilterAndEmptyHint();
    }

    private void BrowseExeButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Game Executable",
            Filter = "Executable files (*.exe)|*.exe",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            string fileName = Path.GetFileName(dialog.FileName);
            _candidateExePath = dialog.FileName;
            _candidateSteamAppId = string.Empty;
            ExeNameTextBox.Text = fileName;
            if (string.IsNullOrWhiteSpace(DisplayNameTextBox.Text) ||
                string.Equals(DisplayNameTextBox.Text.Trim(), _lastAutoFilledDisplayName, StringComparison.Ordinal))
            {
                string suggested = Path.GetFileNameWithoutExtension(fileName);
                DisplayNameTextBox.Text = suggested;
                _lastAutoFilledDisplayName = suggested;
            }
        }
    }

    private void SteamGamesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SteamGamesList.SelectedItem is SteamGameItemViewModel item)
        {
            _candidateExePath = item.Game.ExePath;
            _candidateSteamAppId = item.Game.SteamAppId ?? string.Empty;
            ExeNameTextBox.Text = item.Game.ExeName;
            DisplayNameTextBox.Text = item.Game.DisplayName;
            _lastAutoFilledDisplayName = item.Game.DisplayName;
        }
    }

    private void SteamGamesList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SteamGamesList.SelectedItem is SteamGameItemViewModel)
        {
            TryConfirmSelection();
        }
    }

    private void RunningAppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RunningAppsList.SelectedItem is RunningAppInfo app)
        {
            _candidateExePath = TryGetProcessPath(app.ProcessId);
            _candidateSteamAppId = string.Empty;
            ExeNameTextBox.Text = app.ExeName;
            DisplayNameTextBox.Text = app.WindowTitle;
            _lastAutoFilledDisplayName = app.WindowTitle;
        }
    }

    private void RunningAppsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RunningAppsList.SelectedItem is RunningAppInfo)
        {
            TryConfirmSelection();
        }
    }

    private void ExeNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ValidateInput(showEmptyError: false);
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        TryConfirmSelection();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void TryConfirmSelection()
    {
        if (!ValidateInput(showEmptyError: true))
        {
            return;
        }

        string exeName = Path.GetFileName(ExeNameTextBox.Text.Trim());
        string displayName = string.IsNullOrWhiteSpace(DisplayNameTextBox.Text)
            ? Path.GetFileNameWithoutExtension(exeName)
            : DisplayNameTextBox.Text.Trim();

        SelectedExeName = exeName;
        SelectedDisplayName = displayName;
        SelectedExePath = ResolveExePathForName(_candidateExePath, exeName);
        SelectedSteamAppId = ResolveSteamAppIdForName(_candidateSteamAppId, _candidateExePath, exeName);
        DialogResult = true;
        Close();
    }

    private bool ValidateInput(bool showEmptyError)
    {
        (bool isValid, _, string? errorMessage) = ValidateExeInput(
            ExeNameTextBox.Text,
            _nativeEngine.IsProtectedExecutable,
            showEmptyError);

        if (!isValid)
        {
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                ShowError(errorMessage);
            }
            else
            {
                ClearError();
            }

            return false;
        }

        ClearError();
        return true;
    }

    private void ShowError(string message)
    {
        ValidationErrorText.Text = message;
        ValidationErrorText.Visibility = Visibility.Visible;
    }

    private void ClearError()
    {
        ValidationErrorText.Text = string.Empty;
        ValidationErrorText.Visibility = Visibility.Collapsed;
    }
}
