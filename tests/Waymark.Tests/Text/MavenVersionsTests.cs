using Waymark.Core.Text;

namespace Waymark.Tests.Text;

public sealed class MavenVersionsTests
{
    [Theory]
    [InlineData("1.0", "1.0.0", 0)]
    [InlineData("1", "1.0.0", 0)]
    [InlineData("2.0.0.Final", "2.0.0", 0)]
    [InlineData("1.0-ga", "1.0", 0)]
    [InlineData("1.0-rc1", "1.0", -1)]
    [InlineData("1.0-cr1", "1.0-rc1", 0)]
    [InlineData("1.0-sp1", "1.0", 1)]
    [InlineData("1.0-alpha1", "1.0-beta1", -1)]
    [InlineData("1.0-beta1", "1.0-M1", -1)]
    [InlineData("1.0-M1", "1.0-rc1", -1)]
    [InlineData("1.0-rc1", "1.0-SNAPSHOT", -1)]
    [InlineData("1.0-SNAPSHOT", "1.0", -1)]
    [InlineData("1.10", "1.9", 1)]
    [InlineData("1.0.1", "1.0-rc", 1)]
    [InlineData("1.0-foo", "1.0", 1)]
    [InlineData("1.0-bar", "1.0-foo", -1)]
    [InlineData("33.4.0-jre", "33.3.1-jre", 1)]
    [InlineData("1.0.0.1", "1.0", 1)]
    public void VersionsFollowMavensOrder(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(MavenVersions.Compare(a, b)));
        Assert.Equal(-expected, Math.Sign(MavenVersions.Compare(b, a)));
    }

    [Theory]
    [InlineData("1.2.3", true)]
    [InlineData("1.0-SNAPSHOT", true)]
    [InlineData("[1.0,2.0)", false)]
    [InlineData("[1.5]", false)]
    [InlineData("LATEST", false)]
    [InlineData("RELEASE", false)]
    [InlineData("1.+", false)]
    [InlineData("${lib.version}", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsExactRefusesRangesAndPlaceholders(string? spec, bool expected) => Assert.Equal(expected, MavenVersions.IsExact(spec));

    [Theory]
    [InlineData("[1.5]", "1.5")]
    [InlineData("[1.0,2.0)", null)]
    [InlineData("1.5", null)]
    [InlineData(null, null)]
    public void ASingleVersionRangeIsExact(string? spec, string? expected) => Assert.Equal(expected, MavenVersions.ExactFromRange(spec));

    [Theory]
    [InlineData("1.0-M1", true)]
    [InlineData("1.0-alpha-2", true)]
    [InlineData("2.0.0-RC3", true)]
    [InlineData("1.0-SNAPSHOT", true)]
    [InlineData("1.0", false)]
    [InlineData("33.4.0-jre", false)]
    [InlineData("5.3.Final", false)]
    public void PrereleasesAreRecognised(string version, bool expected) => Assert.Equal(expected, MavenVersions.IsPrerelease(version));

    [Fact]
    public void LatestStableSkipsPrereleasesAndSnapshots()
    {
        string[] versions = ["1.0", "1.1-rc1", "1.0.1", "2.0-SNAPSHOT", "0.9"];

        Assert.Equal("1.0.1", MavenVersions.LatestStable(versions, includePrerelease: false));
        Assert.Equal("1.1-rc1", MavenVersions.LatestStable(versions, includePrerelease: true));
        Assert.Null(MavenVersions.LatestStable(["1.0-SNAPSHOT"], includePrerelease: true));
        Assert.Null(MavenVersions.LatestStable(null, includePrerelease: false));
    }
}
