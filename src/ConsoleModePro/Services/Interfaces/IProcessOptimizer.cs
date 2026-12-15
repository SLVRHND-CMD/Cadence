using ConsoleModePro.Models;

namespace ConsoleModePro.Services.Interfaces;

public interface IProcessOptimizer
{
    ProcessOptimizationResult Apply(uint pid, string exeName);
    bool Restore(uint pid);
    StabilityOptimizationFlags GetAppliedFlags(uint pid);
}
