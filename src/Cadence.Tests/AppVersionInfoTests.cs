using Cadence.Services;
using Xunit;

namespace Cadence.Tests;

public sealed class AppVersionInfoTests
{
    [Fact]
    public void AssemblyVersionMetadata_MatchesV000()
    {
        Assert.Equal(new Version(0, 0, 0), AppVersionInfo.CurrentVersion);
        Assert.Equal("0.0.0", AppVersionInfo.SemanticVersion);
        Assert.Equal("v0.0.0", AppVersionInfo.DisplayVersion);
        Assert.Equal("Cadence/0.0.0", AppVersionInfo.HttpUserAgent);
    }

    [Theory]
    [InlineData("1.7.0+abcdef1234", null, "1.7.0")]
    [InlineData("v1.7.0", null, "1.7.0")]
    [InlineData("V1.7.0-rc.1+build42", null, "1.7.0-rc.1")]
    [InlineData("  1.7.0  ", null, "1.7.0")]
    [InlineData("", "1.7.0.0", "1.7.0")]
    [InlineData(null, "1.7.0.0", "1.7.0")]
    public void NormalizeInformationalVersion_HandlesMetadataPrefixesAndFallbacks(
        string? rawInfo,
        string? fallbackAsm,
        string expected)
    {
        Version? asmVer = fallbackAsm is null ? null : Version.Parse(fallbackAsm);

        Assert.Equal(expected, AppVersionInfo.NormalizeInformationalVersion(rawInfo, asmVer));
    }

    [Fact]
    public void BuildCommitAndDiagnosticVersion_UseConsistentFormat()
    {
        Assert.Equal(AppVersionInfo.LocalBuildCommitFallback, AppVersionInfo.BuildCommit);
        Assert.Equal(
            $"{AppVersionInfo.DisplayVersion} ({AppVersionInfo.BuildCommit})",
            AppVersionInfo.DiagnosticVersion);
    }

    [Theory]
    [InlineData("531b4e7f7fa84fcab06d822ad88fcdfced22195c", "531b4e7")]
    [InlineData("ABCDEF1234567890", "abcdef1")]
    [InlineData("1234abc", "1234abc")]
    [InlineData("  531b4e7f7fa84f  ", "531b4e7")]
    [InlineData("", "local")]
    [InlineData("   ", "local")]
    [InlineData(null, "local")]
    [InlineData("abc123", "local")]
    [InlineData("../evil/sha", "local")]
    [InlineData("not-a-sha", "local")]
    public void NormalizeBuildCommit_ValidatesHexAndFallsBackToLocal(string? rawCommit, string expected)
    {
        Assert.Equal(expected, AppVersionInfo.NormalizeBuildCommit(rawCommit));
    }
}
