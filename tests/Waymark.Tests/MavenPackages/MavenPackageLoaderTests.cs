using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Modules.NuGet.Loading;
using Waymark.Modules.NuGet.Maven;
using Waymark.Tests.Support;

namespace Waymark.Tests.MavenPackages;

/// <summary>What the loader fetches and unpacks for one artifact: sources, relocations, Gradle redirects, BOMs, Android archives and class files.</summary>
public sealed class MavenPackageLoaderTests : IDisposable
{
    private const string Repo = MavenTestSupport.Repository;
    private static readonly MavenCoordinates Lib = new("org.x", "lib");
    private readonly TempDirectory _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task SourcesAreFoundAndThePomIsKept()
    {
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0"))
            .Add(Repo + "org/x/lib/1.0/lib-1.0.jar", MavenTestSupport.Jar(("org/x/A.class", "x")))
            .Add(Repo + "org/x/lib/1.0/lib-1.0-sources.jar", MavenTestSupport.Jar(("org/x/A.java", "package org.x; public class A {}"), ("org/x/package-info.java", "package org.x;")));

        using var loaded = await Load(repository, Lib, "1.0");

        Assert.Equal(LoadedMavenPackage.FromSources, loaded.ReadFrom);
        Assert.Equal(["org/x/A.java"], loaded.Files.Select(f => f.RelativePath));
        Assert.True(File.Exists(loaded.Files[0].AbsolutePath));
        Assert.True(File.Exists(_folder.PathOf("poms/org/x/lib/1.0/lib-1.0.pom")));
    }

    [Fact]
    public async Task ARelocationIsFollowedOnceAndNotTwice()
    {
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0", "pom", "<distributionManagement><relocation><groupId>org.y</groupId></relocation></distributionManagement>"))
            .Add(Repo + "org/y/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.y", "lib", "1.0", "jar", "<distributionManagement><relocation><groupId>org.z</groupId></relocation></distributionManagement>"))
            .Add(Repo + "org/y/lib/1.0/lib-1.0.jar", MavenTestSupport.Jar(("a", "b")))
            .Add(Repo + "org/y/lib/1.0/lib-1.0-sources.jar", MavenTestSupport.Jar(("org/y/A.java", "package org.y; public class A {}")));

        using var loaded = await Load(repository, Lib, "1.0");

        Assert.Equal("org.y:lib", loaded.Resolved.Id);
        Assert.Equal("org.x:lib", loaded.RelocatedFrom);
        Assert.Contains(loaded.Notes, n => n.Contains("not followed", StringComparison.Ordinal));
        Assert.DoesNotContain(repository.Requests, r => r.Url.Contains("/org/z/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AGradleModuleRedirectIsFollowed()
    {
        var module = """{"variants":[{"name":"jvmApiElements-published","available-at":{"url":"../../lib-jvm/1.0/lib-jvm-1.0.module","group":"org.x","module":"lib-jvm","version":"1.0"}}]}""";
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0"))
            .Add(Repo + "org/x/lib/1.0/lib-1.0.module", module)
            .Add(Repo + "org/x/lib-jvm/1.0/lib-jvm-1.0-sources.jar", MavenTestSupport.Jar(("org/x/A.java", "package org.x; public class A {}")));

        using var loaded = await Load(repository, Lib, "1.0");

        Assert.Equal("org.x:lib-jvm", loaded.Resolved.Id);
        Assert.Equal(LoadedMavenPackage.FromSources, loaded.ReadFrom);
    }

    [Fact]
    public async Task ABomHasNoApiButSaysWhatItManages()
    {
        var repository = new FakeRepository().Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0", "pom",
            "<dependencyManagement><dependencies><dependency><groupId>org.x</groupId><artifactId>core</artifactId><version>1.0</version></dependency></dependencies></dependencyManagement>"));

        using var loaded = await Load(repository, Lib, "1.0");

        Assert.Equal(LoadedMavenPackage.FromNothing, loaded.ReadFrom);
        Assert.Equal(["org.x:core:1.0"], loaded.Managed.Select(MavenPomPackageException.Coordinates));
        Assert.Empty(loaded.MissingPoms);
        Assert.Null(loaded.Parent);
    }

