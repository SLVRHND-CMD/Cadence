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

    [Theory]
    [InlineData("\"C:\\Games\\Cadence\\Cadence.exe\" --tray", @"C:\Games\Cadence\Cadence.exe")]
    [InlineData(@"C:\Games\Cadence\Cadence.exe --tray", @"C:\Games\Cadence\Cadence.exe")]
    [InlineData(@"C:\Games\Cadence\Cadence.exe", @"C:\Games\Cadence\Cadence.exe")]
    public void TryExtractRegisteredExePath_ParsesQuotedAndUnquotedCommands(string command, string expected)
    {
        bool ok = StartupService.TryExtractRegisteredExePath(command, out string actual);

        Assert.True(ok);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"C:\\Unclosed\\Cadence.exe")]
    public void TryExtractRegisteredExePath_RejectsInvalidValues(string? command)
    {
        Assert.False(StartupService.TryExtractRegisteredExePath(command, out _));
    }

    [Fact]
    public void ShouldRefreshStartupEntry_MigratesLegacyKeyWhenPathMatches()
    {
        const string current = @"C:\Apps\Cadence\Cadence.exe";
        string reg = $"\"{current}\" --tray";

        Assert.True(StartupService.ShouldRefreshStartupEntry(reg, isLegacyValueName: true, current, _ => true));
        Assert.False(StartupService.ShouldRefreshStartupEntry(reg, isLegacyValueName: false, current, _ => true));
    }

    [Fact]
    public void ShouldRefreshStartupEntry_RefreshesStaleVersionedAndLegacyExePathsWhenMissing()
    {
        const string current = @"C:\Apps\Cadence-v1.7.0-win-x64\Cadence.exe";
        const string oldVersioned = "\"C:\\Apps\\Cadence-v1.6.2-win-x64\\Cadence.exe\" --tray";
        const string oldLegacy = "\"C:\\Apps\\ConsoleModePro\\ConsoleModePro.exe\" --tray";

        Assert.True(StartupService.ShouldRefreshStartupEntry(oldVersioned, isLegacyValueName: false, current, _ => false));
        Assert.True(StartupService.ShouldRefreshStartupEntry(oldLegacy, isLegacyValueName: true, current, _ => false));
    }

    [Fact]
    public void ShouldRefreshStartupEntry_SkipsExistingSecondaryInstallAndUnrelatedExe()
    {
        const string current = @"C:\Apps\Cadence-v1.7.0-win-x64\Cadence.exe";
        const string otherCadence = "\"D:\\Other\\Cadence.exe\" --tray";
        const string unrelated = "\"C:\\Tools\\OtherApp.exe\" --tray";

        Assert.False(StartupService.ShouldRefreshStartupEntry(otherCadence, isLegacyValueName: false, current, _ => true));
        Assert.False(StartupService.ShouldRefreshStartupEntry(unrelated, isLegacyValueName: false, current, _ => false));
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
