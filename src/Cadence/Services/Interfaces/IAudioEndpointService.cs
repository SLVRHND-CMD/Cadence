using Cadence.Models;

namespace Cadence.Services.Interfaces;

public interface IAudioEndpointService
{
    IReadOnlyList<AudioEndpointInfo> GetOutputDevices();
    string? GetDefaultOutputDeviceId();
    bool SetDefaultOutputDevice(string deviceId);
}
