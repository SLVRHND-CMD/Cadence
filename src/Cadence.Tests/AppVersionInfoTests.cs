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
}
