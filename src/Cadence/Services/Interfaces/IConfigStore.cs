using Cadence.Models;

namespace Cadence.Services.Interfaces;

public interface IConfigStore
{
    string DataDirectory { get; }

    AppConfig LoadConfig();
    void SaveConfig(AppConfig config);

    RecoveryState? LoadRecoveryState();
    void SaveRecoveryStateAtomic(RecoveryState state);
    void ClearRecoveryState();
}
