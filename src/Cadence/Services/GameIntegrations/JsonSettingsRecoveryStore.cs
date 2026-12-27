using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cadence.Models;
using Cadence.Services.Interfaces;

namespace Cadence.Services.GameIntegrations;

public sealed class JsonSettingsRecoveryStore : ISettingsRecoveryStore
{
    public const string FileName = "integration-recovery.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataDirectory;
    private readonly string _filePath;
    private readonly object _sync = new();

    public JsonSettingsRecoveryStore(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new ArgumentException("Data directory must not be empty.", nameof(dataDirectory));
        }

        _dataDirectory = dataDirectory;
        _filePath = Path.Combine(dataDirectory, FileName);
    }

    public void SaveRecoveryRecord(GameSettingsRecoveryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_sync)
        {
            Dictionary<string, GameSettingsRecoveryRecord> records = LoadMapUnlocked();
            records[record.SnapshotId] = record;
            SaveMapUnlocked(records);
        }
    }

    public GameSettingsRecoveryRecord? LoadRecoveryRecord(string snapshotId)
    {
        if (string.IsNullOrWhiteSpace(snapshotId))
        {
            return null;
        }

        lock (_sync)
        {
            Dictionary<string, GameSettingsRecoveryRecord> records = LoadMapUnlocked();
            return records.TryGetValue(snapshotId, out GameSettingsRecoveryRecord? record) ? record : null;
        }
    }

    public IReadOnlyList<GameSettingsRecoveryRecord> LoadAllRecoveryRecords()
    {
        lock (_sync)
        {
            return LoadMapUnlocked().Values.OrderBy(r => r.CreatedAtUtc).ToArray();
        }
    }

    public void ClearRecoveryRecord(string snapshotId)
    {
        if (string.IsNullOrWhiteSpace(snapshotId))
        {
            return;
        }

        lock (_sync)
        {
            Dictionary<string, GameSettingsRecoveryRecord> records = LoadMapUnlocked();
            if (records.Remove(snapshotId))
            {
                SaveMapUnlocked(records);
            }
        }
    }

    private Dictionary<string, GameSettingsRecoveryRecord> LoadMapUnlocked()
    {
        if (!File.Exists(_filePath) ||
            ConfigBoundaryValidator.IsReparsePointOrSymlink(_dataDirectory) ||
            ConfigBoundaryValidator.IsReparsePointOrSymlink(_filePath))
        {
            return new Dictionary<string, GameSettingsRecoveryRecord>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new Dictionary<string, GameSettingsRecoveryRecord>(StringComparer.OrdinalIgnoreCase);
            }

            Dictionary<string, GameSettingsRecoveryRecord>? parsed =
                JsonSerializer.Deserialize<Dictionary<string, GameSettingsRecoveryRecord>>(json, JsonOptions);
            return parsed is null
                ? new Dictionary<string, GameSettingsRecoveryRecord>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, GameSettingsRecoveryRecord>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, GameSettingsRecoveryRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveMapUnlocked(Dictionary<string, GameSettingsRecoveryRecord> records)
    {
        Directory.CreateDirectory(_dataDirectory);
        string json = JsonSerializer.Serialize(records, JsonOptions);
        ConfigBoundaryValidator.WriteAllTextAtomic(_dataDirectory, FileName, json);
    }
}
