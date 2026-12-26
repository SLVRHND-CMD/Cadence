using System;
using Cadence.Services;
using Cadence.UI;
using Xunit;

namespace Cadence.Tests;

public sealed class StartupServiceTests
{
    [Fact]
    public void BuildStartupCommand_QuotesPathAndAppendsTrayArgument()
    {
        const string exePath = @"C:\Program Files\Cadence\Cadence.exe";

        string command = StartupService.BuildStartupCommand(exePath);

        Assert.Equal($"\"{exePath}\" {StartupService.TrayArgument}", command);
    }

    [Fact]
    public void MatchesProcessPath_MatchesQuotedCommandWithSpacesAndTrayArg()
    {
        const string exePath = @"C:\Program Files\Cadence\Cadence.exe";
        string command = $"\"{exePath}\" --tray";

        Assert.True(StartupService.MatchesProcessPath(command, exePath));
    }

    [Fact]
    public void MatchesProcessPath_MatchesUnquotedPath()
    {
        const string exePath = @"C:\Games\Cadence\Cadence.exe";

        Assert.True(StartupService.MatchesProcessPath(exePath, exePath));
    }

    [Theory]
    [InlineData(@"C:\Other\Cadence.exe", @"C:\Games\Cadence\Cadence.exe")]
    [InlineData("\"C:\\Other\\Cadence.exe\" --tray", @"C:\Games\Cadence\Cadence.exe")]
    [InlineData(null, @"C:\Games\Cadence\Cadence.exe")]
    [InlineData("", @"C:\Games\Cadence\Cadence.exe")]
    [InlineData(@"C:\Games\Cadence\Cadence.exe", null)]
    [InlineData(@"C:\Games\Cadence\Cadence.exe", "")]
    public void MatchesProcessPath_ReturnsFalseOnMismatchOrEmpty(string? registryValue, string? currentProcessPath)
    {
        Assert.False(StartupService.MatchesProcessPath(registryValue, currentProcessPath));
    }

    [Fact]
    public void ValidateExeInput_AcceptsValidExecutableName()
    {
        var result = AddGameDialog.ValidateExeInput(
            "  EldenRing.exe  ",
            NativeEngineService.CheckProtectedExecutable,
            showEmptyError: true);

        Assert.True(result.IsValid);
        Assert.Equal("EldenRing.exe", result.NormalizedExe);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public void ValidateExeInput_RejectsMissingExeExtension()
    {
        var result = AddGameDialog.ValidateExeInput(
            "EldenRing",
            NativeEngineService.CheckProtectedExecutable,
            showEmptyError: true);

        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void ValidateExeInput_RespectsShowEmptyErrorFlag()
    {
        var silent = AddGameDialog.ValidateExeInput(
            "   ",
            NativeEngineService.CheckProtectedExecutable,
            showEmptyError: false);

        var loud = AddGameDialog.ValidateExeInput(
            "   ",
            NativeEngineService.CheckProtectedExecutable,
            showEmptyError: true);

        Assert.False(silent.IsValid);
        Assert.Null(silent.ErrorMessage);

        Assert.False(loud.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(loud.ErrorMessage));
    }

    [Theory]
    [InlineData("explorer.exe")]
    [InlineData("explorer")]
    [InlineData("LosslessScaling.exe")]
    public void ValidateExeInput_BlocksProtectedExecutables(string exeName)
    {
        Assert.True(NativeEngineService.CheckProtectedExecutable(exeName));

        var result = AddGameDialog.ValidateExeInput(
            exeName,
            NativeEngineService.CheckProtectedExecutable,
            showEmptyError: true);

        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }
}
