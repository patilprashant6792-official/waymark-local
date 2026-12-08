using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Waymark.Modules.NuGet.Maven;
using Waymark.Tests.Support;

namespace Waymark.Tests.MavenPackages;

/// <summary>The repository client against a fake repository: metadata, repository order, checksums, limits, trust, redirects and retries.</summary>
public sealed class MavenRepositoryClientTests : IDisposable
{
    private const string Second = "https://mirror.example.org/m2/";
    private static readonly MavenCoordinates Lib = new("org.x", "lib");
    private readonly TempDirectory _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task MetadataVersionsAreRead()
    {
        var repository = new FakeRepository().Add(
            MavenTestSupport.Repository + "org/x/lib/maven-metadata.xml",
            "<metadata><versioning><latest>2.0</latest><versions><version>1.0</version><version>2.0-rc1</version><version>2.0</version></versions></versioning></metadata>");
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder), repository);

        var versions = await client.GetVersionsAsync(Lib, TestContext.Current.CancellationToken);

        Assert.Equal(["1.0", "2.0-rc1", "2.0"], versions!);
    }

    [Fact]
    public async Task A404MovesToTheNextRepository()
    {
        var repository = new FakeRepository().Add(Second + "org/x/lib/1.0/lib-1.0.pom", "<project/>");
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder, secondRepository: Second), repository);

        var text = await client.GetTextAsync(Lib, "1.0", "lib-1.0.pom", 100_000, TestContext.Current.CancellationToken);

        Assert.Equal("<project/>", text);
        Assert.Equal(MavenTestSupport.Repository + "org/x/lib/1.0/lib-1.0.pom", repository.Requests[0].Url);
    }

    [Fact]
    public async Task NothingAnywhereIsNull()
    {
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder), new FakeRepository());

        Assert.Null(await client.GetVersionsAsync(Lib, TestContext.Current.CancellationToken));
        Assert.Null(await client.GetTextAsync(Lib, "1.0", "lib-1.0.pom", 1_000, TestContext.Current.CancellationToken));
        Assert.Null(await client.DownloadAsync(Lib, "1.0", "lib-1.0.jar", _folder.PathOf("a.jar"), TestContext.Current.CancellationToken));
        Assert.False(await client.ExistsAsync(Lib, "1.0", "lib-1.0.jar", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheStrongestChecksumIsUsed()
    {
        var jar = MavenTestSupport.Jar(("a.txt", "hello"));
        var url = MavenTestSupport.Repository + "org/x/lib/1.0/lib-1.0.jar";
        var repository = new FakeRepository()
            .Add(url, jar)
            .Add(url + ".sha512", Convert.ToHexStringLower(SHA512.HashData(jar)), withSha1: false)
            .Add(url + ".sha256", "0000", withSha1: false);
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder), repository);

        var download = await client.DownloadAsync(Lib, "1.0", "lib-1.0.jar", _folder.PathOf("lib.jar"), TestContext.Current.CancellationToken);

        Assert.Equal("sha512", download!.VerifiedBy);
        Assert.Equal(jar.Length, download.Bytes);
        Assert.True(File.Exists(_folder.PathOf("lib.jar")));
        Assert.DoesNotContain(repository.Requests, r => r.Url.EndsWith(".sha256", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMismatchDeletesTheFileAndThrows()
    {
        var url = MavenTestSupport.Repository + "org/x/lib/1.0/lib-1.0.jar";
        var repository = new FakeRepository().Add(url, [1, 2, 3], withSha1: false).Add(url + ".sha1", new string('a', 40), withSha1: false);
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder), repository);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(Lib, "1.0", "lib-1.0.jar", _folder.PathOf("bad.jar"), TestContext.Current.CancellationToken));

        Assert.False(File.Exists(_folder.PathOf("bad.jar")));
    }

    [Fact]
    public async Task NoPublishedChecksumIsAcceptedAndSaid()
    {
        var url = MavenTestSupport.Repository + "org/x/lib/1.0/lib-1.0.jar";
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder), new FakeRepository().Add(url, [1, 2, 3], withSha1: false));

        var download = await client.DownloadAsync(Lib, "1.0", "lib-1.0.jar", _folder.PathOf("x.jar"), TestContext.Current.CancellationToken);

        Assert.Equal("none", download!.VerifiedBy);
    }

    [Fact]
    public async Task TheSizeLimitHoldsWhileStreaming()
    {
        var url = MavenTestSupport.Repository + "org/x/lib/1.0/lib-1.0.jar";
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder, maxArchiveBytes: 100), new FakeRepository().Add(url, new byte[500]));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(Lib, "1.0", "lib-1.0.jar", _folder.PathOf("big.jar"), TestContext.Current.CancellationToken));

        Assert.False(File.Exists(_folder.PathOf("big.jar")));
    }

    [Fact]
    public void AnUntrustedHostIsRefused()
    {
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder), new FakeRepository());

        Assert.Throws<InvalidDataException>(() => client.EnsureTrusted(new Uri("https://evil.example.com/x.jar")));
        Assert.Throws<InvalidDataException>(() => client.EnsureTrusted(new Uri("http://repo.example.org/maven2/x.jar")));
        client.EnsureTrusted(new Uri(MavenTestSupport.Repository + "x.jar"));
    }

    [Fact]
    public async Task ARedirectIsNotFollowed()
    {
        var url = MavenTestSupport.Repository + "org/x/lib/1.0/lib-1.0.pom";
        var repository = new FakeRepository().Status(url, HttpStatusCode.Found);
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder), repository);

        Assert.Null(await client.GetTextAsync(Lib, "1.0", "lib-1.0.pom", 1_000, TestContext.Current.CancellationToken));
        Assert.Single(repository.Requests);
    }

    [Fact]
    public async Task A503IsRetriedAndA404IsNot()
    {
        var url = MavenTestSupport.Repository + "org/x/lib/1.0/lib-1.0.pom";
        var repository = new FakeRepository().Add(url, "<project/>").FailFirst(url, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable);
        using var client = MavenTestSupport.Client(MavenTestSupport.Options(_folder), repository);

        Assert.Equal("<project/>", await client.GetTextAsync(Lib, "1.0", "lib-1.0.pom", 1_000, TestContext.Current.CancellationToken));
        Assert.Equal(3, repository.Requests.Count(r => r.Url == url));

        await client.GetTextAsync(Lib, "2.0", "lib-2.0.pom", 1_000, TestContext.Current.CancellationToken);
        Assert.Single(repository.Requests, r => r.Url.EndsWith("lib-2.0.pom", StringComparison.Ordinal));
    }

    [Fact]
    public void HostileMetadataIsRefused() =>
        Assert.Throws<InvalidDataException>(() => MavenRepositoryClient.ParseVersions(Encoding.UTF8.GetBytes("<!DOCTYPE x [<!ENTITY e \"e\">]><metadata>&e;</metadata>")));
}

