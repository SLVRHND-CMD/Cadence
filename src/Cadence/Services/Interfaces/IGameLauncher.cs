using Cadence.Models;

namespace Cadence.Services.Interfaces;

public sealed record GameLaunchResult(bool Succeeded, int ProcessId, string Message);

/// <summary>
/// Launches a game executable from its profile and probes whether it is running.
/// Abstracted so unit tests never start real processes.
/// </summary>
public interface IGameLauncher
{
    GameLaunchResult Launch(GameProfile profile);
    bool IsProcessRunning(string exeName);
}
