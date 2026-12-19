using RadioSignal.Remote;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>How probe versions order: releases, local dev builds of them, and the date-stamped builds from before.</summary>
public class ProbeVersionTests
{
    [Theory]
    [InlineData("1.0.1", "1.0.0")]
    [InlineData("1.1.0", "1.0.9")]
    [InlineData("2.0.0", "1.10.0")]
    [InlineData("1.10.0", "1.9.0")]
    // A release is newer than its dev builds, and a dev build is newer than the release before it
    [InlineData("1.0.1", "1.0.1-dev.202612181530+abc1234")]
    [InlineData("1.0.1-dev.202612181530+abc1234", "1.0.0")]
    // Dev builds of one version order by build time
    [InlineData("1.0.1-dev.202612181531+abc1234", "1.0.1-dev.202612181530+def5678")]
    // Every numbered version is newer than a date-stamped build
    [InlineData("1.0.0", "2026.1214.1530+e553d35")]
    [InlineData("1.0.0-dev.202612181530+abc1234", "2026.1214.1530+e553d35")]
    [InlineData("2026.1215.0900+aaaaaaa", "2026.1214.1530+e553d35")]
    // A readable version is newer than an unreadable one
    [InlineData("1.0.0", "unknown")]
    [InlineData("1.0.0", "?")]
    public void NewerRanksAbove(string newer, string older)
    {
        Assert.True(ProbeVersion.Compare(newer, older) > 0);
        Assert.True(ProbeVersion.Compare(older, newer) < 0);
        Assert.True(ProbeVersion.IsNewer(newer, older));
        Assert.False(ProbeVersion.IsNewer(older, newer));
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    // Build metadata doesn't order
    [InlineData("1.0.0+abc1234", "1.0.0+def5678")]
    [InlineData("1.0.0", "1.0.0+abc1234")]
    public void SameRank(string a, string b)
    {
        Assert.Equal(0, ProbeVersion.Compare(a, b));
        Assert.False(ProbeVersion.IsNewer(a, b));
    }

    [Theory]
    [InlineData("1.0.1-dev.202612181530+abc1234-dirty", "1.0.1-dev.202612181530")]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("2026.1214.1530+e553d35", "2026.1214.1530")]
    public void ShortDropsBuildMetadata(string version, string expected) => Assert.Equal(expected, ProbeVersion.Short(version));

    [Fact]
    public void DevVersionsPassTheSafeVersionCheck() =>
        Assert.True(ProbeUpdateSigner.IsSafeVersion("1.0.1-dev.202612181530+abc1234-dirty"));
}
