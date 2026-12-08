using Waymark.Core.Security;
using Waymark.Core.Text;
using Waymark.Modules.Code.Skeleton;
using Waymark.Tests.Support;
using static Waymark.Tests.Text.MavenResolverTests;

namespace Waymark.Tests.Code;

public sealed class JavaProjectSummarizerTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakePoms _poms = new();

    public void Dispose() => _temp.Dispose();

    private Task<string> RenderAsync(bool overview = false) =>
        new JavaProjectSummarizer(new FileAccessPolicy(), SkeletonOptions.FromConfiguration(new TestConfiguration()), _poms, new NullJavaDepsCache())
            .RenderAsync(_temp.Root, _temp.Root, string.Empty, "lab", WorkspaceAccessRules.Empty, overview, 100_000, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AMavenProjectWithABomShowsTaggedVersions()
    {
        _poms.Poms["org.springframework.boot:spring-boot-dependencies:3.4.1"] = Pom("org.springframework.boot", "spring-boot-dependencies", "3.4.1", Managed(Dep("org.springframework", "spring-core", "6.2.1")));
        _temp.Write("pom.xml", Pom("acme", "shop", "1.0",
            Props(("maven.compiler.release", "21"))
            + Managed(Dep("org.springframework.boot", "spring-boot-dependencies", "3.4.1", "import", "pom"))
            + Deps(Dep("org.springframework", "spring-core"), Dep("org.lib", "x", "2.0"), Dep("org.lib", "ranged", "[1,2)"))));

        var text = await RenderAsync();

        Assert.Contains("## Java Dependencies: pom.xml", text, StringComparison.Ordinal);
        Assert.Contains("**Coordinates:** acme:shop:1.0 (jar)", text, StringComparison.Ordinal);
        Assert.Contains("**Java release:** 21", text, StringComparison.Ordinal);
        Assert.Contains("**Framework:** Spring Boot 3.4.1", text, StringComparison.Ordinal);
        Assert.Contains("org.springframework:spring-core `6.2.1` (BOM spring-boot-dependencies 3.4.1)", text, StringComparison.Ordinal);
        Assert.Contains("org.lib:x `2.0` (pom)", text, StringComparison.Ordinal);
        Assert.Contains("org.lib:ranged `?` (unresolved: range)", text, StringComparison.Ordinal);
        Assert.Contains("maven (installed, no wrapper)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGradleProjectWithACatalogAndALockShowsTheirTags()
    {
        _temp.Write("settings.gradle", "rootProject.name = 'shop'\ninclude 'core'\n");
        _temp.Write("build.gradle", "dependencies {\n  implementation libs.guava\n  implementation 'org.lib:x:1.0'\n  implementation project(':core')\n}\n");
        _temp.Write("gradle/libs.versions.toml", "[libraries]\nguava = \"com.google.guava:guava:33.4.0-jre\"\n");
        _temp.Write("gradle.lockfile", "org.lib:x:1.2=runtimeClasspath\n");

        var text = await RenderAsync();

        Assert.Contains("com.google.guava:guava `33.4.0-jre` (catalog)", text, StringComparison.Ordinal);
        Assert.Contains("org.lib:x `1.2` (lock)", text, StringComparison.Ordinal);
        Assert.Contains("module :core (read it with the code tools)", text, StringComparison.Ordinal);
        Assert.Contains("**Modules (1):** :core", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManyProjectsAreSummarisedOnePerLine()
    {
        // One more than SkeletonOptions.DefaultMaxProjectsInline, so the overview switches to one line per project.
        var count = SkeletonOptions.DefaultMaxProjectsInline + 1;
        for (var i = 0; i < count; i++)
        {
            _temp.Write($"m{i}/pom.xml", Pom("acme", $"m{i}", "1", Deps(Dep("org.lib", "x", "1"))));
        }

        var text = await RenderAsync(overview: true);

        Assert.Contains($"## Java Dependencies: {count} projects in the workspace", text, StringComparison.Ordinal);
        Assert.Contains("• `m0/pom.xml` - maven (installed, no wrapper), Java ?, 1 dependencies (0 unresolved)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAntBuildIsListedWithoutPins()
    {
        _temp.Write("build.xml", "<project/>");

        Assert.Contains("An Ant build", await RenderAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoJavaProjectGivesNothing() => Assert.Equal(string.Empty, await RenderAsync());

    [Theory]
    [InlineData("parent", "acme-parent 2", "(parent acme-parent 2)")]
    [InlineData("java_deps", null, "(java_deps)")]
    [InlineData("lock", null, "(lock)")]
    [InlineData("property", null, "(property)")]
    [InlineData("literal", null, "(literal)")]
    public void EachSourceHasItsTag(string source, string? detail, string expected) =>
        Assert.EndsWith(expected, JavaProjectSummarizer.Describe(new JavaDependency("g", "a", "1", "compile", source, detail, null)), StringComparison.Ordinal);
}
