using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cadence.Models;
using Cadence.Services.GameIntegrations;
using Cadence.Services.Interfaces;

namespace Cadence.Services;

public sealed class ConfigStore : IConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _ioLock = new();
    private readonly IAppLogger _logger;
    private readonly string _configPath;
    private readonly string _recoveryPath;

    public ConfigStore(IAppLogger? logger = null)
        : this(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ConsoleModePro"),
            logger)
    {
    }

    public ConfigStore(string dataDirectory, IAppLogger? logger = null)
    {
        DataDirectory = dataDirectory;
        _logger = logger ?? NullAppLogger.Instance;
        _configPath = Path.Combine(DataDirectory, "config.json");
        _recoveryPath = Path.Combine(DataDirectory, "recovery.json");
    }

    public string DataDirectory { get; }

    public AppConfig LoadConfig()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_configPath))
            {
                return new AppConfig();
            }

            try
            {
                string json = ReadAllTextWithRetry(_configPath);
                AppConfig config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
                if (LegacyConfigBackupHelper.TryCreatePreMigrationBackup(
                        DataDirectory,
                        _configPath,
                        json,
                        out string? backupPath,
                        out string? backupError))
                {
                    _logger.Info("Config", $"Created pre-migration backup of legacy upscaler config at '{backupPath}'.");
                }
                else if (backupError is not null)
                {
                    _logger.Warn("Config", backupError);
                }
                config.Global ??= new GlobalSettings();
                config.Profiles ??= [];
                config.Profiles.RemoveAll(p =>
                    p is null ||
                    NativeEngineService.CheckProtectedExecutable(p.ExeName) ||
                    (!string.IsNullOrWhiteSpace(p.ExePath) && NativeEngineService.CheckProtectedExecutable(p.ExePath)));

                config.Global.QuickActivateDelaySeconds = Math.Clamp(config.Global.QuickActivateDelaySeconds, 0, 60);
                if (!Enum.IsDefined(config.Global.DefaultSyncStrategy))
                {
                    config.Global.DefaultSyncStrategy = SyncStrategy.FixedIntegerRefresh;
                }
                if (!Enum.IsDefined(config.Global.OverlayChordPreset))
                {
                    config.Global.OverlayChordPreset = OverlayChordPreset.Default;
                }
                if (!Enum.IsDefined(config.Global.OverlayKeyboardHotkey))
                {
                    config.Global.OverlayKeyboardHotkey = OverlayKeyboardHotkey.AltC;
                }

                foreach (GameProfile p in config.Profiles)
                {
                    p.CustomTargetFps = Math.Clamp(p.CustomTargetFps, 15, 360);
                    if (!Enum.IsDefined(p.TargetFpsMode))
                    {
                        p.TargetFpsMode = TargetFpsMode.Balanced40;
                    }
                    if (!Enum.IsDefined(p.SyncStrategy))
                    {
                        p.SyncStrategy = SyncStrategy.FixedIntegerRefresh;
                    }
                    if (!Enum.IsDefined(p.PacingMode))
                    {
                        p.PacingMode = NativePacingMode.HybridWait;
                    }
                    if (!Enum.IsDefined(p.DefaultOverlayHudMode))
                    {
                        p.DefaultOverlayHudMode = NativeOverlayHudMode.Mini;
                    }
                    if (!Enum.IsDefined(p.ConsoleMotionPreset))
                    {
                        p.ConsoleMotionPreset = ConsoleMotionPreset.Balanced;
                    }
                    if (!Enum.IsDefined(p.MotionBlurPreference))
                    {
                        p.MotionBlurPreference = MotionBlurPreference.GameDefault;
                    }
                    p.AdaptiveMinScalePercent = double.IsFinite(p.AdaptiveMinScalePercent)
                        ? Math.Clamp(p.AdaptiveMinScalePercent, 50.0, 100.0)
                        : 67.0;
                    p.AdaptiveMaxScalePercent = double.IsFinite(p.AdaptiveMaxScalePercent)
                        ? Math.Clamp(p.AdaptiveMaxScalePercent, p.AdaptiveMinScalePercent, 100.0)
                        : 100.0;
                    p.ConfirmedIntegrationAdapterId = IntegrationMatcher.SanitizeAdapterId(p.ConfirmedIntegrationAdapterId);
                }
                return config;
            }
            catch (JsonException ex)
            {
                _logger.Error("Config", $"Corrupt JSON in '{_configPath}'; backing up corrupt file and falling back to defaults.", ex);
                BackupCorruptFile(_configPath);
                return new AppConfig();
            }
            catch (Exception ex)
            {
                _logger.Error("Config", $"Temporarily unable to read '{_configPath}' (file preserved); falling back to defaults for this read.", ex);
                return new AppConfig();
            }
        }
    }

    public void SaveConfig(AppConfig config)
    {
        lock (_ioLock)
        {
            string legacyBackupPath = Path.Combine(DataDirectory, LegacyConfigBackupHelper.LegacyUpscalerBackupFileName);
            if (File.Exists(_configPath) && !File.Exists(legacyBackupPath))
            {
                try
                {
                    string existingJson = ReadAllTextWithRetry(_configPath);
                    if (LegacyConfigBackupHelper.TryCreatePreMigrationBackup(
                            DataDirectory,
                            _configPath,
                            existingJson,
                            out string? backupPath,
                            out string? backupError))
                    {
                        _logger.Info("Config", $"Created pre-migration backup of legacy upscaler config at '{backupPath}'.");
                    }
                    else if (backupError is not null)
                    {
                        _logger.Warn("Config", backupError);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn("Config", $"Could not check existing config for legacy backup before save: {ex.Message}");
                }
            }

            WriteAtomicJson(_configPath, config);
        }
    }

    public RecoveryState? LoadRecoveryState()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_recoveryPath))
            {
                return null;
            }

            try
            {
                string json = ReadAllTextWithRetry(_recoveryPath);
                return JsonSerializer.Deserialize<RecoveryState>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.Error("Config", $"Corrupt JSON in '{_recoveryPath}'; backing up corrupt file.", ex);
                BackupCorruptFile(_recoveryPath);
                return null;
            }
            catch (Exception ex)
            {
                _logger.Error("Config", $"Temporarily unable to read '{_recoveryPath}' (file preserved).", ex);
                return null;
            }
        }
    }

    private static string ReadAllTextWithRetry(string path)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd();
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(25);
            }
        }
    }

    public void SaveRecoveryStateAtomic(RecoveryState state)
    {
        lock (_ioLock)
        {
            WriteAtomicJson(_recoveryPath, state);
        }
    }

    public void ClearRecoveryState()
    {
        lock (_ioLock)
        {
            if (File.Exists(_recoveryPath))
            {
                File.Delete(_recoveryPath);
            }
        }
    }

    private void BackupCorruptFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            string baseName = Path.GetFileNameWithoutExtension(filePath);
            string backupName = $"{baseName}.corrupt-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.json";
            string backupPath = Path.Combine(DataDirectory, backupName);
            File.Move(filePath, backupPath, overwrite: true);
            _logger.Warn("Config", $"Backed up corrupt file '{filePath}' to '{backupPath}'.");
        }
        catch (Exception ex)
        {
            _logger.Error("Config", $"Failed to back up corrupt file '{filePath}'.", ex);
        }
    }

    private void WriteAtomicJson<T>(string targetPath, T value)
    {
        Directory.CreateDirectory(DataDirectory);
        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            byte[] utf8Json = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8Json, 0, utf8Json.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp file cleanup.
            }

            throw;
        }
    }
}
