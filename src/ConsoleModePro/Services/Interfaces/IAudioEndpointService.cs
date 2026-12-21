using ConsoleModePro.Models;

namespace ConsoleModePro.Services.Interfaces;

public interface IAudioEndpointService
{
    IReadOnlyList<AudioEndpointInfo> GetOutputDevices();
    string? GetDefaultOutputDeviceId();
    bool SetDefaultOutputDevice(string deviceId);
}
