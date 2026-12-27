using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cadence.Models;
using Cadence.Services.GameIntegrations;

namespace Cadence.Services;

public sealed record ProfileImportResult(
    int ImportedCount,
    int UpdatedCount,
    int SkippedCount,
    IReadOnlyList<string> Warnings);

public sealed class ProfileExportBundle
{
    public int SchemaVersion { get; set; } = ProfilePortabilityService.CurrentSchemaVersion;
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    public List<GameProfile> Profiles { get; set; } = [];
}

/// <summary>
/// Exports and imports portable game profiles as JSON while stripping machine-local paths/device IDs,
/// enforcing schema version and safety limits, deduplicating entries, and rejecting protected executables.
/// </summary>
public static class ProfilePortabilityService
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxImportBytes = 5 * 1024 * 1024;
    public const int MaxImportProfiles = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string ExportProfilesToJson(IEnumerable<GameProfile> profiles)
    {
        var bundle = new ProfileExportBundle
        {
            SchemaVersion = CurrentSchemaVersion,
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

        if (Encoding.UTF8.GetByteCount(json) > MaxImportBytes)
        {
            throw new InvalidDataException($"Import file exceeds the {MaxImportBytes / (1024 * 1024)} MB safety limit.");
        }

        List<GameProfile?> incoming = ParseIncomingProfiles(json);
        if (incoming.Count > MaxImportProfiles)
        {
            throw new InvalidDataException($"Import file contains {incoming.Count} profiles, exceeding the {MaxImportProfiles}-profile safety limit.");
        }

        // Stage validated operations first so targetProfiles is never partially mutated if parsing/validation fails.
        List<(GameProfile? Existing, GameProfile Sanitized)> staged = [];
        HashSet<string> seenExecutables = new(StringComparer.OrdinalIgnoreCase);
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

            if (!seenExecutables.Add(normalizedExe))
            {
                skipped++;
                warnings.Add($"Skipped duplicate profile entry for '{normalizedExe}'.");
                continue;
            }

            GameProfile sanitized = SanitizePortableProfile(raw, normalizedExe);
            GameProfile? existing = targetProfiles.FirstOrDefault(p =>
                string.Equals(
                    NativeEngineService.NormalizeExeName(p.ExeName),
                    normalizedExe,
                    StringComparison.OrdinalIgnoreCase));

            staged.Add((existing, sanitized));
        }

        int imported = 0;
        int updated = 0;
        foreach ((GameProfile? existing, GameProfile sanitized) in staged)
        {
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

        // Never trust local filesystem paths, machine-specific device IDs, or auto-injection/instrumentation/config-write triggers from imported files.
        clean.ExePath = string.Empty;
        clean.TargetDisplayDeviceName = string.Empty;
        clean.TargetAudioDeviceId = string.Empty;
        clean.AutoApply = false;
        clean.EnableAdaptiveQuality = false;
        clean.EnableGpuExecutionTimestamps = false;
        clean.EnableResourceInspector = false;

        clean.CustomTargetFps = Math.Clamp(clean.CustomTargetFps, 15, 360);
        if (!Enum.IsDefined(clean.TargetFpsMode)) clean.TargetFpsMode = TargetFpsMode.Balanced40;
        if (!Enum.IsDefined(clean.SyncStrategy)) clean.SyncStrategy = SyncStrategy.FixedIntegerRefresh;
        if (!Enum.IsDefined(clean.PacingMode)) clean.PacingMode = NativePacingMode.HybridWait;
        if (!Enum.IsDefined(clean.DefaultOverlayHudMode)) clean.DefaultOverlayHudMode = NativeOverlayHudMode.Mini;
        if (!Enum.IsDefined(clean.HdrMode)) clean.HdrMode = ProfileHdrMode.Unchanged;
        if (!Enum.IsDefined(clean.ConsoleMotionPreset)) clean.ConsoleMotionPreset = ConsoleMotionPreset.Balanced;
        if (!Enum.IsDefined(clean.MotionBlurPreference)) clean.MotionBlurPreference = MotionBlurPreference.GameDefault;
        clean.AdaptiveMinScalePercent = double.IsFinite(clean.AdaptiveMinScalePercent)
            ? Math.Clamp(clean.AdaptiveMinScalePercent, 50.0, 100.0)
            : 67.0;
        clean.AdaptiveMaxScalePercent = double.IsFinite(clean.AdaptiveMaxScalePercent)
            ? Math.Clamp(clean.AdaptiveMaxScalePercent, clean.AdaptiveMinScalePercent, 100.0)
            : 100.0;
        clean.ConfirmedIntegrationAdapterId = IntegrationMatcher.SanitizeAdapterId(clean.ConfirmedIntegrationAdapterId);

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
        existing.OptimizeCpuScheduling = sanitized.OptimizeCpuScheduling;
        existing.EnableSmartAutoTier = sanitized.EnableSmartAutoTier;
        existing.EnableGpuFencePacing = sanitized.EnableGpuFencePacing;
        existing.EnableVrrSafeCap = sanitized.EnableVrrSafeCap;
        existing.EnableFrameGenCoordination = sanitized.EnableFrameGenCoordination;
        existing.ConsoleMotionPreset = sanitized.ConsoleMotionPreset;
        existing.MotionBlurPreference = sanitized.MotionBlurPreference;
        existing.AdaptiveMinScalePercent = sanitized.AdaptiveMinScalePercent;
        existing.AdaptiveMaxScalePercent = sanitized.AdaptiveMaxScalePercent;
        existing.ConfirmedIntegrationAdapterId = sanitized.ConfirmedIntegrationAdapterId;
        existing.MakeTargetDisplayPrimary = sanitized.MakeTargetDisplayPrimary;
        existing.HdrMode = sanitized.HdrMode;
    }

    private static List<GameProfile?> ParseIncomingProfiles(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            // Legacy raw JSON array format retained for backward compatibility.
            return JsonSerializer.Deserialize<List<GameProfile?>>(json, JsonOptions) ?? [];
        }

        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            if (!doc.RootElement.TryGetProperty("SchemaVersion", out JsonElement schemaElem) ||
                schemaElem.ValueKind != JsonValueKind.Number ||
                !schemaElem.TryGetInt32(out int schemaVersion) ||
                schemaVersion < 1)
            {
                throw new InvalidDataException("Profile export bundle is missing a valid SchemaVersion.");
            }

            if (schemaVersion > CurrentSchemaVersion)
            {
                throw new InvalidDataException(
                    $"Unsupported profile export schema version {schemaVersion}. Cadence supports schema version {CurrentSchemaVersion}.");
            }

            if (!doc.RootElement.TryGetProperty("Profiles", out JsonElement profilesElem) ||
                profilesElem.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Profile export bundle is missing a valid 'Profiles' array.");
            }

            ProfileExportBundle? bundle = JsonSerializer.Deserialize<ProfileExportBundle>(json, JsonOptions);
            return bundle?.Profiles?.Cast<GameProfile?>().ToList() ?? [];
        }

        throw new JsonException("Expected a Cadence profile export object or JSON array.");
    }
}
