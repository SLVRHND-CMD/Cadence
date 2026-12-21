namespace ConsoleModePro.Models;

/// <summary>
/// Represents an installed game discovered from a local game library (e.g. Steam).
/// </summary>
public sealed record DiscoveredGame(
    string DisplayName,
    string ExeName,
    string ExePath,
    string InstallDirectory,
    string? SteamAppId,
    bool HasAntiCheatWarning,
    string? AntiCheatNote,
    string Storefront = "Steam");
