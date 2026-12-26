using System.IO;
using Cadence.Services.Interfaces;
using Microsoft.Win32;

namespace Cadence.Services;

public sealed class StartupService : IStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "Cadence";
    private const string LegacyAppValueName = "ConsoleModePro";
    internal const string TrayArgument = "--tray";

    private readonly IAppLogger _logger;

    public StartupService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    internal static string BuildStartupCommand(string processPath) => $"\"{processPath}\" {TrayArgument}";

    internal static bool MatchesProcessPath(string? registryValue, string? currentProcessPath)
    {
        if (string.IsNullOrWhiteSpace(registryValue) || string.IsNullOrWhiteSpace(currentProcessPath))
        {
            return false;
        }

        string trimmed = registryValue.Trim();
        string registeredExe;
        if (trimmed.StartsWith('"'))
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote <= 1)
            {
                return false;
            }

            registeredExe = trimmed[1..closingQuote];
        }
        else
        {
            int firstSpace = trimmed.IndexOf(' ');
            registeredExe = firstSpace > 0 ? trimmed[..firstSpace] : trimmed;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(registeredExe),
                Path.GetFullPath(currentProcessPath.Trim()),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(registeredExe, currentProcessPath.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    public bool IsStartWithWindowsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            string? value = key?.GetValue(AppValueName) as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                value = key?.GetValue(LegacyAppValueName) as string;
            }
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            string? processPath = Environment.ProcessPath;
            return string.IsNullOrWhiteSpace(processPath)
                ? true
                : MatchesProcessPath(value, processPath);
        }
        catch (Exception ex)
        {
            _logger.Error("Startup", "Failed to read Windows startup registry entry.", ex);
            return false;
        }
    }

    public bool SetStartWithWindows(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                _logger.Warn("Startup", $"Registry key HKCU\\{RunKeyPath} could not be opened for writing.");
                return false;
            }

            if (enabled)
            {
                string? processPath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(processPath))
                {
                    _logger.Warn("Startup", "Environment.ProcessPath is unavailable; cannot register startup entry.");
                    return false;
                }

                string command = BuildStartupCommand(processPath);
                key.SetValue(AppValueName, command, RegistryValueKind.String);
                if (key.GetValue(LegacyAppValueName) is not null)
                {
                    key.DeleteValue(LegacyAppValueName, throwOnMissingValue: false);
                }
                _logger.Info("Startup", $"Enabled Start with Windows: {command}");
                return true;
            }

            if (key.GetValue(AppValueName) is not null)
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
            }
            if (key.GetValue(LegacyAppValueName) is not null)
            {
                key.DeleteValue(LegacyAppValueName, throwOnMissingValue: false);
            }
            _logger.Info("Startup", "Disabled Start with Windows.");

            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("Startup", $"Failed to {(enabled ? "enable" : "disable")} Start with Windows.", ex);
            return false;
        }
    }
}
