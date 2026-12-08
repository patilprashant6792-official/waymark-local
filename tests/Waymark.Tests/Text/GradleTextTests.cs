using Waymark.Core.Text;
using Waymark.Tests.Support;

namespace Waymark.Tests.Text;

public sealed class GradleLockFilesTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void LinesCommentsAndTheEmptyLineAreRead()
    {
        var entries = new Dictionary<string, List<(string, string[])>>(StringComparer.Ordinal);

        GradleLockFiles.Parse("# comment\ncom.google.guava:guava:33.4.0-jre=compileClasspath,runtimeClasspath\nempty=annotationProcessor\n", entries);

        Assert.Equal("33.4.0-jre", GradleLockFiles.Choose(Assert.Single(entries).Value));
    }

    [Fact]
    public void TheRuntimeVersionWinsThenCompileThenTheHighest()
    {
        Assert.Equal("2", GradleLockFiles.Choose([("1", ["compileClasspath"]), ("2", ["runtimeClasspath"]), ("3", ["testRuntimeClasspath"])]));
        Assert.Equal("1", GradleLockFiles.Choose([("1", ["compileClasspath"]), ("3", ["testRuntimeClasspath"])]));
        Assert.Equal("3.1", GradleLockFiles.Choose([("3.1", ["a"]), ("3.0", ["b"])]));
    }

    [Fact]
    public void EachLockFileNameIsReadAndTheNearestFolderWins()
    {
        _temp.Write("gradle.lockfile", "org.a:root:1=runtimeClasspath\n");
        _temp.Write("app/buildscript-gradle.lockfile", "org.a:script:2=classpath\n");
        _temp.Write("app/gradle/dependency-locks/compileClasspath.lockfile", "org.a:old:3\n");

        var pins = GradleLockFiles.Read(_temp.Root, _temp.PathOf("app"), CancellationToken.None);

        Assert.NotNull(pins);
        Assert.Equal("2", pins.Versions["org.a:script"]);
        Assert.Equal("3", pins.Versions["org.a:old"]);
        Assert.False(pins.Versions.ContainsKey("org.a:root"));
        Assert.Equal("1", GradleLockFiles.Read(_temp.Root, _temp.PathOf("other"), CancellationToken.None)?.Versions["org.a:root"]);
    }

    [Fact]
    public void ABuildFileNewerThanTheLockIsReported()
    {
        var lockFile = _temp.Write("gradle.lockfile", "org.a:b:1=runtimeClasspath\n");
        var build = _temp.Write("build.gradle", "plugins {}");
        File.SetLastWriteTimeUtc(lockFile, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(build, DateTime.UtcNow);

        Assert.True(GradleLockFiles.Read(_temp.Root, _temp.Root, CancellationToken.None)!.BuildFileNewer);
    }

    [Fact]
    public void NoLockFileGivesNull() => Assert.Null(GradleLockFiles.Read(_temp.Root, _temp.Root, CancellationToken.None));
}

public sealed class GradleVersionCatalogTests
{
    private const string Catalog = """
        [versions]
        spring = "3.4.1"
        pinned = { strictly = "2.0" }
        ranged = "[1.0,2.0)"

        [libraries]
        guava = "com.google.guava:guava:33.4.0-jre"
        spring-boot_starter = { module = "org.springframework.boot:spring-boot-starter", version.ref = "spring" }
        jackson = { group = "com.fasterxml.jackson.core", name = "jackson-databind", version = "2.18.0" }
        strict = { module = "org.x:strict", version = { strictly = "1.5" } }
        nested-ref = { module = "org.x:nested", version = { ref = "pinned" } }
        open = { module = "org.x:open", version.ref = "ranged" }
        bare = { module = "org.x:bare" }

        [plugins]
        boot = { id = "org.springframework.boot", version.ref = "spring" }
        short = "org.x.plugin:1.2"
        """;

