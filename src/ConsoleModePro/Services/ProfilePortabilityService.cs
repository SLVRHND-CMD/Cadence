using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConsoleModePro.Models;

namespace ConsoleModePro.Services;

public sealed record ProfileImportResult(
    int ImportedCount,
    int UpdatedCount,
    int SkippedCount,
    IReadOnlyList<string> Warnings);

public sealed class ProfileExportBundle
{
    public int SchemaVersion { get; set; } = 1;
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    public List<GameProfile> Profiles { get; set; } = [];
}

/// <summary>
/// Exports and imports portable game profiles as JSON while stripping machine-local paths/device IDs
/// and rejecting protected Windows/system executables.
/// </summary>
public static class ProfilePortabilityService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string ExportProfilesToJson(IEnumerable<GameProfile> profiles)
    {
        var bundle = new ProfileExportBundle
        {
            SchemaVersion = 1,
            ExportedAtUtc = DateTime.UtcNow,
            Profiles = profiles
                .Where(p => p is not null)
                .Select(CreatePortableClone)
                .ToList()
        };

        return JsonSerializer.Serialize(bundle, JsonOptions);
    }

    public static ProfileImportResult ImportProfilesFromJson(string json, List<GameProfile> targetProfiles)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ProfileImportResult(0, 0, 0, ["Import file is empty."]);
        }

        List<GameProfile> incoming = ParseIncomingProfiles(json);
        int imported = 0;
        int updated = 0;
        int skipped = 0;
        List<string> warnings = [];

        foreach (GameProfile? raw in incoming)
        {
            if (raw is null)
            {
                skipped++;
                continue;
            }

            string normalizedExe = NativeEngineService.NormalizeExeName(raw.ExeName);
            if (string.IsNullOrWhiteSpace(normalizedExe))
            {
                skipped++;
                warnings.Add("Skipped profile with empty executable name.");
                continue;
            }

            if (NativeEngineService.CheckProtectedExecutable(normalizedExe))
            {
                skipped++;
                warnings.Add($"Skipped protected executable '{normalizedExe}'.");
                continue;
            }

            GameProfile sanitized = SanitizePortableProfile(raw, normalizedExe);
            GameProfile? existing = targetProfiles.FirstOrDefault(p =>
                string.Equals(
                    NativeEngineService.NormalizeExeName(p.ExeName),
                    normalizedExe,
                    StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                ApplyPortableSettings(existing, sanitized);
                updated++;
            }
            else
            {
                sanitized.Id = Guid.NewGuid().ToString("N");
                targetProfiles.Add(sanitized);
                imported++;
            }
        }

        return new ProfileImportResult(imported, updated, skipped, warnings);
    }

    private static GameProfile CreatePortableClone(GameProfile source)
    {
        GameProfile clone = source.Clone();
        clone.ExeName = NativeEngineService.NormalizeExeName(source.ExeName);
        clone.ExePath = string.Empty;
        clone.CustomFsr4DllPath = string.Empty;
        clone.TargetDisplayDeviceName = string.Empty;
        clone.TargetAudioDeviceId = string.Empty;
        return clone;
    }

    private static GameProfile SanitizePortableProfile(GameProfile raw, string normalizedExe)
    {
        GameProfile clean = raw.Clone();
        clean.ExeName = normalizedExe;
        clean.DisplayName = string.IsNullOrWhiteSpace(raw.DisplayName)
            ? Path.GetFileNameWithoutExtension(normalizedExe)
            : raw.DisplayName.Trim();

        // Never trust local filesystem paths or machine-specific device IDs from imported files.
        clean.ExePath = string.Empty;
        clean.CustomFsr4DllPath = string.Empty;
        clean.TargetDisplayDeviceName = string.Empty;
        clean.TargetAudioDeviceId = string.Empty;

        clean.CustomTargetFps = Math.Clamp(clean.CustomTargetFps, 15, 360);
        if (!Enum.IsDefined(clean.TargetFpsMode)) clean.TargetFpsMode = TargetFpsMode.Balanced40;
        if (!Enum.IsDefined(clean.SyncStrategy)) clean.SyncStrategy = SyncStrategy.FixedIntegerRefresh;
        if (!Enum.IsDefined(clean.PacingMode)) clean.PacingMode = NativePacingMode.HybridWait;
        if (!Enum.IsDefined(clean.DefaultOverlayHudMode)) clean.DefaultOverlayHudMode = NativeOverlayHudMode.Mini;
        if (!Enum.IsDefined(clean.Fsr4OverrideVariant) || clean.Fsr4OverrideVariant == Fsr4OverrideVariant.CustomFile)
        {
            clean.Fsr4OverrideVariant = Fsr4OverrideVariant.None;
        }
        if (!Enum.IsDefined(clean.HdrMode)) clean.HdrMode = ProfileHdrMode.Unchanged;

        return clean;
    }

    private static void ApplyPortableSettings(GameProfile existing, GameProfile sanitized)
    {
        existing.DisplayName = sanitized.DisplayName;
        if (!string.IsNullOrWhiteSpace(sanitized.SteamAppId))
        {
            existing.SteamAppId = sanitized.SteamAppId;
        }
        existing.TargetFpsMode = sanitized.TargetFpsMode;
        existing.CustomTargetFps = sanitized.CustomTargetFps;
        existing.SyncStrategy = sanitized.SyncStrategy;
        existing.PacingMode = sanitized.PacingMode;
        existing.ForceFlipModel = sanitized.ForceFlipModel;
        existing.AllowTearing = sanitized.AllowTearing;
        existing.EnableOverlay = sanitized.EnableOverlay;
        existing.DefaultOverlayHudMode = sanitized.DefaultOverlayHudMode;
        existing.AutoApply = sanitized.AutoApply;
        existing.EnableOptiScaler = sanitized.EnableOptiScaler;
        existing.EnableDlssSwap = sanitized.EnableDlssSwap;
        existing.Fsr4OverrideVariant = sanitized.Fsr4OverrideVariant;
        existing.OptimizeCpuScheduling = sanitized.OptimizeCpuScheduling;
        existing.EnableSmartAutoTier = sanitized.EnableSmartAutoTier;
        existing.EnableGpuFencePacing = sanitized.EnableGpuFencePacing;
        existing.EnableVrrSafeCap = sanitized.EnableVrrSafeCap;
        existing.EnableFrameGenCoordination = sanitized.EnableFrameGenCoordination;
        existing.MakeTargetDisplayPrimary = sanitized.MakeTargetDisplayPrimary;
        existing.HdrMode = sanitized.HdrMode;
    }

    private static List<GameProfile> ParseIncomingProfiles(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            return JsonSerializer.Deserialize<List<GameProfile>>(json, JsonOptions) ?? [];
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            ProfileExportBundle? bundle = JsonSerializer.Deserialize<ProfileExportBundle>(json, JsonOptions);
            return bundle?.Profiles ?? [];
        }

        throw new JsonException("Expected a Cadence profile export object or JSON array.");
    }
}
