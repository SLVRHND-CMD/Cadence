using ConsoleModePro.Models;
using ConsoleModePro.Services;
using ConsoleModePro.Services.Interfaces;
using ConsoleModePro.UI;
using Xunit;

namespace ConsoleModePro.Tests;

public sealed class CouchPcTests
{
    private sealed class MinimalDisplayService : IDisplayService
    {
        public DisplayCapabilities GetPrimaryDisplayCapabilities() => new()
        {
            DeviceName = @"\\.\DISPLAY1",
            Width = 1920,
            Height = 1080,
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144]
        };

        public bool SetRefreshRate(int refreshRateHz) => true;
    }

    [Fact]
    public void DisplayPositionPlanner_ComputePrimaryShift_ShiftsRelativeCoordinatesToOrigin()
    {
        var displays = new List<DisplayPosition>
        {
            new(@"\\.\DISPLAY1", 0, 0),
            new(@"\\.\DISPLAY2", 1920, -120)
        };

        IReadOnlyList<DisplayPosition>? shifted = DisplayPositionPlanner.ComputePrimaryShift(displays, @"\\.\DISPLAY2");
        Assert.NotNull(shifted);
        Assert.Equal(-1920, shifted[0].X);
        Assert.Equal(120, shifted[0].Y);
        Assert.Equal(0, shifted[1].X);
        Assert.Equal(0, shifted[1].Y);
    }

    [Fact]
    public void DisplayPositionPlanner_ComputePrimaryShift_ReturnsNullWhenAlreadyPrimaryOrMissing()
    {
        var displays = new List<DisplayPosition>
        {
            new(@"\\.\DISPLAY1", 0, 0),
            new(@"\\.\DISPLAY2", 1920, 0)
        };

        Assert.Null(DisplayPositionPlanner.ComputePrimaryShift(displays, @"\\.\DISPLAY1"));
        Assert.Null(DisplayPositionPlanner.ComputePrimaryShift(displays, @"\\.\DISPLAY9"));
        Assert.Null(DisplayPositionPlanner.ComputePrimaryShift(displays, string.Empty));
    }

    [Fact]
    public void IDisplayService_DefaultInterfaceMethods_AreSafeForMinimalImplementations()
    {
        IDisplayService svc = new MinimalDisplayService();
        Assert.Empty(svc.GetAvailableDisplays());
        Assert.Equal(@"\\.\DISPLAY1", svc.GetDisplayCapabilities(@"\\.\DISPLAY2").DeviceName);
        Assert.True(svc.SetRefreshRate(@"\\.\DISPLAY1", 120));
        Assert.False(svc.SetPrimaryDisplay(@"\\.\DISPLAY2"));
        Assert.Null(svc.GetHdrEnabled(@"\\.\DISPLAY1"));
        Assert.False(svc.SetHdrEnabled(@"\\.\DISPLAY1", true));
    }

    [Fact]
    public void GamepadButtonMapper_UsesEdgeDetectionForButtons()
    {
        var mapper = new GamepadButtonMapper();
        ushort all = GamepadButtonMapper.ButtonA | GamepadButtonMapper.ButtonB |
                     GamepadButtonMapper.LeftShoulder | GamepadButtonMapper.RightShoulder |
                     GamepadButtonMapper.ButtonY;

        IReadOnlyList<GamepadAction> first = mapper.EvaluateActions(all, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            [GamepadAction.Confirm, GamepadAction.Back, GamepadAction.PrevSection, GamepadAction.NextSection, GamepadAction.LaunchSelected],
            first);

        // Held buttons do not re-fire
        Assert.Empty(mapper.EvaluateActions(all, 0, 0, TimeSpan.FromMilliseconds(500)));
        Assert.Empty(mapper.EvaluateActions(0, 0, 0, TimeSpan.FromMilliseconds(600)));

        // Releasing and pressing again fires Confirm
        Assert.Equal([GamepadAction.Confirm], mapper.EvaluateActions(GamepadButtonMapper.ButtonA, 0, 0, TimeSpan.FromMilliseconds(700)));
    }

    [Fact]
    public void GamepadButtonMapper_EnforcesStickDeadzoneAndRepeatTiming()
    {
        var mapper = new GamepadButtonMapper();
        Assert.Empty(mapper.EvaluateActions(0, 16383, 16383, TimeSpan.Zero));
        Assert.Equal([GamepadAction.MoveUp], mapper.EvaluateActions(0, 0, 16384, TimeSpan.FromMilliseconds(10)));
        Assert.Empty(mapper.EvaluateActions(0, 0, 20000, TimeSpan.FromMilliseconds(399)));
        Assert.Equal([GamepadAction.MoveUp], mapper.EvaluateActions(0, 0, 20000, TimeSpan.FromMilliseconds(410)));
        Assert.Empty(mapper.EvaluateActions(0, 0, 20000, TimeSpan.FromMilliseconds(540)));
        Assert.Equal([GamepadAction.MoveUp], mapper.EvaluateActions(0, 0, 20000, TimeSpan.FromMilliseconds(550)));
    }

    [Fact]
    public void ControllerGlyphFormatter_FormatsXboxAndPlayStationLabels()
    {
        string xboxHint = ControllerGlyphFormatter.FormatHintBar(ControllerGlyphStyle.Xbox, OverlayChordPreset.TriggerBack);
        Assert.Contains("A Select", xboxHint);
        Assert.Contains("B Back", xboxHint);
        Assert.Contains("LB / RB Pane", xboxHint);
        Assert.Contains("Y Launch", xboxHint);
        Assert.Contains("LT+RT+Back", xboxHint);

        string psHint = ControllerGlyphFormatter.FormatHintBar(ControllerGlyphStyle.PlayStation, OverlayChordPreset.BumperStart);
        Assert.Contains("Cross Select", psHint);
        Assert.Contains("Circle Back", psHint);
        Assert.Contains("L1 / R1 Pane", psHint);
        Assert.Contains("Triangle Launch", psHint);
        Assert.Contains("L1+R1+Options", psHint);

        Assert.Equal("Guide+A", ControllerGlyphFormatter.FormatChordPreset(OverlayChordPreset.GuideConfirm, ControllerGlyphStyle.Xbox));
        Assert.Equal("PS+Cross", ControllerGlyphFormatter.FormatChordPreset(OverlayChordPreset.GuideConfirm, ControllerGlyphStyle.PlayStation));
        Assert.Equal("L1+R1+Create", ControllerGlyphFormatter.FormatChordPreset(OverlayChordPreset.BumperBack, ControllerGlyphStyle.PlayStation));
    }
}
