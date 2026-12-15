using ConsoleModePro.Models;

namespace ConsoleModePro.Services.Interfaces;

public interface ISystemTelemetryProvider : IDisposable
{
    SystemTelemetrySample? Sample(uint targetPid);
    void Reset();
}
