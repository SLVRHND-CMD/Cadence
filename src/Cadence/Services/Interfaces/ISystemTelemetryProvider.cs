using Cadence.Models;

namespace Cadence.Services.Interfaces;

public interface ISystemTelemetryProvider : IDisposable
{
    SystemTelemetrySample? Sample(uint targetPid);
    void Reset();
}