    [Fact]
    public async Task NoSourcesJarReadsTheClassFilesAndAnAarItsClassesJar()
    {
        var classesJar = MavenTestSupport.Jar(("org/x/A.class", [0xCA, 0xFE, 0xBA, 0xBE]));
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0", "aar"))
            .Add(Repo + "org/x/lib/1.0/lib-1.0.aar", MavenTestSupport.Jar(("classes.jar", classesJar)));

        using var loaded = await Load(repository, Lib, "1.0");

        Assert.Equal(LoadedMavenPackage.FromClasses, loaded.ReadFrom);
        Assert.Equal(classesJar, File.ReadAllBytes(loaded.ClassJar!));
        Assert.Contains(loaded.Notes, n => n.Contains("no sources jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SourcesWithOnlyKotlinFallBackToClasses()
    {
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0"))
            .Add(Repo + "org/x/lib/1.0/lib-1.0.jar", MavenTestSupport.Jar(("org/x/A.class", "x")))
            .Add(Repo + "org/x/lib/1.0/lib-1.0-sources.jar", MavenTestSupport.Jar(("org/x/A.kt", "class A")));

        using var loaded = await Load(repository, Lib, "1.0");

        Assert.Equal(LoadedMavenPackage.FromClasses, loaded.ReadFrom);
        Assert.Contains(loaded.Notes, n => n.Contains("Kotlin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnArchiveOverTheLimitIsRefused()
    {
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0"))
            .Add(Repo + "org/x/lib/1.0/lib-1.0-sources.jar", new byte[5_000]);

        var ex = await Assert.ThrowsAsync<PackageDownloadException>(() => Load(repository, Lib, "1.0", maxArchiveBytes: 1_000));

        Assert.Contains("MaxArchiveBytes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLocalCacheIsPreferredOverADownload()
    {
        var sources = MavenTestSupport.Jar(("org/x/A.java", "package org.x; public class A {}"));
        var pom = MavenTestSupport.Pom("org.x", "lib", "1.0");
        WriteM2("lib-1.0.pom", System.Text.Encoding.UTF8.GetBytes(pom));
        WriteM2("lib-1.0.jar", [1]);
        WriteM2("lib-1.0-sources.jar", sources);
        var repository = new FakeRepository();

        using var loaded = await Load(repository, Lib, "1.0");

        Assert.Equal(LoadedMavenPackage.FromSources, loaded.ReadFrom);
        Assert.DoesNotContain(repository.Requests, r => r.Method == HttpMethod.Get && r.Url.EndsWith(".jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASnapshotNeverGoesToTheNetwork()
    {
        var repository = new FakeRepository();

        await Assert.ThrowsAsync<NuGetLoadException>(() => Load(repository, Lib, "1.0-SNAPSHOT"));

        Assert.Empty(repository.Requests);
    }

    [Fact]
    public async Task TheWorkFolderIsDeletedOnDispose()
    {
        var repository = new FakeRepository()
            .Add(Repo + "org/x/lib/1.0/lib-1.0.pom", MavenTestSupport.Pom("org.x", "lib", "1.0"))
            .Add(Repo + "org/x/lib/1.0/lib-1.0-sources.jar", MavenTestSupport.Jar(("org/x/A.java", "package org.x; public class A {}")));
        var loaded = await Load(repository, Lib, "1.0");
        var folder = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(loaded.Files[0].AbsolutePath))))!;

        loaded.Dispose();

        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData("""{"variants":[{"name":"a"}]}""", null)]
    [InlineData("""{"variants":[{"name":"a","available-at":{"group":"../x","module":"m","version":"1"}}]}""", null)]
    [InlineData("not json", null)]
    [InlineData("""{"variants":[{"name":"jvmRuntime","available-at":{"group":"g","module":"m-jvm","version":"2"}}]}""", "g:m-jvm")]
    public void ModuleMetadataIsReadSafely(string json, string? expected) =>
        Assert.Equal(expected, MavenPackageLoader.ReadAvailableAt(json)?.Coordinates.Id);

    private void WriteM2(string fileName, byte[] bytes)
    {
        var path = _folder.PathOf("m2/org/x/lib/1.0/" + fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        File.WriteAllText(path + ".sha1", MavenTestSupport.Sha1(bytes));
    }

    private async Task<LoadedMavenPackage> Load(FakeRepository repository, MavenCoordinates coordinates, string version, long maxArchiveBytes = 50_000_000)
    {
        var options = MavenTestSupport.Options(_folder, maxArchiveBytes: maxArchiveBytes);
        var loader = new MavenPackageLoader(MavenTestSupport.Client(options, repository), new LocalMavenCache(options), options, NullLogger<MavenPackageLoader>.Instance);
        return await loader.LoadAsync(coordinates, version, TestContext.Current.CancellationToken);
    }
}
