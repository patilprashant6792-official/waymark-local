using Waymark.Core.Security;
using Waymark.Core.Workspaces;
using Waymark.Modules.Commands.Policy;
using Waymark.Modules.Commands.Recipes;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>
/// Findings of the Java lab run: the JDK floor of the tool that really runs and of the framework (N32), a Maven module run without -am (N29), a jar
/// from the project's own build output (N30) and the approval card naming the tool that runs when a script-only wrapper is not used (N23).
/// </summary>
public sealed class JavaLabRunFixesTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private const string BootPom =
        "<project><modelVersion>4.0.0</modelVersion><parent><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-parent</artifactId>" +
        "<version>4.2.0</version><relativePath/></parent><groupId>com.example</groupId><artifactId>app</artifactId><version>1.0</version></project>";

    [Theory]
    [InlineData("Spring Boot 4.2.0", 17)]
    [InlineData("Spring Boot 3.3.0", 17)]
    [InlineData("Spring Boot 2.7.18", 8)]
    [InlineData("Quarkus 3.15.1", 17)]
    [InlineData("Micronaut 4.6.0", 17)]
    [InlineData("Micronaut 3.10.0", null)]
    [InlineData("Spring Boot ${boot.version}", null)]
    [InlineData("Helidon 4.0.0", null)]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void TheFrameworkFloor(string? framework, int? expected) => Assert.Equal(expected, JavaToolRequirements.FrameworkMinimum(framework));

    [Fact]
    public async Task ASpringBoot4ProjectWithNoReleaseNeverGetsAnOlderJdkThan17()
    {
        _workspace.Text("pom.xml", BootPom);
        JavaFixtures.MavenWrapper(_workspace);

        var plan = await JavaFixtures.Recipes(_workspace, [JavaFixtures.Jdk(11), JavaFixtures.Jdk(17), JavaFixtures.Jdk(21)])
            .PlanAsync("java_build", JavaFixtures.Context(_workspace, "{}"), CancellationToken.None);

        Assert.Equal(JavaFixtures.Jdk(17).JavaPath, plan.ExecutablePath);
    }

    [Fact]
    public async Task ASpringBoot4ProjectWithOnlyJdk11InstalledIsRefusedWithTheFloor()
    {
        _workspace.Text("pom.xml", BootPom);
        JavaFixtures.MavenWrapper(_workspace);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => JavaFixtures.Recipes(_workspace, [JavaFixtures.Jdk(11)])
            .PlanAsync("java_build", JavaFixtures.Context(_workspace, "{}"), CancellationToken.None));

        Assert.Contains("17", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReleaseTheProjectSetsStillWinsOverTheFrameworkFloor()
    {
        _workspace.Text("pom.xml", BootPom.Replace("</version></project>", "</version><properties><maven.compiler.release>21</maven.compiler.release></properties></project>", StringComparison.Ordinal));
        JavaFixtures.MavenWrapper(_workspace);

        var plan = await JavaFixtures.Recipes(_workspace, [JavaFixtures.Jdk(17), JavaFixtures.Jdk(21)])
            .PlanAsync("java_build", JavaFixtures.Context(_workspace, "{}"), CancellationToken.None);

        Assert.Equal(JavaFixtures.Jdk(21).JavaPath, plan.ExecutablePath);
    }

    [Fact]
    public async Task AMavenModuleRunsWithoutAlsoMakeAndSaysWhereItsModulesComeFrom()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var plan = await JavaFixtures.Recipes(_workspace).PlanAsync("java_run", JavaFixtures.Context(_workspace, "{\"module\":\"web\",\"kind\":\"spring-boot\"}"), CancellationToken.None);

        Assert.DoesNotContain("-am", plan.Arguments);
        var pl = plan.Arguments.ToList().IndexOf("-pl");
        Assert.Equal("web", plan.Arguments[pl + 1]);
        Assert.Equal("spring-boot:run", plan.Arguments[^1]);
        Assert.Contains(JavaRecipes.UpstreamFromRepositoryNote, plan.Risks);
    }

    [Fact]
    public async Task AMavenModuleBuildStillMakesItsUpstreamModules()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var plan = await JavaFixtures.Recipes(_workspace).PlanAsync("java_build", JavaFixtures.Context(_workspace, "{\"module\":\"web\"}"), CancellationToken.None);

        Assert.Contains("-am", plan.Arguments);
        Assert.DoesNotContain(JavaRecipes.UpstreamFromRepositoryNote, plan.Risks);
    }

    [Fact]
    public async Task AGradleRunIsUnchanged()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        var plan = await JavaFixtures.Recipes(_workspace).PlanAsync("java_run", JavaFixtures.Context(_workspace, "{\"module\":\":app\"}"), CancellationToken.None);

        Assert.Equal(":app:bootRun", plan.Arguments[^1]);
        Assert.DoesNotContain(JavaRecipes.UpstreamFromRepositoryNote, plan.Risks);
    }

    [Fact]
    public async Task AMavenBuildCanInstallSoAModuleRunFindsItsSiblings()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var plan = await JavaFixtures.Recipes(_workspace).PlanAsync("java_build", JavaFixtures.Context(_workspace, "{\"goal\":\"install\",\"module\":\"web\"}"), CancellationToken.None);

        Assert.Equal(["install", "-DskipTests"], plan.Arguments.TakeLast(2));
        Assert.Contains("-am", plan.Arguments);
    }

    [Fact]
    public async Task InstallIsRefusedForGradle()
    {
        JavaFixtures.GradleMultiProject(_workspace);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            JavaFixtures.Recipes(_workspace).PlanAsync("java_build", JavaFixtures.Context(_workspace, "{\"goal\":\"install\"}"), CancellationToken.None));

        Assert.Contains("install is a Maven goal", ex.Message, StringComparison.Ordinal);
    }

    private void RevisionReactor(string extraRootBuild = "")
    {
        _workspace.Text("pom.xml",
            "<project><modelVersion>4.0.0</modelVersion><groupId>com.acme</groupId><artifactId>shop-parent</artifactId><version>${revision}</version>" +
            "<packaging>pom</packaging><properties><revision>1.4.0-SNAPSHOT</revision><maven.compiler.release>17</maven.compiler.release></properties>" +
            $"<modules><module>core</module><module>web</module></modules>{extraRootBuild}</project>");
        foreach (var module in new[] { "core", "web" })
        {
            _workspace.Text($"{module}/pom.xml",
                "<project><modelVersion>4.0.0</modelVersion><parent><groupId>com.acme</groupId><artifactId>shop-parent</artifactId><version>${revision}</version></parent>" +
                $"<artifactId>shop-{module}</artifactId></project>");
        }

        JavaFixtures.MavenWrapper(_workspace);
    }

    [Fact]
    public async Task AModuleOfARevisionReactorWithoutFlattenIsToldToRunItsJar()
    {
        RevisionReactor();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            JavaFixtures.Recipes(_workspace).PlanAsync("java_run", JavaFixtures.Context(_workspace, "{\"module\":\"web\",\"kind\":\"spring-boot\"}"), CancellationToken.None));

        Assert.Contains("Module 'web' cannot run on its own: this build's version is ${revision}", ex.Message, StringComparison.Ordinal);
        Assert.Contains("java_build with goal package and module 'web'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("jar 'web/target/shop-web-1.4.0-SNAPSHOT.jar'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithTheFlattenPluginTheModuleRunsAsUsual()
    {
        RevisionReactor("<build><plugins><plugin><groupId>org.codehaus.mojo</groupId><artifactId>flatten-maven-plugin</artifactId></plugin></plugins></build>");

        var plan = await JavaFixtures.Recipes(_workspace).PlanAsync("java_run", JavaFixtures.Context(_workspace, "{\"module\":\"web\",\"kind\":\"spring-boot\"}"), CancellationToken.None);

        Assert.Equal("spring-boot:run", plan.Arguments[^1]);
    }

    [Fact]
    public async Task AModuleWithAPlainVersionRunsAsUsual()
    {
        JavaFixtures.MavenMultiModule(_workspace);

        var plan = await JavaFixtures.Recipes(_workspace).PlanAsync("java_run", JavaFixtures.Context(_workspace, "{\"module\":\"web\",\"kind\":\"spring-boot\"}"), CancellationToken.None);

        Assert.Equal("spring-boot:run", plan.Arguments[^1]);
    }
    [Theory]
    [InlineData("target/app.jar")]
    [InlineData("web/target/web-1.0.jar")]
    [InlineData("build/libs/app.jar")]
    public async Task AJarInTheBuildOutputRunsThoughThePolicyHidesIt(string jar)
    {
        JavaFixtures.MavenMultiModule(_workspace);
        _workspace.Write(jar, [0x50, 0x4b]);

        var plan = await JavaFixtures.Recipes(_workspace).PlanAsync("java_run", OutputHidingContext($"{{\"kind\":\"jar\",\"jar\":\"{jar}\"}}"), CancellationToken.None);

        Assert.Equal("-jar", plan.Arguments[0]);
        Assert.Equal(_workspace.PathOf(jar), plan.Arguments[1]);
    }

    [Theory]
    [InlineData("blocked/app.jar", "access rules block")]
    [InlineData("other/target/x.jar", "access rules block")]
    [InlineData("target/notes.txt", "access rules block")]
    [InlineData("../outside.jar", "access rules block")]
    [InlineData("target/missing.jar", "existing .jar")]
    public async Task AnyOtherHiddenJarOrAMissingOneIsRefused(string jar, string text)
    {
        JavaFixtures.MavenMultiModule(_workspace);
        foreach (var file in new[] { "blocked/app.jar", "other/target/x.jar", "target/notes.txt" })
        {
            _workspace.Write(file, [1]);
        }

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            JavaFixtures.Recipes(_workspace).PlanAsync("java_run", OutputHidingContext($"{{\"kind\":\"jar\",\"jar\":\"{jar}\"}}"), CancellationToken.None));

        Assert.Contains(text, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheInstalledToolsVersionIsReadFromItsJars()
    {
        _workspace.Write("maven/lib/maven-core-3.10.2.jar", [1]);
        _workspace.Write("gradle/lib/gradle-launcher-9.9.3.jar", [1]);
        _workspace.Write("odd/lib/maven-core-SNAPSHOT.jar", [1]);

        Assert.Equal("3.10.2", JavaToolHomes.VersionOf("maven", _workspace.PathOf("maven")));
        Assert.Equal("9.9.3", JavaToolHomes.VersionOf("gradle", _workspace.PathOf("gradle")));
        Assert.Null(JavaToolHomes.VersionOf("maven", _workspace.PathOf("odd")));
        Assert.Null(JavaToolHomes.VersionOf("maven", _workspace.PathOf("none")));
        Assert.Null(JavaToolHomes.VersionOf("maven", null));
    }

    [Fact]
    public void ResolveNamesTheToolThatReallyRuns()
    {
        _workspace.Write("maven/lib/maven-core-3.10.2.jar", [1]);
        var installed = _workspace.PathOf("maven");
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        _workspace.Text(".mvn/wrapper/maven-wrapper.properties", "distributionType=only-script\ndistributionUrl=https://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.9/apache-maven-3.9.9-bin.zip\n");

        var scriptOnly = JavaToolHomes.Resolve(JavaBuild.Detect(_workspace.Root, _workspace.Root, null), _workspace.PathOf("home"), installed);
        Assert.Equal(new JavaToolRun(installed, "3.10.2", false), scriptOnly);

        _workspace.Write("home/.m2/wrapper/dists/apache-maven-3.9.9-bin/abc/apache-maven-3.9.9/bin/m2.conf", [1]);
        Directory.CreateDirectory(_workspace.PathOf("home/.m2/wrapper/dists/apache-maven-3.9.9-bin/abc/apache-maven-3.9.9/boot"));
        var unpacked = JavaToolHomes.Resolve(JavaBuild.Detect(_workspace.Root, _workspace.Root, null), _workspace.PathOf("home"), installed);
        Assert.True(unpacked.FromWrapper);
        Assert.Equal("3.9.9", unpacked.Version);

        using var gradle = new TempWorkspace();
        JavaFixtures.GradleMultiProject(gradle);
        Assert.Equal(new JavaToolRun(null, "8.10", true), JavaToolHomes.Resolve(JavaBuild.Detect(gradle.Root, gradle.Root, null), null, null));
    }

    [Fact]
    public async Task AnUnusedScriptOnlyWrapperIsNotOnTheCardAndTheInstalledVersionIs()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        _workspace.Text(".mvn/wrapper/maven-wrapper.properties", "distributionType=only-script\ndistributionUrl=https://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.9/apache-maven-3.9.9-bin.zip\n");
        var info = JavaBuild.Detect(_workspace.Root, _workspace.Root, null);
        var jdk = JavaFixtures.Jdk();
        var run = new JavaToolRun("/opt/homebrew/opt/maven/libexec", "3.10.2", false);

        var flags = await JavaRiskFlags.ForAsync(info, new JavaLaunch(jdk.JavaPath, [], "x", []), jdk, new JavaFixtures.FakeChecksums(true), _workspace.PathOf("home"), CancellationToken.None, run);

        Assert.DoesNotContain(flags, f => f.Contains("downloads", StringComparison.Ordinal));
        Assert.DoesNotContain(flags, f => f.Contains("not pinned", StringComparison.Ordinal));
        Assert.Contains(flags, f => f.Contains("the installed Maven 3.10.2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "8.10", true, "Gradle 8.10 from the wrapper")]
    [InlineData("/m", "3.9.9", true, "Gradle 3.9.9 the wrapper already unpacked at /m")]
    [InlineData("/opt/gradle", "9.9.3", false, "installed Gradle 9.9.3 at /opt/gradle")]
    [InlineData(null, null, false, "installed Gradle not found (set GRADLE_HOME or put it on PATH)")]
    public void TheToolLineOfJavaInfo(string? home, string? version, bool fromWrapper, string expected)
    {
        using var gradle = new TempWorkspace();
        JavaFixtures.GradleMultiProject(gradle);

        Assert.Equal(expected, JavaRecipes.ToolText(JavaBuild.Detect(gradle.Root, gradle.Root, null), new JavaToolRun(home, version, fromWrapper)));
    }

    /// <summary>A guard that hides every target/ and build/ folder, as the real access policy does, plus blocked/.</summary>
    private RecipeContext OutputHidingContext(string optionsJson) =>
        new(_workspace.Workspace, new OutputHidingGuard(_workspace.Workspace), RecipeOptions.Parse(optionsJson));

    private sealed class OutputHidingGuard(Workspace workspace) : IPathGuard
    {
        private readonly FolderPathGuard _inner = new(workspace);

        public Task<Workspace> GetWorkspaceAsync(string? workspaceName, CancellationToken ct) => _inner.GetWorkspaceAsync(workspaceName, ct);

        public GuardedPath Resolve(Workspace target, string? relativePath)
        {
            var segments = (relativePath ?? string.Empty).Replace('\\', '/').Split('/');
            return segments.Contains("target") || segments.Contains("build")
                ? throw new FileAccessDeniedException(relativePath ?? string.Empty, "The access rules block this path.")
                : _inner.Resolve(target, relativePath);
        }

        public Task<GuardedPath> ResolveAsync(string? workspaceName, string? relativePath, CancellationToken ct) => _inner.ResolveAsync(workspaceName, relativePath, ct);
    }
}