/// <summary>The caches on this computer: ~/.m2 with and without a sidecar, the Gradle cache's hash folders, snapshots.</summary>
public sealed class LocalMavenCacheTests : IDisposable
{
    private static readonly MavenCoordinates Lib = new("org.x", "lib");
    private readonly TempDirectory _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void AnM2FileWithAMatchingSidecarIsVerified()
    {
        var path = Write("m2/org/x/lib/1.0/lib-1.0.jar", [1, 2, 3], sha1: MavenTestSupport.Sha1([1, 2, 3]));

        Assert.Equal(path, Find("1.0", "lib-1.0.jar", out var verified));
        Assert.True(verified);
    }

    [Fact]
    public void AWrongSidecarIsNotUsed()
    {
        Write("m2/org/x/lib/1.0/lib-1.0.jar", [1, 2, 3], sha1: new string('0', 40));

        Assert.Null(Find("1.0", "lib-1.0.jar", out _));
    }

    [Fact]
    public void NoSidecarIsFoundButNotVerified()
    {
        var path = Write("m2/org/x/lib/1.0-SNAPSHOT/lib-1.0-SNAPSHOT.jar", [9], sha1: null);

        Assert.Equal(path, Find("1.0-SNAPSHOT", "lib-1.0-SNAPSHOT.jar", out var verified));
        Assert.False(verified);
    }

    [Fact]
    public void TheGradleCacheFolderMustBeTheFilesSha1()
    {
        byte[] bytes = [4, 5, 6];
        var good = Write($"gradle-cache/org.x/lib/2.0/{MavenTestSupport.Sha1(bytes).TrimStart('0')}/lib-2.0.jar", bytes, sha1: null);
        Write("gradle-cache/org.x/lib/3.0/deadbeef/lib-3.0.jar", bytes, sha1: null);

        Assert.Equal(good, Find("2.0", "lib-2.0.jar", out var verified));
        Assert.True(verified);
        Assert.Null(Find("3.0", "lib-3.0.jar", out _));
    }

    [Fact]
    public void LocalCachesCanBeSwitchedOff()
    {
        Write("m2/org/x/lib/1.0/lib-1.0.jar", [1, 2, 3], sha1: MavenTestSupport.Sha1([1, 2, 3]));

        Assert.Null(new LocalMavenCache(MavenTestSupport.Options(_folder, useLocalCaches: false)).Find(Lib, "1.0", "lib-1.0.jar", out _));
    }

    private string? Find(string version, string fileName, out bool verified) =>
        new LocalMavenCache(MavenTestSupport.Options(_folder)).Find(Lib, version, fileName, out verified);

