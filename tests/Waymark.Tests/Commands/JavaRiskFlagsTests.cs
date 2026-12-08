using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Modules.Commands.Policy;
using Waymark.Modules.Commands.Recipes;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>Each approval-card flag on and off.</summary>
public sealed class JavaRiskFlagsTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task ACleanMavenProjectNamesOnlyTheJdkAndTool()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));

        var flags = await Flags(null);

        var line = Assert.Single(flags);
        Assert.Contains("JDK 21.0.1 (Test Vendor)", line, StringComparison.Ordinal);
        Assert.Contains("the installed Maven", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "does not match")]
    [InlineData(null, "could not be checked")]
    public async Task TheWrapperJar(bool? known, string? text)
    {
        JavaFixtures.MavenSingle(_workspace);

        var flags = await Flags(known);

        if (text is null)
        {
            Assert.DoesNotContain(flags, f => f.Contains("wrapper jar", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(flags, f => f.Contains(text, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AnUnpinnedDistributionFromAnotherHostThatIsNotDownloadedYet()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        _workspace.Text(".mvn/wrapper/maven-wrapper.properties", "distributionUrl=https://mirror.example.com/apache-maven-3.9.9-bin.zip\n");
        _workspace.Write(".mvn/wrapper/maven-wrapper.jar", [1]);

        var flags = await Flags(true);

        Assert.Contains(flags, f => f.Contains("from mirror.example.com, not from the official site", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains("not pinned by a checksum", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains("first run downloads", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APinnedOfficialDistributionAlreadyDownloadedHasNoDistributionFlags()
    {
        JavaFixtures.GradleMultiProject(_workspace);
        Directory.CreateDirectory(_workspace.PathOf("home/.gradle/wrapper/dists/gradle-8.10-bin"));

        var flags = await Flags(true);

        Assert.DoesNotContain(flags, f => f.Contains("official site", StringComparison.Ordinal));
        Assert.DoesNotContain(flags, f => f.Contains("pinned", StringComparison.Ordinal));
        Assert.DoesNotContain(flags, f => f.Contains("first run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MavenExtensionsConfigAndDroppedJvmOptions()
    {
        JavaFixtures.MavenSingle(_workspace);
        _workspace.Text(".mvn/extensions.xml", "<extensions><extension><groupId>a.b</groupId><artifactId>ext</artifactId><version>1</version></extension></extensions>");
        _workspace.Text(".mvn/maven.config", "-T 4");
        _workspace.Text(".mvn/jvm.config", "-javaagent:/tmp/a.jar");

        var flags = await Flags(true);

        Assert.Contains(flags, f => f.Contains("a.b:ext:1", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains(".mvn/maven.config: -T 4", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains("Left out of .mvn/jvm.config", StringComparison.Ordinal) && f.Contains("-javaagent:/tmp/a.jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GradleBuildLogicRepositoriesScanAndJvmArgs()
    {
        JavaFixtures.GradleMultiProject(_workspace);
        _workspace.Text("buildSrc/build.gradle", "plugins { id 'groovy' }");
        _workspace.Text("gradle.properties", "org.gradle.jvmargs=-javaagent:/tmp/x.jar\n");
        _workspace.Text("lib/build.gradle", "plugins { id 'java-library' }\nrepositories { mavenLocal()\n maven { url 'http://repo.example.com'\n allowInsecureProtocol = true } }\n");
        _workspace.Text("settings.gradle", "plugins { id 'com.gradle.develocity' version '3.17' }\ninclude ':app', ':lib'\n");

        var flags = await Flags(true);

        Assert.Contains(flags, f => f.Contains("build logic kept in the workspace", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains("mavenLocal", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains("plain http", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains("Develocity", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains("Gradle applies itself", StringComparison.Ordinal));
    }

    [Fact]
    public void IsDownloadedLooksInTheWrapperCache()
    {
        var wrapper = new WrapperInfo("gradle", WrapperInfo.GradleKind, null, "p", "https://services.gradle.org/distributions/gradle-8.10-bin.zip", null, "8.10", null);

        Assert.False(JavaRiskFlags.IsDownloaded(wrapper, _workspace.Root));
        Directory.CreateDirectory(_workspace.PathOf(".gradle/wrapper/dists/gradle-8.10-bin"));
        Assert.True(JavaRiskFlags.IsDownloaded(wrapper, _workspace.Root));
    }

    private async Task<IReadOnlyList<string>> Flags(bool? known)
    {
        var info = JavaBuild.Detect(_workspace.Root, _workspace.Root, null);
        var jdk = JavaFixtures.Jdk();
        var launch = info.Wrapper is null
            ? new JavaLaunch(jdk.JavaPath, [], "x", [])
            : JavaLaunch.Build(info, jdk, ["compile"], _workspace.PathOf("home"));
        return await JavaRiskFlags.ForAsync(info, launch, jdk, new JavaFixtures.FakeChecksums(known), _workspace.PathOf("home"), CancellationToken.None);
    }
}

/// <summary>The published wrapper checksum: fetched once, cached, compared; a missing or unreachable one gives no answer.</summary>
public sealed class WrapperChecksumsTests : IDisposable
{
    private const string Sha256 = "5b9c5eb3f9fc2c94abaea57d90bd78747ca117ddbbf96c859d3741181a12bf2a";
    private const string Sha1 = "0123456789abcdef0123456789abcdef01234567";
    private readonly TempWorkspace _cache = new();

    public void Dispose() => _cache.Dispose();

    [Fact]
    public async Task AKnownGradleWrapperJar()
    {
        var handler = new Handler(HttpStatusCode.OK, Sha256 + "\n");
        using var checksums = new WrapperChecksums(handler, _cache.Root, NullLogger.Instance);

        Assert.True(await checksums.IsKnownAsync(Gradle("8.10"), Sha256.ToUpperInvariant(), Sha1, CancellationToken.None));
        Assert.Equal("https://services.gradle.org/distributions/gradle-8.10-wrapper.jar.sha256", handler.Requests.Single());
    }

    [Fact]
    public async Task AnUnknownJarAndTheAnswerIsCached()
    {
        var handler = new Handler(HttpStatusCode.OK, Sha256);
        using var checksums = new WrapperChecksums(handler, _cache.Root, NullLogger.Instance);

        Assert.False(await checksums.IsKnownAsync(Gradle("8.10"), new string('0', 64), Sha1, CancellationToken.None));
        Assert.False(await checksums.IsKnownAsync(Gradle("8.10"), new string('0', 64), Sha1, CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TheMavenWrapperIsComparedWithCentralsSha1()
    {
        var handler = new Handler(HttpStatusCode.OK, Sha1 + "  maven-wrapper-3.3.2.jar");
        using var checksums = new WrapperChecksums(handler, _cache.Root, NullLogger.Instance);
        var wrapper = new WrapperInfo("maven", WrapperInfo.MavenJarKind, "jar", "p", null, null, "3.9.9", "3.3.2");

        Assert.True(await checksums.IsKnownAsync(wrapper, Sha256, Sha1, CancellationToken.None));
        Assert.Equal("https://repo.maven.apache.org/maven2/org/apache/maven/wrapper/maven-wrapper/3.3.2/maven-wrapper-3.3.2.jar.sha1", handler.Requests.Single());
    }

    [Fact]
    public async Task NoPublishedChecksumOrNoNetworkGivesNoAnswer()
    {
        using var missing = new WrapperChecksums(new Handler(HttpStatusCode.NotFound, string.Empty), _cache.PathOf("a"), NullLogger.Instance);
        using var down = new WrapperChecksums(new Handler(null, string.Empty), _cache.PathOf("b"), NullLogger.Instance);

        Assert.Null(await missing.IsKnownAsync(Gradle("8.10"), Sha256, Sha1, CancellationToken.None));
        Assert.Null(await down.IsKnownAsync(Gradle("8.10"), Sha256, Sha1, CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("../../etc")]
    public async Task NoOrUnsafeVersionGivesNoAnswerWithoutARequest(string? version)
    {
        var handler = new Handler(HttpStatusCode.OK, Sha256);
        using var checksums = new WrapperChecksums(handler, _cache.Root, NullLogger.Instance);

        Assert.Null(await checksums.IsKnownAsync(Gradle(version), Sha256, Sha1, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void HashJarGivesBothDigests()
    {
        _cache.Write("w.jar", [1, 2, 3]);

        var hashes = WrapperChecksums.HashJar(_cache.PathOf("w.jar"));

        Assert.Equal("039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81", hashes!.Value.Sha256);
        Assert.Equal(40, hashes.Value.Sha1.Length);
        Assert.Null(WrapperChecksums.HashJar(_cache.PathOf("missing.jar")));
    }

    private static WrapperInfo Gradle(string? version) => new("gradle", WrapperInfo.GradleKind, "jar", "p", null, null, version, null);

    private sealed class Handler(HttpStatusCode? status, string body) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return status is null
                ? throw new HttpRequestException("offline")
                : Task.FromResult(new HttpResponseMessage(status.Value) { Content = new StringContent(body) });
        }
    }
}
