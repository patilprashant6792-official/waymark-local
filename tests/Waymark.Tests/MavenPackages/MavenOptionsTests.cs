using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Modules.NuGet.Maven;
using Waymark.Tests.Support;

namespace Waymark.Tests.MavenPackages;

/// <summary>The Maven settings: the default repositories (Central, then Google Maven), https only, absolute folders and positive limits.</summary>
public sealed class MavenOptionsTests
{
    [Fact]
    public void TheDefaultsAreCentralThenGoogleMaven()
    {
        var options = MavenOptions.FromConfiguration(new TestConfiguration());

        Assert.Equal(
            [new Uri(MavenOptions.DefaultRepositoryUrl), new Uri(MavenOptions.GoogleRepositoryUrl)],
            options.RepositoryUrls);
        Assert.Equal(new Uri(MavenOptions.DefaultSearchUrl), options.SearchUrl);
        Assert.Equal(150_000_000, options.MaxArchiveBytes);
        Assert.True(options.UseLocalCaches);
        Assert.True(Path.IsPathFullyQualified(options.WorkDirectory));
        Assert.True(Path.IsPathFullyQualified(options.LocalRepository));
    }

    [Fact]
    public void AConfiguredListReplacesTheDefaultsAndGetsTrailingSlashes()
    {
        var options = MavenOptions.FromConfiguration(new TestConfiguration(("Waymark:Maven:RepositoryUrls", "https://mirror.example/maven2; https://other.example/m2/")));

        Assert.Equal([new Uri("https://mirror.example/maven2/"), new Uri("https://other.example/m2/")], options.RepositoryUrls);
    }

    [Theory]
    [InlineData("Waymark:Maven:RepositoryUrls", "http://repo.example/maven2/")]
    [InlineData("Waymark:Maven:RepositoryUrls", "ftp://repo.example/")]
    [InlineData("Waymark:Maven:SearchUrl", "http://search.example/select")]
    [InlineData("Waymark:Maven:WorkDirectory", "relative/work")]
    [InlineData("Waymark:Maven:LocalRepository", "relative/m2")]
    [InlineData("Waymark:Maven:MaxArchiveBytes", "0")]
    [InlineData("Waymark:Maven:MaxFiles", "-5")]
    [InlineData("Waymark:Maven:LookupTimeoutSeconds", "99999999999")]
    public void BadSettingsAreRefusedAtStartUp(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => MavenOptions.FromConfiguration(new TestConfiguration((key, value))));

    [Fact]
    public void LocalCachesCanBeSwitchedOff() =>
        Assert.False(MavenOptions.FromConfiguration(new TestConfiguration(("Waymark:Maven:UseLocalCaches", "FALSE"))).UseLocalCaches);

    [Theory]
    [InlineData("https://repo.maven.apache.org/maven2/androidx/core/core/1.0.0/core-1.0.0.aar")]
    [InlineData("https://dl.google.com/android/maven2/androidx/core/core/1.13.1/core-1.13.1.aar")]
    public void BothDefaultHostsAreTrusted(string address)
    {
        using var client = new MavenRepositoryClient(MavenOptions.FromConfiguration(new TestConfiguration()), NullLogger<MavenRepositoryClient>.Instance);

        client.EnsureTrusted(new Uri(address));
    }

    [Theory]
    [InlineData("https://maven.example.com/maven2/a/b/1/b-1.jar")]
    [InlineData("http://dl.google.com/android/maven2/a/b/1/b-1.jar")]
    [InlineData("https://dl.google.com:8443/android/maven2/a/b/1/b-1.jar")]
    public void OtherHostsSchemesAndPortsAreNot(string address)
    {
        using var client = new MavenRepositoryClient(MavenOptions.FromConfiguration(new TestConfiguration()), NullLogger<MavenRepositoryClient>.Instance);

        Assert.Throws<InvalidDataException>(() => client.EnsureTrusted(new Uri(address)));
    }
}