    private string Write(string relative, byte[] bytes, string? sha1)
    {
        var path = _folder.PathOf(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        if (sha1 is not null)
        {
            File.WriteAllText(path + ".sha1", sha1 + "  lib.jar");
        }

        return path;
    }
}

/// <summary>Jars read safely: hostile names, limits, versioned entries, only .java written, nested jars left closed except an aar's classes.jar.</summary>
public sealed class JarReaderTests : IDisposable
{
    private readonly TempDirectory _folder = new();

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData("../evil.java")]
    [InlineData("/abs/evil.java")]
    [InlineData("C:/evil.java")]
    [InlineData("a/b:c.java")]
    [InlineData("a/./b.java")]
    public void HostileNamesAreRefused(string name) => Assert.Null(JarReader.SafeName(name));

    [Fact]
    public void OnlyJavaSourcesAreWrittenAndVersionedEntriesSkipped()
    {
        var jar = WriteJar("s.jar",
            ("org/x/A.java", "package org.x; public class A {}"),
            ("org/x/B.kt", "class B"),
            ("META-INF/versions/11/org/x/A.java", "package org.x; public class A11 {}"),
            ("module-info.java", "module org.x { exports org.x; }"),
            ("org/x/readme.txt", "text"),
            ("../escape.java", "x"));

        var contents = JarReader.ExtractSources(jar, _folder.PathOf("out"), MavenTestSupport.Options(_folder), CancellationToken.None);

        Assert.Equal(["module-info.java", "org/x/A.java"], contents.Files.Order(StringComparer.Ordinal));
        Assert.True(contents.HasKotlinOrScala);
        Assert.True(contents.HasModuleInfo);
        Assert.False(File.Exists(_folder.PathOf("escape.java")));
    }

    [Fact]
    public void TooManyEntriesIsRefused()
    {
        var jar = WriteJar("many.jar", Enumerable.Range(0, 20).Select(i => ($"A{i}.java", "x")).ToArray());

        Assert.Throws<InvalidDataException>(() => JarReader.ExtractSources(jar, _folder.PathOf("out"), MavenTestSupport.Options(_folder, maxFiles: 10), CancellationToken.None));
    }

    [Fact]
    public void AFileOverTheLimitIsSkipped()
    {
        var jar = WriteJar("big.jar", ("Big.java", new string('x', 5_000)), ("Small.java", "x"));

        var contents = JarReader.ExtractSources(jar, _folder.PathOf("out"), MavenTestSupport.Options(_folder, maxFileBytes: 1_000), CancellationToken.None);

        Assert.Equal(["Small.java"], contents.Files);
    }

    [Fact]
    public void ARatioBombIsRefused()
    {
        var jar = WriteJar("bomb.jar", ("Bomb.java", new string('a', 3_000_000)));

        Assert.Throws<InvalidDataException>(() => JarReader.ExtractSources(jar, _folder.PathOf("out"), MavenTestSupport.Options(_folder, maxFileBytes: 10_000_000), CancellationToken.None));
    }

    [Fact]
    public void ClassesAreReadAndANestedJarIsNotOpened()
    {
        var inner = MavenTestSupport.Jar(("org/x/Inner.class", [0xCA, 0xFE]));
        var jar = _folder.PathOf("c.jar");
        File.WriteAllBytes(jar, MavenTestSupport.Jar(
            ("org/x/A.class", [0xCA, 0xFE, 0xBA, 0xBE]),
            ("META-INF/versions/17/org/x/A.class", [1]),
            ("lib/nested.jar", inner)));

        var classes = JarReader.ReadClasses(jar, MavenTestSupport.Options(_folder), CancellationToken.None).ToList();

        Assert.Equal(["org/x/A.class"], classes.Select(c => c.Name));
    }

    [Fact]
    public void TheClassesJarOfAnAarIsExtracted()
    {
        var classesJar = MavenTestSupport.Jar(("org/x/A.class", [0xCA, 0xFE, 0xBA, 0xBE]));
        var aar = _folder.PathOf("lib.aar");
        File.WriteAllBytes(aar, MavenTestSupport.Jar(("AndroidManifest.xml", Encoding.UTF8.GetBytes("<manifest/>")), ("classes.jar", classesJar)));

        var extracted = JarReader.ExtractInner(aar, "classes.jar", _folder.PathOf("inner"), MavenTestSupport.Options(_folder))!;

        Assert.Equal(classesJar, File.ReadAllBytes(extracted));
        Assert.Null(JarReader.ExtractInner(aar, "missing.jar", _folder.PathOf("inner"), MavenTestSupport.Options(_folder)));
    }

    private string WriteJar(string name, params (string Name, string Text)[] entries)
    {
        var path = _folder.PathOf(name);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (entryName, text) in entries)
            {
                var entry = archive.CreateEntry(entryName, CompressionLevel.SmallestSize);
                using var stream = entry.Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }

        return path;
    }
}