    [Fact]
    public void EveryLibraryFormIsRead()
    {
        var catalog = GradleVersionCatalog.Parse(Catalog);

        Assert.Equal(new CatalogLibrary("com.google.guava", "guava", "33.4.0-jre"), catalog.Libraries["guava"]);
        Assert.Equal(new CatalogLibrary("org.springframework.boot", "spring-boot-starter", "3.4.1"), catalog.Libraries["spring.boot.starter"]);
        Assert.Equal("2.18.0", catalog.Libraries["jackson"].Version);
        Assert.Equal("1.5", catalog.Libraries["strict"].Version);
        Assert.Equal("2.0", catalog.Libraries["nested.ref"].Version);
        Assert.Null(catalog.Libraries["open"].Version);
        Assert.Null(catalog.Libraries["bare"].Version);
        Assert.Equal("2.0", catalog.Versions["pinned"]);
        Assert.False(catalog.Versions.ContainsKey("ranged"));
    }

    [Fact]
    public void PluginsAreRead()
    {
        var catalog = GradleVersionCatalog.Parse(Catalog);

        Assert.Equal(new CatalogPlugin("org.springframework.boot", "3.4.1"), catalog.Plugins["boot"]);
        Assert.Equal(new CatalogPlugin("org.x.plugin", "1.2"), catalog.Plugins["short"]);
    }

    [Theory]
    [InlineData("spring-boot_starter", "spring.boot.starter")]
    [InlineData("guava", "guava")]
    [InlineData("a.b-c", "a.b.c")]
    public void AccessorsJoinWithDots(string alias, string expected) => Assert.Equal(expected, GradleVersionCatalog.Accessor(alias));

    [Fact]
    public void AnInlineTableRespectsNestingAndQuotes()
    {
        var table = GradleVersionCatalog.InlineTable("{ a = \"x, y\", b.c = 'z', d = { e = \"f\", g = \"h\" } }");

        Assert.Equal("\"x, y\"", table["a"]);
        Assert.Equal("'z'", table["b.c"]);
        Assert.Equal("\"f\"", GradleVersionCatalog.InlineTable(table["d"])["e"]);
        Assert.Empty(GradleVersionCatalog.InlineTable("not a table"));
        Assert.Empty(GradleVersionCatalog.InlineTable(null));
    }
}

public sealed class GradleBuildTextTests
{
    [Fact]
    public void TheGroovyFormsAreRead()
    {
        var build = GradleBuildText.ReadBuild("""
            plugins {
                id 'java'
                id 'org.springframework.boot' version '3.4.1'
            }
            apply plugin: 'jacoco'
            group = 'com.acme'
            version = '1.0.0'
            ext { lombokVersion = '1.18.34' }
            def guavaVersion = '33.4.0-jre'
            java { toolchain { languageVersion = JavaLanguageVersion.of(21) } }
            repositories { mavenLocal(); maven { url 'http://repo.local' } }
            dependencies {
                implementation 'com.google.guava:guava:$guavaVersion'
                compileOnly "org.projectlombok:lombok:${lombokVersion}"
                implementation group: 'org.x', name: 'map-form', version: '2.0'
                implementation platform('org.springframework.boot:spring-boot-dependencies:3.4.1')
                implementation project(':core')
                implementation libs.jackson
                testImplementation 'org.junit.jupiter:junit-jupiter'
                runtimeOnly "org.x:computed:${computeIt()}"
            }
            apply from: 'gradle/extra.gradle'
            """, new Dictionary<string, string>());

        Assert.Contains(build.Plugins, p => p.Id == "org.springframework.boot" && p.Version == "3.4.1");
        Assert.Contains(build.Plugins, p => p.Id == "jacoco");
        Assert.Equal(("com.acme", "1.0.0", "21"), (build.Group, build.Version, build.JavaRelease));
        Assert.Contains(build.Dependencies, d => d is { Name: "guava", Version: "33.4.0-jre", Configuration: "implementation" });
        Assert.Contains(build.Dependencies, d => d is { Name: "lombok", Version: "1.18.34", Configuration: "compileOnly" });
        Assert.Contains(build.Dependencies, d => d is { Group: "org.x", Name: "map-form", Version: "2.0" });
        Assert.Contains(build.Dependencies, d => d is { Name: "spring-boot-dependencies", IsPlatform: true });
        Assert.Contains(build.Dependencies, d => d.ProjectPath == ":core");
        Assert.Contains(build.Dependencies, d => d.CatalogAccessor == "jackson");
        Assert.Contains(build.Dependencies, d => d is { Name: "junit-jupiter", Version: null });
        Assert.Contains(build.Dependencies, d => d is { Name: "computed", Version: null });
        Assert.True(build.UsesMavenLocal);
        Assert.True(build.HasInsecureRepository);
        Assert.True(build.AppliesScripts);
    }

