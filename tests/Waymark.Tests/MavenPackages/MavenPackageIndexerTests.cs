using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.NuGetIndex;
using Waymark.Data.Stores;
using Waymark.Host.NuGetAdmin;
using Waymark.Languages.Java;
using Waymark.Modules.NuGet;
using Waymark.Modules.NuGet.Indexing;
using Waymark.Modules.NuGet.Loading;
using Waymark.Modules.NuGet.Maven;
using Waymark.Tests.Code;
using Waymark.Tests.Replace;
using Waymark.Tests.Support;

namespace Waymark.Tests.MavenPackages;

/// <summary>The Maven indexer over a real database: build once, reuse, refresh, latest stable, prerelease and BOM errors.</summary>
public sealed class MavenPackageIndexerTests : IAsyncDisposable
{
    private const string Repo = MavenTestSupport.Repository;
    private readonly TempDirectory _folder = new();
    private TestDatabase? _database;

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }

        _folder.Dispose();
    }

    [Fact]
    public async Task TheFirstCallBuildsAndTheSecondReuses()
    {
        var repository = Library("1.0");
        var indexer = await IndexerAsync(repository);

        var first = await indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken);
        var requests = repository.Requests.Count;
        var second = await indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken);

        Assert.Equal(NuGetIndexState.Ready, first.State);
        Assert.Equal(MavenPackageIndexer.SchemaVersion, first.SchemaVersion);
        Assert.Equal(new NuGetPackageKey("org.x:lib", "1.0", PackageEcosystems.MavenTarget), first.Key);
        Assert.True(first.SymbolCount >= 2);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(requests, repository.Requests.Count);
    }

    [Fact]
    public async Task RefreshRebuilds()
    {
        var repository = Library("1.0");
        var indexer = await IndexerAsync(repository);
        await indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken);
        var requests = repository.Requests.Count;

        await indexer.EnsureIndexedAsync(Request("1.0"), true, TestContext.Current.CancellationToken);

        Assert.True(repository.Requests.Count > requests);
    }

    [Fact]
    public async Task LatestStableSkipsCandidatesAndSnapshotsUnlessAsked()
    {
        var repository = Library("1.0").Add(Repo + "org/x/lib/maven-metadata.xml",
            "<metadata><versioning><versions><version>1.0</version><version>2.0-rc1</version><version>2.1-SNAPSHOT</version></versions></versioning></metadata>");
        AddRelease(repository, "2.0-rc1");
        var indexer = await IndexerAsync(repository);

        var stable = await indexer.EnsureIndexedAsync(Request(null), false, TestContext.Current.CancellationToken);
        var preview = await indexer.EnsureIndexedAsync(Request(null, includePrerelease: true), false, TestContext.Current.CancellationToken);

        Assert.Equal("1.0", stable.Key.Version);
        Assert.Equal("2.0-rc1", preview.Key.Version);
    }

    [Fact]
    public async Task ABomIsReportedWithWhatItManages()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0", "pom",
            "<dependencyManagement><dependencies><dependency><groupId>org.x</groupId><artifactId>core</artifactId><version>1.0</version></dependency></dependencies></dependencyManagement>"));
        var indexer = await IndexerAsync(repository);

        var ex = await Assert.ThrowsAsync<MavenPomPackageException>(() => indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken));

        Assert.IsAssignableFrom<NuGetLoadException>(ex);
        Assert.Contains("org.x:core:1.0", ex.Message, StringComparison.Ordinal);
        Assert.Equal(("org.x:lib", "1.0"), (ex.ArtifactId, ex.ArtifactVersion));
        Assert.Equal("core", Assert.Single(ex.Managed).ArtifactId);
    }

    [Fact]
    public async Task ABomsPropertiesAreResolved()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0", "pom",
            "<properties><flyway.version>12.11.0</flyway.version></properties>" + Managed(
                ("org.flywaydb", "flyway-core", "${flyway.version}"),
                ("org.flywaydb", "flyway-database-postgresql", "${flyway.version}"),
                ("org.loose", "floating", "${nowhere.version}"))));
        var indexer = await IndexerAsync(repository);

        var ex = await Assert.ThrowsAsync<MavenPomPackageException>(() => indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken));

        Assert.Equal(
            [("org.flywaydb:flyway-core", "12.11.0"), ("org.flywaydb:flyway-database-postgresql", "12.11.0"), ("org.loose:floating", (string?)null)],
            ex.Managed.Select(m => ($"{m.GroupId}:{m.ArtifactId}", m.Version)));
        Assert.DoesNotContain("${", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AParentPomManagesWhatItsOwnParentManages()
    {
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0", "pom",
                "<parent><groupId>org.x</groupId><artifactId>deps</artifactId><version>2.0</version></parent>"))
            .Add(Repo + "org/x/deps/2.0/deps-2.0.pom", MavenTestSupport.Pom("org.x", "deps", "2.0", "pom",
                "<properties><web.version>7.1.0</web.version></properties>" + Managed(("org.web", "web", "${web.version}"))));
        var indexer = await IndexerAsync(repository);

        var ex = await Assert.ThrowsAsync<MavenPomPackageException>(() => indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken));

        Assert.Equal("org.x:deps:2.0", ex.Parent);
        var web = Assert.Single(ex.Managed);
        Assert.Equal(("org.web", "web", "7.1.0"), (web.GroupId, web.ArtifactId, web.Version));
        Assert.Empty(ex.MissingPoms);
    }

    [Fact]
    public async Task ABomImportedByTheBomIsFollowed()
    {
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0", "pom",
                "<properties><inner.version>3.0</inner.version></properties><dependencyManagement><dependencies>"
                + "<dependency><groupId>org.inner</groupId><artifactId>inner-bom</artifactId><version>${inner.version}</version><type>pom</type><scope>import</scope></dependency>"
                + "</dependencies></dependencyManagement>"))
            .Add(Repo + "org/inner/inner-bom/3.0/inner-bom-3.0.pom", MavenTestSupport.Pom("org.inner", "inner-bom", "3.0", "pom", Managed(("org.inner", "util", "3.0.1"))));
        var indexer = await IndexerAsync(repository);

        var ex = await Assert.ThrowsAsync<MavenPomPackageException>(() => indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken));

        Assert.Equal(("util", "3.0.1"), (Assert.Single(ex.Managed).ArtifactId, Assert.Single(ex.Managed).Version));
    }

    [Fact]
    public async Task AParentThatCannotBeFetchedIsListedAsMissing()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0", "pom",
            "<parent><groupId>org.gone</groupId><artifactId>parent</artifactId><version>9</version></parent>"));
        var indexer = await IndexerAsync(repository);

        var ex = await Assert.ThrowsAsync<MavenPomPackageException>(() => indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken));

        Assert.Empty(ex.Managed);
        Assert.Contains("org.gone:parent:9", ex.MissingPoms);
        Assert.Contains("look up its parent org.gone:parent:9", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownArtifactSaysSo()
    {
        var indexer = await IndexerAsync(new FakeRepository());

        var ex = await Assert.ThrowsAsync<NuGetLoadException>(() => indexer.EnsureIndexedAsync(Request(null), false, TestContext.Current.CancellationToken));

        Assert.Contains("no artifact 'org.x:lib'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASchemaVersionChangeRebuilds()
    {
        var repository = Library("1.0");
        var indexer = await IndexerAsync(repository);
        var first = await indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken);
        await _database!.ExecuteAsync($"UPDATE nuget_packages SET schema_version = 1 WHERE id = {first.Id}", TestContext.Current.CancellationToken);
        var requests = repository.Requests.Count;

        var rebuilt = await indexer.EnsureIndexedAsync(Request("1.0"), false, TestContext.Current.CancellationToken);

        Assert.Equal(MavenPackageIndexer.SchemaVersion, rebuilt.SchemaVersion);
        Assert.True(repository.Requests.Count > requests);
    }

    private static PackageIndexRequest Request(string? version, bool includePrerelease = false) =>
        new("org.x:lib", version, PackageEcosystems.MavenTarget, includePrerelease, null, PackageEcosystems.Maven);

    private static string Managed(params (string Group, string Artifact, string Version)[] entries) =>
        "<dependencyManagement><dependencies>"
        + string.Concat(entries.Select(e => $"<dependency><groupId>{e.Group}</groupId><artifactId>{e.Artifact}</artifactId><version>{e.Version}</version></dependency>"))
        + "</dependencies></dependencyManagement>";

    private static FakeRepository Library(string version)
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/maven-metadata.xml", $"<metadata><versioning><versions><version>{version}</version></versions></versioning></metadata>");
        AddRelease(repository, version);
        return repository;
    }

    private static void AddRelease(FakeRepository repository, string version)
    {
        repository.Add($"{Repo}org/x/lib/{version}/lib-{version}.pom", MavenTestSupport.Pom("org.x", "lib", version));
        repository.Add($"{Repo}org/x/lib/{version}/lib-{version}-sources.jar", MavenTestSupport.Jar(
            ("org/x/Client.java", "package org.x;\n/** A client. */\npublic class Client {\n  public Client(String url) {}\n  public void send(String body) {}\n}\n")));
    }

    private async Task<MavenPackageIndexer> IndexerAsync(FakeRepository repository)
    {
        _database ??= await TestDatabase.CreateAsync(TestContext.Current.CancellationToken);
        var options = MavenTestSupport.Options(_folder);
        var client = MavenTestSupport.Client(options, repository);
        var loader = new MavenPackageLoader(client, new LocalMavenCache(options), options, NullLogger<MavenPackageLoader>.Instance);
        return new MavenPackageIndexer(
            client,
            loader,
            new JavaIndexer(JavaTestSupport.Limits, NullLogger<JavaIndexer>.Instance),
            options,
            new NuGetIndexStore(_database.Connections, _database.Writes),
            NuGetIndexOptions.FromConfiguration(new ConfigurationBuilder().Build()),
            TimeProvider.System,
            NullLogger<MavenPackageIndexer>.Instance);
    }
}

