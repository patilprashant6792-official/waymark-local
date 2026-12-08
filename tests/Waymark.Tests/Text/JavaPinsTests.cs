using Waymark.Core.Text;
using Waymark.Tests.Support;
using static Waymark.Tests.Text.MavenResolverTests;

namespace Waymark.Tests.Text;

public sealed class JavaBuildFilesTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("pom.xml", true)]
    [InlineData("app/build.gradle.kts", true)]
    [InlineData("gradle/libs.versions.toml", true)]
    [InlineData("gradle/wrapper/gradle-wrapper.jar", true)]
    [InlineData(".mvn/extensions.xml", true)]
    [InlineData(".mvn/jvm.config", true)]
    [InlineData("gradle/conventions.gradle", true)]
    [InlineData("buildSrc/src/main/kotlin/Conventions.kt", true)]
    [InlineData("build-logic/x/Y.java", true)]
    [InlineData("mvnw.cmd", true)]
    [InlineData("lombok.config", true)]
    [InlineData("src/main/java/A.java", false)]
    [InlineData("README.md", false)]
    [InlineData("", false)]
    public void BuildFilesAreRecognised(string path, bool expected) => Assert.Equal(expected, JavaBuildFiles.IsBuildFile(path));

    [Fact]
    public void MarkersRankPomFirstAndAntLast()
    {
        Assert.Equal(0, JavaBuildFiles.MarkerRank("pom.xml"));
        Assert.True(JavaBuildFiles.MarkerRank("settings.gradle.kts") < JavaBuildFiles.MarkerRank("build.gradle"));
        Assert.Equal(5, JavaBuildFiles.MarkerRank("BUILD.XML"));
        Assert.Equal(int.MaxValue, JavaBuildFiles.MarkerRank("package.json"));
    }

    [Fact]
    public void TheToolFollowsTheFilesOfTheFolder()
    {
        _temp.Write("maven/pom.xml", "<project/>");
        _temp.Write("gradle/build.gradle", string.Empty);
        _temp.Write("both/pom.xml", "<project/>");
        _temp.Write("both/build.gradle", string.Empty);
        _temp.Write("both-settings/pom.xml", "<project/>");
        _temp.Write("both-settings/build.gradle", string.Empty);
        _temp.Write("both-settings/settings.gradle", string.Empty);
        _temp.Write("ant/build.xml", "<project/>");
        Directory.CreateDirectory(_temp.PathOf("none"));

        Assert.Equal("maven", JavaBuildFiles.ToolOf(_temp.PathOf("maven")));
        Assert.Equal("gradle", JavaBuildFiles.ToolOf(_temp.PathOf("gradle")));
        Assert.Equal("maven", JavaBuildFiles.ToolOf(_temp.PathOf("both")));
        Assert.Equal("gradle", JavaBuildFiles.ToolOf(_temp.PathOf("both-settings")));
        Assert.Equal("ant", JavaBuildFiles.ToolOf(_temp.PathOf("ant")));
        Assert.Null(JavaBuildFiles.ToolOf(_temp.PathOf("none")));
    }
}

