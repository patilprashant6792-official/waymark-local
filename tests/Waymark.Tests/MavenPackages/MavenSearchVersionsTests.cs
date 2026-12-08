using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Modules.NuGet.Loading;
using Waymark.Modules.NuGet.Maven;
using Waymark.Tests.Support;

namespace Waymark.Tests.MavenPackages;

/// <summary>pkg_search on Maven shows the latest version maven-metadata.xml lists, not the search index's lagging one (demo F1).</summary>
public sealed class MavenSearchVersionsTests : IDisposable
{
    private const string Repo = MavenTestSupport.Repository;
    private readonly TempDirectory _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task TheVersionComesFromMetadataNotFromTheIndex()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/maven-metadata.xml", Metadata("3.5.3", "4.2.0", "5.0.0-RC1", "5.1.0-SNAPSHOT"));
        using var search = Search(repository, Docs(("org.x", "lib", "3.5.3")));

        var hits = await search.SearchAsync("org.x:lib", 10, false, TestContext.Current.CancellationToken);

        Assert.Equal("4.2.0", Assert.Single(hits).Version);
    }

    [Fact]
    public async Task APrereleaseIsShownOnlyWhenAsked()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/maven-metadata.xml", Metadata("4.2.0", "5.0.0-RC1", "5.1.0-SNAPSHOT"));
        using var search = Search(repository, Docs(("org.x", "lib", "3.5.3")));

        var hits = await search.SearchAsync("org.x:lib", 10, true, TestContext.Current.CancellationToken);

        Assert.Equal("5.0.0-RC1", Assert.Single(hits).Version);
    }

    [Fact]
    public async Task AnArtifactWithoutMetadataKeepsTheIndexVersionAndTheOthersAreStillFixed()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/maven-metadata.xml", Metadata("2.0"));
        using var search = Search(repository, Docs(("org.x", "lib", "1.0"), ("org.y", "gone", "0.9")));

        var hits = await search.SearchAsync("lib gone", 10, false, TestContext.Current.CancellationToken);

        Assert.Equal([("org.x:lib", "2.0"), ("org.y:gone", "0.9")], hits.Select(h => (h.Id, h.Version)));
    }

    [Fact]
    public async Task UnreadableMetadataKeepsTheIndexVersion()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/maven-metadata.xml", "<metadata><versioning>");
        using var search = Search(repository, Docs(("org.x", "lib", "1.0")));

        var hits = await search.SearchAsync("org.x:lib", 10, false, TestContext.Current.CancellationToken);

        Assert.Equal("1.0", Assert.Single(hits).Version);
    }

    [Fact]
    public async Task ARepositoryErrorKeepsTheIndexVersion()
    {
        var repository = new FakeRepository().Status(Repo + "org/x/lib/maven-metadata.xml", HttpStatusCode.InternalServerError);
        using var search = Search(repository, Docs(("org.x", "lib", "1.0")));

        var hits = await search.SearchAsync("org.x:lib", 10, false, TestContext.Current.CancellationToken);

        Assert.Equal("1.0", Assert.Single(hits).Version);
    }

    [Fact]
    public async Task MetadataWithOnlySnapshotsKeepsTheIndexVersion()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/maven-metadata.xml", Metadata("2.0-SNAPSHOT"));
        using var search = Search(repository, Docs(("org.x", "lib", "1.0")));

        var hits = await search.SearchAsync("org.x:lib", 10, false, TestContext.Current.CancellationToken);

        Assert.Equal("1.0", Assert.Single(hits).Version);
    }

    [Fact]
    public async Task NoHitsReadNoMetadata()
    {
        var repository = new FakeRepository();
        using var search = Search(repository, Docs());

        var hits = await search.SearchAsync("nothing", 10, false, TestContext.Current.CancellationToken);

        Assert.Empty(hits);
        Assert.Empty(repository.Requests);
    }

    [Fact]
    public async Task OrderPackagingAndOtherFieldsAreKept()
    {
        var repository = new FakeRepository()
            .Add(Repo + "org/a/one/maven-metadata.xml", Metadata("9.0"))
            .Add(Repo + "org/b/two/maven-metadata.xml", Metadata("8.0"));
        using var search = Search(repository, Docs(("org.a", "one", "1.0"), ("org.b", "two", "2.0")));

        var hits = await search.SearchAsync("one two", 10, false, TestContext.Current.CancellationToken);

        Assert.Equal(
            [new PackageSearchHit("org.a:one", "9.0", null, "packaging jar"), new PackageSearchHit("org.b:two", "8.0", null, "packaging jar")],
            hits);
    }

    private MavenSearch Search(FakeRepository repository, string searchAnswer)
    {
        var options = MavenTestSupport.Options(_folder);
        return new MavenSearch(options, MavenTestSupport.Client(options, repository), new FixedAnswer(searchAnswer), NullLogger.Instance);
    }

    private static string Metadata(params string[] versions) =>
        "<metadata><versioning><versions>" + string.Concat(versions.Select(v => $"<version>{v}</version>")) + "</versions></versioning></metadata>";

    private static string Docs(params (string Group, string Artifact, string Version)[] docs) =>
        "{\"response\":{\"docs\":[" + string.Join(',', docs.Select(d => $"{{\"g\":\"{d.Group}\",\"a\":\"{d.Artifact}\",\"latestVersion\":\"{d.Version}\",\"p\":\"jar\"}}")) + "]}}";

    /// <summary>The search service: every request gets the same JSON answer.</summary>
    private sealed class FixedAnswer(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
