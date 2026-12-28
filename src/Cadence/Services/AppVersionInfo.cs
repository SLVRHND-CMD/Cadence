using System.Reflection;

namespace Cadence.Services;

/// <summary>
/// Single authoritative source for Cadence version strings derived from assembly metadata.
/// </summary>
public static class AppVersionInfo
{
    private static readonly Version FallbackVersion = new(0, 0, 0);

    public static Version CurrentVersion { get; } = ResolveCurrentVersion();

    public static string SemanticVersion { get; } = NormalizeInformationalVersion(
        typeof(AppVersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion,
        typeof(AppVersionInfo).Assembly.GetName().Version);

    public const string LocalBuildCommitFallback = "local";

    public static string DisplayVersion => $"v{SemanticVersion}";

    public static string BuildCommit { get; } = ResolveBuildCommit();

    public static string DiagnosticVersion => $"{DisplayVersion} ({BuildCommit})";

    public static string HttpUserAgent => $"Cadence/{SemanticVersion}";

    internal static string NormalizeInformationalVersion(string? rawInfoVersion, Version? assemblyVersion)
    {
        if (!string.IsNullOrWhiteSpace(rawInfoVersion))
        {
            string trimmed = rawInfoVersion.Trim();
            int plusIdx = trimmed.IndexOf('+');
            if (plusIdx >= 0)
            {
                trimmed = trimmed[..plusIdx];
            }

            trimmed = trimmed.TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                return trimmed;
            }
        }

        Version effective = assemblyVersion ?? FallbackVersion;
        return $"{effective.Major}.{effective.Minor}.{Math.Max(0, effective.Build)}";
    }

    internal static string NormalizeBuildCommit(string? rawCommit)
    {
        if (string.IsNullOrWhiteSpace(rawCommit))
        {
            return LocalBuildCommitFallback;
        }

        string trimmed = rawCommit.Trim();
        if (trimmed.Length < 7)
        {
            return LocalBuildCommitFallback;
        }

        foreach (char c in trimmed)
        {
            bool isHex = (c >= '0' && c <= '9') ||
                         (c >= 'a' && c <= 'f') ||
                         (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return LocalBuildCommitFallback;
            }
        }

        return trimmed[..7].ToLowerInvariant();
    }

    private static string ResolveBuildCommit()
    {
        string? raw = typeof(AppVersionInfo).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attr => string.Equals(attr.Key, "CadenceBuildCommit", StringComparison.Ordinal))
            ?.Value;
        return NormalizeBuildCommit(raw);
    }

    private static Version ResolveCurrentVersion()
    {
        Version? v = typeof(AppVersionInfo).Assembly.GetName().Version;
        if (v is null)
        {
            return FallbackVersion;
        }

        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }
}
