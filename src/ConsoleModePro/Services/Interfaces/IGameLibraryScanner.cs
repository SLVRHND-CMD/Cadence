using ConsoleModePro.Models;

namespace ConsoleModePro.Services.Interfaces;

/// <summary>
/// Scans locally installed game libraries without starting processes or touching hardware.
/// </summary>
public interface IGameLibraryScanner
{
    IReadOnlyList<DiscoveredGame> ScanInstalledSteamGames();
    IReadOnlyList<DiscoveredGame> ScanInstalledGames() => ScanInstalledSteamGames();
}
