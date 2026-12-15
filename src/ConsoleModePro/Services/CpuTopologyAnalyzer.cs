using ConsoleModePro.Models;

namespace ConsoleModePro.Services;

public static class CpuTopologyAnalyzer
{
    private const int MinimumSafePCoreLogicalThreads = 4;

    public static (nuint Mask, int PCoreCount, int TotalLogicalCores, bool IsHybrid) ComputePCoreMask(
        IReadOnlyList<CpuCoreInfo> cores)
    {
        if (cores is null || cores.Count == 0)
        {
            return (0, 0, 0, false);
        }

        List<CpuCoreInfo> group0 = cores
            .Where(c => c.Group == 0 && c.LogicalProcessorIndex < 64)
            .ToList();

        if (group0.Count == 0)
        {
            return (0, 0, 0, false);
        }

        byte minEfficiency = group0.Min(c => c.EfficiencyClass);
        byte maxEfficiency = group0.Max(c => c.EfficiencyClass);
        if (maxEfficiency == minEfficiency)
        {
            // Homogeneous architecture (e.g. AMD Ryzen or uniform-core Intel): keep OS scheduler unrestricted.
            return (0, group0.Count, group0.Count, false);
        }

        List<CpuCoreInfo> pCores = group0
            .Where(c => c.EfficiencyClass == maxEfficiency)
            .ToList();

        if (pCores.Count < MinimumSafePCoreLogicalThreads)
        {
            // Safety floor: never starve a game onto fewer than 4 logical P-core threads.
            return (0, pCores.Count, group0.Count, true);
        }

        ulong mask = 0;
        foreach (CpuCoreInfo core in pCores)
        {
            mask |= 1UL << core.LogicalProcessorIndex;
        }

        return ((nuint)mask, pCores.Count, group0.Count, true);
    }
}
