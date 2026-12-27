using Cadence.Models;

namespace Cadence.Services.Interfaces;

public interface ISettingsRecoveryStore
{
    void SaveRecoveryRecord(GameSettingsRecoveryRecord record);
    GameSettingsRecoveryRecord? LoadRecoveryRecord(string snapshotId);
    IReadOnlyList<GameSettingsRecoveryRecord> LoadAllRecoveryRecords();
    void ClearRecoveryRecord(string snapshotId);
}
