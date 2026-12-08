using System.Text.Json;
using Waymark.Core.NuGetIndex;
using Waymark.Modules.NuGet.Maven;

namespace Waymark.Tests.MavenPackages;

/// <summary>The four ecosystems' names, targets, words and fences.</summary>
public sealed class PackageEcosystemsTests
{
    [Theory]
    [InlineData(null, "nuget")]
    [InlineData("NuGet", "nuget")]
    [InlineData("pypi", "pypi")]
    [InlineData(" npm ", "npm")]
    [InlineData("MAVEN", "maven")]
    public void Parse(string? text, string expected) => Assert.Equal(expected, PackageEcosystems.Parse(text));

    [Fact]
    public void AnUnknownEcosystemNamesTheFour()
    {
        var ex = Assert.Throws<ArgumentException>(() => PackageEcosystems.Parse("cargo"));

        Assert.Contains("nuget, pypi, npm or maven", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("net10.0", "nuget", "namespace(s)", "csharp")]
    [InlineData("pypi", "pypi", "module(s)", "python")]
    [InlineData("npm", "npm", "module(s)", "typescript")]
    [InlineData("maven", "maven", "package(s)", "java")]
    public void OfContainerWordAndFence(string target, string ecosystem, string word, string fence)
    {
        var key = new NuGetPackageKey("x", "1.0", target);

        Assert.Equal((ecosystem, word, fence), (PackageEcosystems.Of(key), PackageEcosystems.ContainerWord(key), PackageEcosystems.Fence(key)));
        Assert.Equal(ecosystem == "nuget" ? null : target, PackageEcosystems.TargetOf(ecosystem));
    }
}

/// <summary>Coordinates, versions and repository paths.</summary>
public sealed class MavenNamesTests
{
    [Theory]
    [InlineData("org.springframework:spring-core", "org.springframework", "spring-core")]
    [InlineData(" com.fasterxml.jackson.core:jackson-databind ", "com.fasterxml.jackson.core", "jackson-databind")]
    [InlineData("Org.X:My_Lib", "Org.X", "My_Lib")]
    public void GoodCoordinates(string id, string group, string artifact) =>
        Assert.Equal(new MavenCoordinates(group, artifact), MavenNames.RequireCoordinates(id, "packageId"));

    [Theory]
    [InlineData("a:b:c")]
    [InlineData(":b")]
    [InlineData("a:")]
    [InlineData("a/b:c")]
    [InlineData("a:b c")]
    [InlineData("../x:y")]
    [InlineData("")]
    [InlineData(null)]
    public void BadCoordinates(string? id) => Assert.Throws<ArgumentException>(() => MavenNames.RequireCoordinates(id, "packageId"));

    [Fact]
    public void ABareArtifactIsExplained()
    {
        var ex = Assert.Throws<ArgumentException>(() => MavenNames.RequireCoordinates("guava", "packageId"));

        Assert.Contains("only an artifact id", ex.Message, StringComparison.Ordinal);
        Assert.True(MavenNames.IsBareArtifact("guava"));
        Assert.False(MavenNames.IsBareArtifact("com.google.guava:guava"));
        Assert.False(MavenNames.IsBareArtifact("a b"));
    }

    [Theory]
    [InlineData("6.1.8")]
    [InlineData("33.2.1-jre")]
    [InlineData("1.0.0-SNAPSHOT")]
    [InlineData("2.17.1")]
    [InlineData("5.0.0.Final")]
    public void ExactVersions(string version) => Assert.Equal(version, MavenNames.RequireVersion(version));

    [Theory]
    [InlineData("[1.0,2.0)")]
    [InlineData("1.+")]
    [InlineData("LATEST")]
    [InlineData("RELEASE")]
    [InlineData("1.0 2.0")]
    [InlineData("1..0")]
    [InlineData("../1.0")]
    public void RefusedVersions(string version) => Assert.Throws<ArgumentException>(() => MavenNames.RequireVersion(version));

    [Fact]
    public void NoVersionIsNull() => Assert.Null(MavenNames.RequireVersion("  "));

    [Fact]
    public void RepositoryPaths()
    {
        var c = new MavenCoordinates("org.springframework", "spring-core");

        Assert.Equal("org/springframework/spring-core/6.1.8/spring-core-6.1.8-sources.jar", MavenNames.RepositoryPath(c, "6.1.8", MavenNames.FileName("spring-core", "6.1.8", "sources", "jar")));
        Assert.Equal("org/springframework/spring-core/maven-metadata.xml", MavenNames.MetadataPath(c));
        Assert.Equal("spring-core-6.1.8.pom", MavenNames.FileName("spring-core", "6.1.8", null, "pom"));
    }
}

/// <summary>The Central search query and how its answer is read.</summary>
public sealed class MavenSearchTests
{
    [Theory]
    [InlineData("jackson databind", "jackson databind")]
    [InlineData("g:com.google.inject a:guice", "g:com.google.inject AND a:guice")]
    [InlineData("com.google.guava:guava", "g:com.google.guava AND a:guava")]
    [InlineData("spring <script>", "spring")]
    [InlineData("", "")]
    public void Queries(string query, string expected) => Assert.Equal(expected, MavenSearch.BuildQuery(query));

    [Fact]
    public void HitsAreRead()
    {
        using var document = JsonDocument.Parse("""
            {"response":{"numFound":2,"docs":[
              {"id":"com.google.guava:guava","g":"com.google.guava","a":"guava","latestVersion":"33.2.1-jre","p":"bundle"},
              {"id":"x","g":"org.x"},
              {"g":"org.y","a":"y","v":"1.0"}]}}
            """);

        var hits = MavenSearch.ReadHits(document.RootElement, 10);

        Assert.Equal(["com.google.guava:guava", "org.y:y"], hits.Select(h => h.Id));
        Assert.Equal(("33.2.1-jre", "packaging bundle"), (hits[0].Version, hits[0].Description));
        Assert.Equal("1.0", hits[1].Version);
    }

    [Fact]
    public void AnAnswerWithoutDocsIsAnError()
    {
        using var document = JsonDocument.Parse("{\"error\":\"x\"}");

        Assert.Throws<JsonException>(() => MavenSearch.ReadHits(document.RootElement, 5));
    }
}