public sealed class JavaPinsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakePoms _poms = new();

    public void Dispose() => _temp.Dispose();

    private sealed class FixedCache(Dictionary<string, string>? values) : IJavaDepsCache
    {
        public IReadOnlyDictionary<string, string>? TryGet(string buildRoot) => values;
    }

    private JavaProjectPins Read(string folder, IJavaDepsCache? cache = null) =>
        JavaPins.Read(_temp.Root, _temp.PathOf(folder), _poms, cache ?? new NullJavaDepsCache(), CancellationToken.None)
        ?? throw new InvalidOperationException("No pins.");

    private void MavenReactor()
    {
        _temp.Write("pom.xml", Pom("acme", "root", "1", "<packaging>pom</packaging><modules><module>core</module><module>app</module></modules>"));
        _temp.Write("core/pom.xml", Pom(null, "core", null, parent: Parent("acme", "root", "1")));
        _temp.Write("app/pom.xml", Pom(null, "app", null, Deps(Dep("acme", "core", "1"), Dep("org.lib", "x", "1.0")), Parent("acme", "root", "1")));
        _temp.Write(".mvn/wrapper/maven-wrapper.properties", "distributionUrl=https://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.9/apache-maven-3.9.9-bin.zip\n");
    }

    private void GradleBuild()
    {
        _temp.Write("settings.gradle", "rootProject.name = 'shop'\ninclude 'app', 'core'\n");
        _temp.Write("gradle/libs.versions.toml", "[libraries]\nguava = \"com.google.guava:guava:33.4.0-jre\"\n");
        _temp.Write("gradle/wrapper/gradle-wrapper.properties", "distributionUrl=https\\://services.gradle.org/distributions/gradle-8.10.2-bin.zip\n");
        _temp.Write("app/build.gradle", "plugins { id 'java' }\njava { toolchain { languageVersion = JavaLanguageVersion.of(21) } }\ndependencies {\n  implementation 'org.lib:x:1.0'\n  implementation libs.guava\n  implementation project(':core')\n  implementation 'org.lib:loose'\n}\n");
        _temp.Write("app/gradle.lockfile", "org.lib:x:1.1=runtimeClasspath\norg.lib:transitive:4=runtimeClasspath\n");
    }

    [Fact]
    public void AMavenModuleIsReadWithItsBuildRootAndToolVersion()
    {
        MavenReactor();

        var pins = Read("app");

        Assert.Equal("maven", pins.Tool);
        Assert.Equal("app/pom.xml", pins.BuildFile);
        Assert.Equal(Path.GetFullPath(_temp.Root), pins.BuildRoot);
        Assert.Equal("3.9.9", pins.ToolVersion);
        Assert.Equal("module", Assert.Single(pins.Dependencies, d => d.Artifact == "core").Source);
        Assert.Equal(("1.0", "pom"), (pins.All["org.lib:x"].Version, pins.All["org.lib:x"].Source));
    }

    [Fact]
    public void AGradleProjectReadsTheCatalogTheLockAndModules()
    {
        GradleBuild();

        var pins = Read("app");

        Assert.Equal("gradle", pins.Tool);
        Assert.Equal("8.10.2", pins.ToolVersion);
        Assert.Equal("21", pins.JavaRelease);
        Assert.Equal([":app", ":core"], pins.Modules);
        Assert.Equal(("1.1", "lock"), (pins.All["org.lib:x"].Version, pins.All["org.lib:x"].Source));
        Assert.Equal(("33.4.0-jre", "catalog"), (pins.All["com.google.guava:guava"].Version, pins.All["com.google.guava:guava"].Source));
        Assert.Equal("lock", pins.All["org.lib:transitive"].Source);
        Assert.Equal("module", Assert.Single(pins.Dependencies, d => d.ModulePath == ":core").Source);
        Assert.Equal("unresolved", pins.All["org.lib:loose"].Source);
        Assert.Equal("locked", pins.LockState);
    }

    [Fact]
    public void ACachedJavaDepsResultBeatsTheLock()
    {
        GradleBuild();

        var pins = Read("app", new FixedCache(new Dictionary<string, string> { ["org.lib:x"] = "9.9" }));

        Assert.Equal(("9.9", "java_deps"), (pins.All["org.lib:x"].Version, pins.All["org.lib:x"].Source));
    }

    [Fact]
    public void FindAcceptsCoordinatesOrAUniqueBareArtifact()
    {
        GradleBuild();
        var pins = Read("app");

        Assert.Equal(("org.lib:x", "1.1"), JavaPins.Find(pins, "org.lib:x"));
        Assert.Equal(("com.google.guava:guava", "33.4.0-jre"), JavaPins.Find(pins, "guava"));
        Assert.Contains("not a dependency", Assert.Throws<ArgumentException>(() => JavaPins.Find(pins, "org.none:none")).Message, StringComparison.Ordinal);
        Assert.Contains("java_deps", Assert.Throws<ArgumentException>(() => JavaPins.Find(pins, "org.lib:loose")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABareArtifactWithSeveralGroupsIsAmbiguous()
    {
        _temp.Write("pom.xml", Pom("acme", "app", "1", Deps(Dep("org.a", "common", "1"), Dep("org.b", "common", "2"))));

        var error = Assert.Throws<ArgumentException>(() => JavaPins.Find(Read("."), "common"));

        Assert.Contains("org.a:common", error.Message, StringComparison.Ordinal);
        Assert.Contains("org.b:common", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AModuleDependencyIsNotAPackage()
    {
        MavenReactor();

        Assert.Contains("code tools", Assert.Throws<ArgumentException>(() => JavaPins.Find(Read("app"), "acme:core")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBuildRootOfANestedModuleIsTheTopPom()
    {
        _temp.Write("pom.xml", Pom("acme", "root", "1", "<modules><module>services</module></modules>"));
        _temp.Write("services/pom.xml", Pom("acme", "services", "1", "<modules><module>orders</module></modules>"));
        _temp.Write("services/orders/pom.xml", Pom("acme", "orders", "1"));
        _temp.Write("loose/pom.xml", Pom("acme", "loose", "1"));

        Assert.Equal(Path.GetFullPath(_temp.Root), JavaPins.FindBuildRoot(_temp.Root, _temp.PathOf("services/orders"), "maven"));
        Assert.Equal(_temp.PathOf("loose"), JavaPins.FindBuildRoot(_temp.Root, _temp.PathOf("loose"), "maven"));
    }

    [Fact]
    public void ToolVersionIsNullWithoutAWrapper()
    {
        Assert.Null(JavaPins.ToolVersion(_temp.Root, "gradle"));
        Assert.Null(JavaPins.ToolVersion(_temp.Root, "maven"));
    }

    [Fact]
    public void AFolderWithoutABuildFileHasNoPins() =>
        Assert.Null(JavaPins.Read(_temp.Root, _temp.Root, _poms, new NullJavaDepsCache(), CancellationToken.None));

    private void SpringBootLike()
    {
        _poms.Poms["org.springframework.boot:spring-boot-dependencies:4.2.0"] = Pom("org.springframework.boot", "spring-boot-dependencies", "4.2.0",
            "<packaging>pom</packaging>" + Props(("spring-framework.version", "7.1.0"), ("spring-data.version", "4.2.0"))
            + Managed(
                Dep("org.springframework", "spring-web", "${spring-framework.version}"),
                Dep("org.springframework", "spring-webmvc", "${spring-framework.version}"),
                Dep("org.springframework.data", "spring-data-jpa", "${spring-data.version}"),
                Dep("org.springframework", "spring-test", "${spring-framework.version}"),
                Dep("org.springframework", "spring-web", "${spring-framework.version}", type: "test-jar"),
                Dep("org.loose", "floating", "${missing.version}")));
        _poms.Poms["org.springframework.boot:spring-boot-starter-parent:4.2.0"] = Pom("org.springframework.boot", "spring-boot-starter-parent", "4.2.0",
            "<packaging>pom</packaging>", Parent("org.springframework.boot", "spring-boot-dependencies", "4.2.0"));
        _temp.Write("pom.xml", Pom("com.example", "lendr", "1.0",
            Deps(Dep("org.springframework.boot", "spring-boot-starter-web")),
            Parent("org.springframework.boot", "spring-boot-starter-parent", "4.2.0", string.Empty)));
    }

    [Theory]
    [InlineData("org.springframework:spring-web", "7.1.0")]
    [InlineData("org.springframework:spring-webmvc", "7.1.0")]
    [InlineData("org.springframework.data:spring-data-jpa", "4.2.0")]
    [InlineData("org.springframework:spring-test", "7.1.0")]
    public void AnArtifactTheParentBomManagesResolvesWithoutJavaDeps(string id, string version)
    {
        SpringBootLike();

        Assert.Equal((id, version), JavaPins.Find(Read("."), id));
    }

    [Fact]
    public void ABareArtifactFallsBackToTheManagedVersions()
    {
        SpringBootLike();

        Assert.Equal(("org.springframework:spring-web", "7.1.0"), JavaPins.Find(Read("."), "spring-web"));
    }

    [Fact]
    public void ManagedEntriesWithATypeAreNotPlainArtifacts()
    {
        SpringBootLike();

        var pins = Read(".");

        var web = pins.Managed["org.springframework:spring-web"];
        Assert.Equal(("7.1.0", "managed", "parent"), (web.Version, web.Scope, web.Source));
        Assert.DoesNotContain(pins.Managed.Keys, k => k.EndsWith(":test-jar", StringComparison.Ordinal));
        Assert.False(pins.All.ContainsKey("org.springframework:spring-web"));
    }

    [Fact]
    public void AnImportedBomManagesToo()
    {
        _poms.Poms["org.x:bom:1"] = Pom("org.x", "bom", "1", "<packaging>pom</packaging>" + Managed(Dep("org.x", "util", "2.5")));
        _temp.Write("pom.xml", Pom("acme", "app", "1", Managed(Dep("org.x", "bom", "1", "import", "pom"))));

        Assert.Equal(("org.x:util", "2.5"), JavaPins.Find(Read("."), "org.x:util"));
    }

    [Fact]
    public void ADeclaredVersionBeatsTheManagedOne()
    {
        _temp.Write("pom.xml", Pom("acme", "app", "1", Managed(Dep("org.x", "util", "1.0")) + Deps(Dep("org.x", "util", "3.0"))));

        Assert.Equal(("org.x:util", "3.0"), JavaPins.Find(Read("."), "org.x:util"));
    }

    [Fact]
    public void ACachedJavaDepsResultBeatsTheManagedVersion()
    {
        SpringBootLike();

        var pins = Read(".", new FixedCache(new Dictionary<string, string> { ["org.springframework:spring-web"] = "7.1.1" }));

        Assert.Equal(("org.springframework:spring-web", "7.1.1"), JavaPins.Find(pins, "org.springframework:spring-web"));
    }

    [Fact]
    public void AManagedVersionThatCannotBeResolvedSuggestsJavaDeps()
    {
        SpringBootLike();

        var error = Assert.Throws<ArgumentException>(() => JavaPins.Find(Read("."), "org.loose:floating"));

        Assert.Contains("unresolved", error.Message, StringComparison.Ordinal);
        Assert.Contains("java_deps", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnArtifactNeitherDeclaredNorManagedSuggestsJavaDeps()
    {
        SpringBootLike();

        var error = Assert.Throws<ArgumentException>(() => JavaPins.Find(Read("."), "org.none:none"));

        Assert.Contains("not a dependency", error.Message, StringComparison.Ordinal);
        Assert.Contains("java_deps", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AManagedModuleOfThisBuildIsNotAPackage()
    {
        _temp.Write("pom.xml", Pom("acme", "root", "1", "<packaging>pom</packaging><modules><module>core</module><module>app</module></modules>" + Managed(Dep("acme", "core", "1"))));
        _temp.Write("core/pom.xml", Pom(null, "core", null, parent: Parent("acme", "root", "1")));
        _temp.Write("app/pom.xml", Pom(null, "app", null, parent: Parent("acme", "root", "1")));

        var pins = Read("app");

        Assert.False(pins.Managed.ContainsKey("acme:core"));
        Assert.Throws<ArgumentException>(() => JavaPins.Find(pins, "acme:core"));
    }

    [Fact]
    public void ABareArtifactManagedInSeveralGroupsIsAmbiguous()
    {
        _temp.Write("pom.xml", Pom("acme", "app", "1", Managed(Dep("org.a", "common", "1"), Dep("org.b", "common", "2"))));

        var error = Assert.Throws<ArgumentException>(() => JavaPins.Find(Read("."), "common"));

        Assert.Contains("org.a:common, org.b:common", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AGradleProjectHasNoManagedFallback()
    {
        GradleBuild();

        Assert.Empty(Read("app").Managed);
    }
}
