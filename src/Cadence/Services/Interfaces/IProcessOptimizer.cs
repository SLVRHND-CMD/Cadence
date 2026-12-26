using Cadence.Models;

namespace Cadence.Services.Interfaces;

public interface IProcessOptimizer
{
    ProcessOptimizationResult Apply(uint pid, string exeName);
    bool Restore(uint pid);
    StabilityOptimizationFlags GetAppliedFlags(uint pid);
}
