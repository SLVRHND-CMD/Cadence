using ConsoleModePro.Models;
using ConsoleModePro.Services;
using ConsoleModePro.Services.Interfaces;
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
}
