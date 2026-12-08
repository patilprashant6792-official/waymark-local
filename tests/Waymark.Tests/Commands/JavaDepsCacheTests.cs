using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Modules.Commands.Execution;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>The versions of an approved java_deps run: both tree formats, nothing kept from a failed run, unused once a build file changes.</summary>
public sealed class JavaDepsCacheTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void TheMavenTree()
    {
        const string output = """
            [INFO] com.example:app:jar:1.0
            [INFO] +- org.springframework.boot:spring-boot-starter-web:jar:3.3.0:compile
            [INFO] |  \- org.springframework:spring-web:jar:6.1.8:compile
            [INFO] \- org.junit.jupiter:junit-jupiter:jar:5.10.2:test
            [INFO]    \- io.netty:netty-transport-native-epoll:jar:linux-x86_64:4.1.110.Final:runtime
            """;

        var versions = JavaDepsCache.ParseMavenTree(output);

        Assert.Equal(4, versions.Count);
        Assert.Equal("6.1.8", versions["org.springframework:spring-web"]);
        Assert.Equal("4.1.110.Final", versions["io.netty:netty-transport-native-epoll"]);
        Assert.False(versions.ContainsKey("com.example:app"));
    }

    [Fact]
    public void TheGradleTreeUsesTheResolvedSideAndSkipsConstraints()
    {
        const string output = """
            runtimeClasspath - Runtime classpath of source set 'main'.
            +--- org.springframework.boot:spring-boot-starter-web -> 3.3.0
            |    +--- org.springframework:spring-web:6.1.6 -> 6.1.8
            |    \--- org.springframework:spring-core:6.1.8 (*)
            +--- com.fasterxml.jackson:jackson-bom:2.17.1 (c)
            +--- project :lib
            \--- org.slf4j:slf4j-api:2.0.13 (n)
            """;

        var versions = JavaDepsCache.ParseGradleTree(output);

        Assert.Equal("3.3.0", versions["org.springframework.boot:spring-boot-starter-web"]);
        Assert.Equal("6.1.8", versions["org.springframework:spring-web"]);
        Assert.Equal("6.1.8", versions["org.springframework:spring-core"]);
        Assert.False(versions.ContainsKey("com.fasterxml.jackson:jackson-bom"));
        Assert.False(versions.ContainsKey("org.slf4j:slf4j-api"));
        Assert.Equal(3, versions.Count);
    }

    [Fact]
    public async Task AStoredResultIsUsedUntilABuildFileChanges()
    {
        _workspace.Text("pom.xml", "<project/>");
        var cache = NewCache();
        await cache.StoreAsync(_workspace.Root, "maven", 0, "[INFO] +- a.b:c:jar:1.2:compile", CancellationToken.None);

        Assert.Equal("1.2", cache.TryGet(_workspace.Root)!["a.b:c"]);
        Assert.Equal("1.2", NewCache().TryGet(_workspace.Root)!["a.b:c"]);

        _workspace.Text("pom.xml", "<project><!-- changed --></project>");
        Assert.Null(cache.TryGet(_workspace.Root));
    }

    [Fact]
    public async Task AChangeInOutputOrTheGradleCacheDoesNotMakeItStale()
    {
        _workspace.Text("pom.xml", "<project/>");
        var cache = NewCache();
        await cache.StoreAsync(_workspace.Root, "maven", 0, "[INFO] +- a.b:c:jar:1.2:compile", CancellationToken.None);

        _workspace.Text("target/classes/pom.xml", "<project/>");
        _workspace.Text(".gradle/x/build.gradle", "x");

        Assert.NotNull(cache.TryGet(_workspace.Root));
    }

    [Theory]
    [InlineData(1, "[INFO] +- a.b:c:jar:1.2:compile")]
    [InlineData(0, "BUILD SUCCESS")]
    [InlineData(0, "")]
    public async Task AFailedRunOrAnEmptyTreeKeepsNothing(int exitCode, string output)
    {
        _workspace.Text("pom.xml", "<project/>");
        var cache = NewCache();

        await cache.StoreAsync(_workspace.Root, "maven", exitCode, output, CancellationToken.None);

        Assert.Null(cache.TryGet(_workspace.Root));
    }

    [Fact]
    public void NothingStoredIsNull() => Assert.Null(NewCache().TryGet(_workspace.Root));

    private JavaDepsCache NewCache() => new(_workspace.PathOf(".cache"), NullLogger<JavaDepsCache>.Instance);
}