/// <summary>Versions and ids the project pins for Maven, and the older ecosystems unchanged.</summary>
public sealed class PackagePinsMavenTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly TempDirectory _folder = new();

    public void Dispose()
    {
        _workspace.Dispose();
        _folder.Dispose();
    }

    [Fact]
    public async Task TheVersionComesFromThePom()
    {
        WritePom("<dependency><groupId>com.google.guava</groupId><artifactId>guava</artifactId><version>33.2.1-jre</version></dependency>");

        var (id, version) = await Pins().ResolveAsync("maven", "test", null, "com.google.guava:guava", TestContext.Current.CancellationToken);

        Assert.Equal(("com.google.guava:guava", "33.2.1-jre"), (id, version));
    }

    [Fact]
    public async Task ABareArtifactBecomesTheProjectsCoordinates()
    {
        WritePom("<dependency><groupId>com.google.guava</groupId><artifactId>guava</artifactId><version>33.2.1-jre</version></dependency>");

        var (id, _) = await Pins().ResolveAsync("maven", "test", null, "guava", TestContext.Current.CancellationToken);

        Assert.Equal("com.google.guava:guava", id);
    }

    [Fact]
    public async Task AnUnresolvedVersionSaysWhatToDo()
    {
        WritePom("<dependency><groupId>org.x</groupId><artifactId>managed</artifactId></dependency>");

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Pins().ResolveAsync("maven", "test", null, "org.x:managed", TestContext.Current.CancellationToken));

        Assert.Contains("java_deps", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAWorkspaceABareArtifactIsRefusedAndCoordinatesPassThrough()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Pins().ResolveAsync("maven", null, null, "guava", TestContext.Current.CancellationToken));
        var (id, version) = await Pins().ResolveAsync("maven", null, null, "com.google.guava:guava", TestContext.Current.CancellationToken);

        Assert.Contains("group:artifact", ex.Message, StringComparison.Ordinal);
        Assert.Equal(("com.google.guava:guava", null), (id, version));
    }

    [Fact]
    public async Task TheOlderEcosystemsAreUnchanged()
    {
        var (id, version) = await Pins().ResolveAsync("npm", null, null, "zod", TestContext.Current.CancellationToken);

        Assert.Equal(("zod", null), (id, version));
        Assert.Null(await Pins().FindAsync("pypi", null, null, "requests", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheJdkTakesTheProjectsJavaRelease()
    {
        _workspace.Write("pom.xml", System.Text.Encoding.UTF8.GetBytes(MavenTestSupport.Pom("com.example", "app", "1.0", "jar",
            "<properties><maven.compiler.release>17</maven.compiler.release></properties>")));

        var withProject = await Pins().ResolveAsync("maven", "test", null, "JDK", TestContext.Current.CancellationToken);
        var without = await Pins().ResolveAsync("maven", null, null, "jdk", TestContext.Current.CancellationToken);

        Assert.Equal(("jdk", "17"), withProject);
        Assert.Equal(("jdk", (string?)null), without);
    }

    [Fact]
    public async Task TheJdkWithoutABuildHasNoVersion()
    {
        var (id, version) = await Pins().ResolveAsync("maven", "test", null, "jdk", TestContext.Current.CancellationToken);

        Assert.Equal(("jdk", (string?)null), (id, version));
    }
    private void WritePom(string dependencies) =>
        _workspace.Write("pom.xml", System.Text.Encoding.UTF8.GetBytes(MavenTestSupport.Pom("com.example", "app", "1.0", "jar", $"<dependencies>{dependencies}</dependencies>")));

    private IPackagePins Pins()
    {
        var options = MavenTestSupport.Options(_folder);
        return new PackagePins(
            new FolderPathGuard(_workspace.Workspace),
            new Waymark.Core.Text.NullJavaDepsCache(),
            MavenTestSupport.Client(options, new FakeRepository()),
            options,
            NullLogger<PackagePins>.Instance);
    }
}

/// <summary>Labels and links of a Maven artifact on the admin pages.</summary>
public sealed class NuGetLinksMavenTests
{
    private static readonly NuGetPackageKey Key = new("org.x:lib", "1.2", PackageEcosystems.MavenTarget);

    [Fact]
    public void LabelsAndRegistry()
    {
        Assert.Equal("Maven", NuGetLinks.EcosystemLabel(Key));
        Assert.Equal("Maven Central", NuGetLinks.RegistryName(Key));
        Assert.Equal("https://central.sonatype.com/artifact/org.x/lib/1.2", NuGetLinks.OnNuGetOrg(Key));
    }

    [Fact]
    public void TheExplorerAddressRoundTripsTheColon()
    {
        var address = NuGetLinks.Explore(Key);
        var segment = Uri.UnescapeDataString(address.Split('/')[2]);

        Assert.Equal("/packages/org.x%3Alib/1.2/maven", address);
        Assert.Equal("org.x:lib", NuGetLinks.DecodeId(segment));
    }
}
