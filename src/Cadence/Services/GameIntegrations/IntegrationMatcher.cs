using System.IO;
using Cadence.Models;

namespace Cadence.Services.GameIntegrations;

public static class IntegrationMatcher
{
    private static readonly HashSet<string> GenericExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Game-Win64-Shipping.exe",
        "UE4Game-Win64-Shipping.exe",
        "UnrealGame-Win64-Shipping.exe",
        "Shipping.exe",
        "Game.exe",
        "Client.exe",
        "Launcher.exe"
    };

    public static bool IsGenericExecutableName(string? exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return true;
        }

        string fileName = Path.GetFileName(exeName.Trim());
        return string.IsNullOrWhiteSpace(fileName) || GenericExecutableNames.Contains(fileName);
    }

    public static bool IsProtectedExecutable(GameIdentity game) =>
        NativeEngineService.CheckProtectedExecutable(game.ExeName);

    public static bool CanTrustMatch(GameIdentity game, bool hasSpecificTitleOrPathEvidence)
    {
        if (string.IsNullOrWhiteSpace(game.ExeName) || IsProtectedExecutable(game))
        {
            return false;
        }

        if (game.IsUserConfirmedMapping)
        {
            return true;
        }

        if (!IsGenericExecutableName(game.ExeName))
        {
            return hasSpecificTitleOrPathEvidence;
        }

        // Generic engine executables (e.g. Game-Win64-Shipping.exe) require explicit title ID,
        // build version, or normalized path evidence in addition to adapter-specific checks.
        bool hasIdentityAnchor =
            !string.IsNullOrWhiteSpace(game.TitleId) ||
            !string.IsNullOrWhiteSpace(game.NormalizedExePath);
        return hasSpecificTitleOrPathEvidence && hasIdentityAnchor;
    }

    public static string SanitizeAdapterId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string trimmed = raw.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':') || trimmed.Contains(".."))
        {
            return string.Empty;
        }

        return trimmed;
    }
}
