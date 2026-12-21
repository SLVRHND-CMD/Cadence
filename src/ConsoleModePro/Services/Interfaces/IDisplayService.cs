using ConsoleModePro.Models;

namespace ConsoleModePro.Services.Interfaces;

public interface IDisplayService
{
    DisplayCapabilities GetPrimaryDisplayCapabilities();
    bool SetRefreshRate(int refreshRateHz);

    IReadOnlyList<DisplayInfo> GetAvailableDisplays() => [];
    DisplayCapabilities GetDisplayCapabilities(string? deviceName) => GetPrimaryDisplayCapabilities();
    bool SetRefreshRate(string? deviceName, int refreshRateHz) => SetRefreshRate(refreshRateHz);
    bool SetPrimaryDisplay(string deviceName) => false;
    bool? GetHdrEnabled(string? deviceName) => null;
    bool SetHdrEnabled(string? deviceName, bool enabled) => false;
}
