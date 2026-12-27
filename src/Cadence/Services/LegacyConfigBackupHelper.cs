using System.IO;
using System.Text;
using System.Text.Json;

namespace Cadence.Services;

/// <summary>
/// Creates a one-time pre-migration backup of config.json when legacy v1.x upscaler properties
/// are detected, without overwriting any existing backup or modifying the user's Upscalers folder.
/// </summary>
public static class LegacyConfigBackupHelper
{
    public const string LegacyUpscalerBackupFileName = "config.legacy-upscaler-backup.json";

    private static readonly HashSet<string> LegacyGlobalKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShowAmdUpscalerTools",
        "OptiScalerLibraryDirectory",
        "Fsr4OverrideLibraryDirectory",
        "DlssLibraryDirectory",
        "PreferredFsr4GpuTier"
    };

    private static readonly HashSet<string> LegacyProfileKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "EnableOptiScaler",
        "EnableDlssSwap",
        "Fsr4OverrideVariant",
        "CustomFsr4DllPath"
    };

    public static bool ContainsLegacyUpscalerProperties(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (JsonProperty rootProp in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(rootProp.Name, "Global", StringComparison.OrdinalIgnoreCase) &&
                    rootProp.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty globalProp in rootProp.Value.EnumerateObject())
                    {
                        if (LegacyGlobalKeys.Contains(globalProp.Name))
                        {
                            return true;
                        }
                    }
                }
                else if (string.Equals(rootProp.Name, "Profiles", StringComparison.OrdinalIgnoreCase) &&
                         rootProp.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement profileElem in rootProp.Value.EnumerateArray())
                    {
                        if (profileElem.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        foreach (JsonProperty profileProp in profileElem.EnumerateObject())
                        {
                            if (LegacyProfileKeys.Contains(profileProp.Name))
                            {
                                return true;
                            }
                        }
                    }
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryCreatePreMigrationBackup(
        string dataDirectory,
        string configPath,
        string rawConfigJson,
        out string? backupPath,
        out string? error)
    {
        backupPath = null;
        error = null;

        if (!ContainsLegacyUpscalerProperties(rawConfigJson))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            error = "Config data directory is empty.";
            return false;
        }

        string targetBackupPath = Path.Combine(dataDirectory, LegacyUpscalerBackupFileName);
        if (File.Exists(targetBackupPath))
        {
            backupPath = targetBackupPath;
            return false;
        }

        if (IsReparsePointOrSymlink(targetBackupPath))
        {
            error = $"Refusing to write backup through symlink or reparse point '{targetBackupPath}'.";
            return false;
        }

        string tempPath = $"{targetBackupPath}.{Guid.NewGuid():N}.tmp";
        if (IsReparsePointOrSymlink(tempPath))
        {
            error = $"Refusing to write temporary backup through symlink or reparse point '{tempPath}'.";
            return false;
        }

        try
        {
            Directory.CreateDirectory(dataDirectory);
            byte[] utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(rawConfigJson);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8, 0, utf8.Length);
                fs.Flush(flushToDisk: true);
            }

            if (IsReparsePointOrSymlink(targetBackupPath))
            {
                TryDeleteNonSymlink(tempPath);
                error = $"Refusing to overwrite symlink or reparse point '{targetBackupPath}'.";
                return false;
            }

            File.Move(tempPath, targetBackupPath, overwrite: false);
            backupPath = targetBackupPath;
            return true;
        }
        catch (IOException) when (File.Exists(targetBackupPath))
        {
            TryDeleteNonSymlink(tempPath);
            backupPath = targetBackupPath;
            return false;
        }
        catch (Exception ex)
        {
            TryDeleteNonSymlink(tempPath);
            error = $"Failed to back up '{configPath}' to '{targetBackupPath}': {ex.Message}";
            return false;
        }
    }

    private static bool IsReparsePointOrSymlink(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (fileInfo.LinkTarget is not null)
            {
                return true;
            }

            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null)
            {
                return true;
            }

            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void TryDeleteNonSymlink(string path)
    {
        try
        {
            if (!IsReparsePointOrSymlink(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