    [Fact]
    public void TheKotlinFormsAreRead()
    {
        var build = GradleBuildText.ReadBuild("""
            plugins {
                id("org.springframework.boot") version "3.4.1"
                kotlin("jvm") version "2.1.0"
                alias(libs.plugins.quarkus)
            }
            val okVersion: String = "4.12.0"
            extra["retrofit"] = "2.11.0"
            kotlin { jvmToolchain(17) }
            dependencies {
                implementation("com.squareup.okhttp3:okhttp:$okVersion")
                implementation("com.squareup.retrofit2:retrofit:${retrofit}")
                implementation(enforcedPlatform(libs.quarkus.bom))
                implementation(projects.shared.core)
                implementation(libs.spring.boot.starter)
                implementation(group = "org.x", name = "named", version = "3.0")
            }
            """, new Dictionary<string, string>());

        Assert.Contains(build.Plugins, p => p.Id == "org.jetbrains.kotlin.jvm" && p.Version == "2.1.0");
        Assert.Contains(build.Plugins, p => p.CatalogAccessor == "quarkus");
        Assert.Equal("17", build.JavaRelease);
        Assert.Contains(build.Dependencies, d => d is { Name: "okhttp", Version: "4.12.0" });
        Assert.Contains(build.Dependencies, d => d is { Name: "retrofit", Version: "2.11.0" });
        Assert.Contains(build.Dependencies, d => d is { CatalogAccessor: "quarkus.bom", IsPlatform: true });
        Assert.Contains(build.Dependencies, d => d.ProjectPath == ":shared:core");
        Assert.Contains(build.Dependencies, d => d.CatalogAccessor == "spring.boot.starter");
        Assert.Contains(build.Dependencies, d => d is { Name: "named", Version: "3.0" });
    }

    [Fact]
    public void CommentsAreRemovedButNotInsideStrings()
    {
        var clean = GradleBuildText.StripComments("a // gone\nb = \"http://kept\" /* gone\n too */ c\nd = '''x''' // gone\n");

        Assert.Contains("http://kept", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("gone", clean, StringComparison.Ordinal);
        Assert.Equal(5, clean.Split('\n').Length);
    }

    [Fact]
    public void ACommentedOutDependencyIsIgnored()
    {
        var build = GradleBuildText.ReadBuild("dependencies {\n  // implementation 'org.x:gone:1'\n  /* implementation 'org.x:also:1' */\n}", new Dictionary<string, string>());

        Assert.Empty(build.Dependencies);
    }

    [Fact]
    public void GradlePropertiesFeedSubstitution()
    {
        var build = GradleBuildText.ReadBuild("dependencies { implementation \"org.x:y:${yVersion}\" }", new Dictionary<string, string> { ["yVersion"] = "5.1" });

        Assert.Equal("5.1", Assert.Single(build.Dependencies).Version);
    }

    [Theory]
    [InlineData("$a-$b", "1-2")]
    [InlineData("${a}.x", "1.x")]
    [InlineData("plain", "plain")]
    [InlineData("$missing", null)]
    [InlineData("${a.b}", null)]
    public void SubstitutionIsOnePassOfSimpleNames(string value, string? expected) =>
        Assert.Equal(expected, GradleBuildText.Substitute(value, new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" }));

    [Fact]
    public void SourceCompatibilityGivesTheRelease()
    {
        Assert.Equal("8", GradleBuildText.ReadBuild("sourceCompatibility = '1.8'", new Dictionary<string, string>()).JavaRelease);
        Assert.Equal("17", GradleBuildText.ReadBuild("sourceCompatibility = JavaVersion.VERSION_17", new Dictionary<string, string>()).JavaRelease);
    }

    [Fact]
    public void SettingsGiveTheRootNameIncludesAndIncludedBuilds()
    {
        var settings = GradleBuildText.ReadSettings("rootProject.name = 'shop'\ninclude 'core', ':web'\ninclude(\"api:v1\")\nincludeBuild('build-logic')\n// include 'gone'\n");

        Assert.Equal("shop", settings.RootProjectName);
        Assert.Equal([":core", ":web", ":api:v1"], settings.Includes);
        Assert.Equal(["build-logic"], settings.IncludedBuilds);
    }
}
