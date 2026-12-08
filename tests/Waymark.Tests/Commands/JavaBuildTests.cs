using Waymark.Modules.Commands.Recipes;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>What JavaBuild reads from files: the tool, the build root, modules, profiles, plugins, the wrapper, .mvn files and the risk facts.</summary>
public sealed class JavaBuildTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void AMavenSingleModuleProject()
    {
        JavaFixtures.MavenSingle(_workspace, "<plugin><artifactId>maven-pmd-plugin</artifactId></plugin>");

        var info = Detect();

        Assert.Equal("maven", info.Tool);
        Assert.Equal(Path.GetFullPath(_workspace.Root), info.BuildRoot);
        Assert.Empty(info.Modules);
        Assert.Equal(17, info.JavaRelease);
        Assert.True(info.HasPlugin("maven-pmd-plugin"));
        Assert.Contains("org.apache.maven.plugins:maven-pmd-plugin", info.Plugins);
        Assert.Null(info.ProjectModule);
    }

    [Fact]
    public void AMavenReactorListsModulesAndProfilesAndAModuleFindsItsRoot()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var root = Detect();
        var web = JavaBuild.Detect(_workspace.Root, _workspace.PathOf("web"), null);

        Assert.Equal(["core", "web"], root.Modules);
        Assert.Equal(["it"], root.Profiles);
        Assert.Equal(Path.GetFullPath(_workspace.Root), web.BuildRoot);
        Assert.Equal("web", web.ProjectModule);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGradleBuildInGroovyOrKotlin(bool kotlin)
    {
        JavaFixtures.GradleMultiProject(_workspace, kotlin);

        var info = Detect();
        var app = JavaBuild.Detect(_workspace.Root, _workspace.PathOf("app"), null);

        Assert.Equal("gradle", info.Tool);
        Assert.Equal([":app", ":lib"], info.Modules);
        Assert.True(info.HasPlugin("org.springframework.boot"));
        Assert.Equal(":app", app.ProjectModule);
        Assert.Equal(Path.GetFullPath(_workspace.Root), app.BuildRoot);
    }

    [Fact]
    public void BothBuildFilesWithoutSettingsIsMaven()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        _workspace.Text("build.gradle", "plugins { id 'java' }");

        Assert.Equal("maven", Detect().Tool);
    }

    [Fact]
    public void BothBuildFilesWithSettingsIsGradleUnlessToolSaysMaven()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        _workspace.Text("build.gradle", "plugins { id 'java' }");
        _workspace.Text("settings.gradle", "rootProject.name = 'app'");

        Assert.Equal("gradle", Detect().Tool);
        Assert.Equal("maven", JavaBuild.Detect(_workspace.Root, _workspace.Root, "maven").Tool);
    }

    [Fact]
    public void AToolTheFolderDoesNotHaveIsRefused()
    {
        JavaFixtures.MavenSingle(_workspace);

        Assert.Throws<ArgumentException>(() => JavaBuild.Detect(_workspace.Root, _workspace.Root, "gradle"));
    }

    [Fact]
    public void AntAndNoBuildAreRefused()
    {
        var none = Assert.Throws<ArgumentException>(Detect);
        _workspace.Text("build.xml", "<project/>");
        var ant = Assert.Throws<ArgumentException>(Detect);

        Assert.Contains("No pom.xml", none.Message, StringComparison.Ordinal);
        Assert.Contains("Ant", ant.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGradleWrapper()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        var wrapper = Detect().Wrapper!;

        Assert.Equal(WrapperInfo.GradleKind, wrapper.Kind);
        Assert.Equal("8.10", wrapper.Version);
        Assert.EndsWith("gradle-wrapper.jar", wrapper.JarPath, StringComparison.Ordinal);
        Assert.Equal("https://services.gradle.org/distributions/gradle-8.10-bin.zip", wrapper.DistributionUrl);
        Assert.NotNull(wrapper.DistributionSha256);
    }

    [Fact]
    public void TheMavenWrapperWithAJar()
    {
        JavaFixtures.MavenSingle(_workspace);

        var wrapper = Detect().Wrapper!;

        Assert.Equal(WrapperInfo.MavenJarKind, wrapper.Kind);
        Assert.Equal("3.9.9", wrapper.Version);
        Assert.Equal("3.3.2", wrapper.WrapperVersion);
        Assert.Null(wrapper.DistributionSha256);
    }

    [Fact]
    public void TheMavenWrapperOnlyScript()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        _workspace.Text(".mvn/wrapper/maven-wrapper.properties", "distributionType=only-script\ndistributionUrl=https://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.9/apache-maven-3.9.9-bin.zip\n");

        var wrapper = Detect().Wrapper!;

        Assert.Equal(WrapperInfo.MavenScriptKind, wrapper.Kind);
        Assert.Null(wrapper.JarPath);
    }

    [Fact]
    public void NoWrapper()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));

        Assert.Null(Detect().Wrapper);
    }

    [Fact]
    public void MvnFolderFilesAreRead()
    {
        JavaFixtures.MavenSingle(_workspace);
        _workspace.Text(".mvn/extensions.xml", "<extensions><extension><groupId>com.gradle</groupId><artifactId>develocity-maven-extension</artifactId><version>1.21</version></extension></extensions>");
        _workspace.Text(".mvn/maven.config", "# comment\n-T 4\n--fail-at-end\n");
        _workspace.Text(".mvn/jvm.config", "-Xmx2g -javaagent:/tmp/a.jar");

        var info = Detect();

        Assert.Equal(["com.gradle:develocity-maven-extension:1.21"], info.Extensions);
        Assert.Equal(["-T 4", "--fail-at-end"], info.MavenConfigLines);
        Assert.Equal(["-Xmx2g", "-javaagent:/tmp/a.jar"], info.JvmConfigTokens);
        Assert.True(info.HasBuildScan);
    }

    [Fact]
    public void MavenRepositoryFlags()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app", "<repositories><repository><id>a</id><url>http://repo.example.com/m2</url></repository><repository><id>b</id><url>file:///tmp/repo</url></repository></repositories>"));

        var info = Detect();

        Assert.True(info.HasInsecureRepository);
        Assert.True(info.UsesMavenLocal);
    }

    [Fact]
    public void AMavenPluginModuleIsBuildLogic()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("parent", "<modules><module>plugin</module></modules>", "pom"));
        _workspace.Text("plugin/pom.xml", JavaFixtures.Pom("plugin", string.Empty, "maven-plugin"));

        Assert.True(Detect().HasBuildLogic);
    }

    [Fact]
    public void GradleBuildLogicJvmArgsAndBuildScan()
    {
        JavaFixtures.GradleMultiProject(_workspace);
        _workspace.Text("buildSrc/build.gradle", "plugins { id 'groovy-gradle-plugin' }");
        _workspace.Text("gradle.properties", "org.gradle.jvmargs=-Xmx2g -javaagent:/tmp/x.jar\n");
        _workspace.Text("settings.gradle", "plugins { id 'com.gradle.develocity' version '3.17' }\nrootProject.name = 'demo'\ninclude ':app', ':lib'\n");

        var info = Detect();

        Assert.True(info.HasBuildLogic);
        Assert.True(info.HasBuildScan);
        Assert.Equal(["-Xmx2g", "-javaagent:/tmp/x.jar"], info.JvmConfigTokens);
    }

    [Theory]
    [InlineData("21", 21)]
    [InlineData("1.8", 8)]
    [InlineData("JavaVersion.VERSION_17", 17)]
    [InlineData("JavaVersion.VERSION_1_8", 8)]
    [InlineData("${java.version}", null)]
    [InlineData(null, null)]
    public void ReleasesAreRead(string? text, int? expected) => Assert.Equal(expected, JavaBuild.ParseRelease(text));

    private JavaBuildInfo Detect() => JavaBuild.Detect(_workspace.Root, _workspace.Root, null);
}
