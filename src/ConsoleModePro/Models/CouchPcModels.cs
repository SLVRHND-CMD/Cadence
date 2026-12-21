namespace ConsoleModePro.Models;

public enum ProfileHdrMode
{
    Unchanged = 0,
    ForceOn = 1,
    ForceOff = 2
}

public enum ControllerGlyphStyle
{
    Xbox = 0,
    PlayStation = 1
}

public enum OverlayChordPreset : uint
{
    Default = 0,
    BumperBack = 1,
    BumperStart = 2,
    TriggerBack = 3,
    GuideConfirm = 4
}

public sealed record DisplayInfo(
    string DeviceName,
    string FriendlyName,
    bool IsPrimary,
    int Width,
    int Height,
    int CurrentRefreshRateHz,
    bool HdrSupported,
    bool HdrEnabled);

public sealed record AudioEndpointInfo(
    string Id,
    string FriendlyName,
    bool IsDefault);
