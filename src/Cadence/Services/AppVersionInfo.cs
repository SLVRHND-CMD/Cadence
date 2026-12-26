using System.Reflection;

namespace Cadence.Services;

/// <summary>
/// Single authoritative source for Cadence version strings derived from assembly metadata.
/// </summary>
public static class AppVersionInfo
{
    private static readonly Version FallbackVersion = new(1, 7, 0);

    public static Version CurrentVersion { get; } = ResolveCurrentVersion();

    public static string SemanticVersion { get; } = NormalizeInformationalVersion(
        typeof(AppVersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion,
        typeof(AppVersionInfo).Assembly.GetName().Version);

    public static string DisplayVersion => $"v{SemanticVersion}";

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
