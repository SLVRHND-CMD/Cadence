namespace ConsoleModePro.Models;

public readonly record struct RationalFps(uint Numerator, uint Denominator)
{
    public bool IsUncapped => Numerator == 0 || Denominator == 0;
    public double EffectiveFps => IsUncapped ? 0.0 : (double)Numerator / Denominator;
}

public sealed class DisplayCapabilities
{
    public string DeviceName { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public int BitsPerPel { get; init; }
    public int CurrentRefreshRateHz { get; init; }
    public double? ExactRefreshRateHz { get; init; }
    public IReadOnlyList<int> SupportedRefreshRatesHz { get; init; } = [];
    public IReadOnlyDictionary<int, double> ExactRefreshRatesByNominalHz { get; init; } = new Dictionary<int, double>();

    public int MaxRefreshRateHz => SupportedRefreshRatesHz.Count > 0
        ? SupportedRefreshRatesHz.Max()
        : CurrentRefreshRateHz;

    public bool Supports40FpsFixed => SupportedRefreshRatesHz.Any(Is40Multiple);
    public bool Supports40FpsVrr => MaxRefreshRateHz >= 119;
    public bool Supports40Fps => Supports40FpsFixed || Supports40FpsVrr;
    public bool Supports30Fps => SupportedRefreshRatesHz.Any(Is30Multiple) || MaxRefreshRateHz >= 59;
    public bool Supports60Fps => SupportedRefreshRatesHz.Any(Is60Multiple) || MaxRefreshRateHz >= 59;

    public static bool Is40Multiple(int hz) => (hz >= 120 && hz % 40 == 0) || hz == 119 || hz == 239;
    public static bool Is30Multiple(int hz) => (hz >= 60 && hz % 30 == 0) || hz == 59 || hz == 119 || hz == 239;
    public static bool Is60Multiple(int hz) => (hz >= 60 && hz % 60 == 0) || hz == 59 || hz == 119 || hz == 179 || hz == 239;

    public static int GetTargetFps(TargetFpsMode mode, int customTargetFps = 0) => mode switch
    {
        TargetFpsMode.Performance60 => 60,
        TargetFpsMode.Balanced40 => 40,
        TargetFpsMode.Cinematic30 => 30,
        TargetFpsMode.Custom => Math.Clamp(customTargetFps, 15, 360),
        _ => 0
    };

    public bool IsModeSupported(TargetFpsMode mode, SyncStrategy syncStrategy) => mode switch
    {
        TargetFpsMode.Off => true,
        TargetFpsMode.Custom => true,
        TargetFpsMode.Balanced40 => syncStrategy == SyncStrategy.Vrr ? Supports40FpsVrr : Supports40FpsFixed,
        TargetFpsMode.Performance60 => syncStrategy == SyncStrategy.Vrr
            ? MaxRefreshRateHz >= 59
            : SupportedRefreshRatesHz.Any(Is60Multiple),
        TargetFpsMode.Cinematic30 => syncStrategy == SyncStrategy.Vrr
            ? MaxRefreshRateHz >= 59
            : SupportedRefreshRatesHz.Any(Is30Multiple),
        _ => false
    };

    public int? GetBestRefreshRateHz(TargetFpsMode mode, SyncStrategy syncStrategy)
    {
        if (syncStrategy == SyncStrategy.Vrr || mode is TargetFpsMode.Off or TargetFpsMode.Custom)
        {
            return null;
        }

        switch (mode)
        {
            case TargetFpsMode.Balanced40:
                if (SupportedRefreshRatesHz.Contains(120)) return 120;
                if (SupportedRefreshRatesHz.Contains(119)) return 119;
                int m40 = SupportedRefreshRatesHz.Where(Is40Multiple).OrderBy(hz => hz).FirstOrDefault();
                return m40 > 0 ? m40 : null;

            case TargetFpsMode.Cinematic30:
                if (Is30Multiple(CurrentRefreshRateHz) &&
                    (SupportedRefreshRatesHz.Count == 0 || SupportedRefreshRatesHz.Contains(CurrentRefreshRateHz)))
                {
                    return CurrentRefreshRateHz;
                }
                if (SupportedRefreshRatesHz.Contains(60)) return 60;
                if (SupportedRefreshRatesHz.Contains(59)) return 59;
                int m30 = SupportedRefreshRatesHz.Where(Is30Multiple).OrderBy(hz => hz).FirstOrDefault();
                return m30 > 0 ? m30 : null;

            case TargetFpsMode.Performance60:
                if (Is60Multiple(CurrentRefreshRateHz) &&
                    (SupportedRefreshRatesHz.Count == 0 || SupportedRefreshRatesHz.Contains(CurrentRefreshRateHz)))
                {
                    return CurrentRefreshRateHz;
                }
                if (SupportedRefreshRatesHz.Contains(120)) return 120;
                if (SupportedRefreshRatesHz.Contains(119)) return 119;
                if (SupportedRefreshRatesHz.Contains(60)) return 60;
                if (SupportedRefreshRatesHz.Contains(59)) return 59;
                int m60 = SupportedRefreshRatesHz.Where(Is60Multiple).OrderBy(hz => hz).FirstOrDefault();
                return m60 > 0 ? m60 : null;

            default:
                return null;
        }
    }

    public static int ComputeVrrSafeCapFps(int activeHz)
    {
        if (activeHz <= 0)
        {
            return 15;
        }

        int margin = (int)Math.Ceiling((activeHz * activeHz) / 4096.0);
        return Math.Clamp(activeHz - margin, 15, 360);
    }

    private static int NormalizeNominalHz(int hz) => hz switch
    {
        59 => 60,
        119 => 120,
        179 => 180,
        239 => 240,
        _ => hz
    };

    public int? GetBestVrrCeilingHz(TargetFpsMode mode, int customTargetFps = 0)
    {
        if (mode == TargetFpsMode.Custom)
        {
            int targetFps = GetTargetFps(mode, customTargetFps);
            if (targetFps is <= 0 or >= 48)
            {
                return null;
            }

            int currentNominal = NormalizeNominalHz(CurrentRefreshRateHz);
            if (currentNominal >= targetFps * 2 && currentNominal % targetFps == 0)
            {
                return null;
            }

            int bestCandidate = 0;
            int bestNominal = 0;
            foreach (int candidate in SupportedRefreshRatesHz)
            {
                int nominal = NormalizeNominalHz(candidate);
                if (nominal < targetFps * 2 || nominal % targetFps != 0)
                {
                    continue;
                }

                // Prefer the highest clean LFC ceiling; on NTSC alias tie (e.g. 180 vs 179), prefer exact integer nominal.
                if (nominal > bestNominal || (nominal == bestNominal && candidate == nominal && bestCandidate != bestNominal))
                {
                    bestCandidate = candidate;
                    bestNominal = nominal;
                }
            }

            return bestCandidate > 0 ? bestCandidate : null;
        }

        if (mode is not (TargetFpsMode.Cinematic30 or TargetFpsMode.Balanced40))
        {
            return null;
        }

        bool alreadyClean = mode == TargetFpsMode.Cinematic30
            ? Is30Multiple(CurrentRefreshRateHz)
            : Is40Multiple(CurrentRefreshRateHz);
        if (alreadyClean)
        {
            return null;
        }

        int[] preferred = [240, 239, 120, 119];
        foreach (int candidate in preferred)
        {
            if (SupportedRefreshRatesHz.Contains(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static uint ComputeFixedSyncInterval(TargetFpsMode mode, int activeHz, int customTargetFps = 0)
    {
        int targetFps = GetTargetFps(mode, customTargetFps);
        if (targetFps <= 0 || activeHz <= 0)
        {
            return 0u;
        }

        int normalizedHz = NormalizeNominalHz(activeHz);
        if (normalizedHz % targetFps != 0)
        {
            return 0u;
        }

        int divisor = normalizedHz / targetFps;
        return divisor is >= 1 and <= 4 ? (uint)divisor : 0u;
    }

    public RationalFps GetTargetRationalFps(
        TargetFpsMode mode,
        int customTargetFps,
        int? targetRefreshRateHz)
    {
        int baseFps = GetTargetFps(mode, customTargetFps);
        if (baseFps <= 0)
        {
            return new RationalFps(0, 1);
        }

        if (!targetRefreshRateHz.HasValue)
        {
            return new RationalFps((uint)baseFps, 1);
        }

        double? exactHz = null;
        if (ExactRefreshRatesByNominalHz.TryGetValue(targetRefreshRateHz.Value, out double mappedHz) && mappedHz > 0)
        {
            exactHz = mappedHz;
        }
        else if (ExactRefreshRateHz.HasValue && targetRefreshRateHz.Value == CurrentRefreshRateHz)
        {
            exactHz = ExactRefreshRateHz.Value;
        }
        else if (targetRefreshRateHz.Value is 59 or 119 or 239)
        {
            exactHz = (targetRefreshRateHz.Value + 1) * 1000.0 / 1001.0;
        }

        if (exactHz.HasValue)
        {
            int divisor = (int)Math.Round(exactHz.Value / baseFps);
            if (divisor >= 1)
            {
                double exactTargetFps = exactHz.Value / divisor;
                if (Math.Abs(exactTargetFps - baseFps) > 0.01 && Math.Abs(exactTargetFps - baseFps) < 0.25)
                {
                    uint scaled = (uint)Math.Round(exactTargetFps * 100.0);
                    return new RationalFps(scaled, 100);
                }
            }
        }

        return new RationalFps((uint)baseFps, 1);
    }
}
