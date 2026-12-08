using Waymark.Modules.Commands.Recipes;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>The java command line for each launch situation: wrappers, installed homes, the script-only Maven wrapper, and the arguments never passed.</summary>
public sealed class JavaLaunchTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void GradleWrapper()
    {
        JavaFixtures.GradleMultiProject(_workspace);
        var info = Detect();

        var launch = JavaLaunch.Build(info, JavaFixtures.Jdk(), ["build"], null);

        Assert.Equal(JavaFixtures.Jdk().JavaPath, launch.JavaPath);
        Assert.Equal(
            ["-Xmx64m", "-Xms64m", "-Dorg.gradle.appname=gradlew", "-classpath", info.Wrapper!.JarPath!, JavaLaunch.GradleWrapperMain, "--no-daemon", "--console=plain", "build"],
            launch.Arguments);
        Assert.Empty(launch.DroppedJvmOptions);
        Assert.Contains("8.10", launch.Display, StringComparison.Ordinal);
    }

    [Fact]
    public void AGradleWrapperWithoutItsJarIsRefused()
    {
        JavaFixtures.GradleMultiProject(_workspace);
        File.Delete(_workspace.PathOf("gradle/wrapper/gradle-wrapper.jar"));

        var ex = Assert.Throws<ArgumentException>(() => JavaLaunch.Build(Detect(), JavaFixtures.Jdk(), ["build"], null));

        Assert.Contains("never starts gradlew", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GradleWithoutAWrapperUsesTheInstalledHomesLauncher()
    {
        _workspace.Text("settings.gradle", "rootProject.name = 'a'");
        _workspace.Text("build.gradle", "plugins { id 'java' }");
        _workspace.Write("tools/gradle/lib/gradle-launcher-8.10.jar", [1]);
        _workspace.Write("tools/gradle/bin/gradle", [1]);

        var launch = JavaLaunch.Build(Detect(), JavaFixtures.Jdk(), ["test"], null, _workspace.PathOf("tools/gradle"));

        Assert.Contains(JavaLaunch.GradleMain, launch.Arguments);
        Assert.Contains(launch.Arguments, a => a.EndsWith("gradle-launcher-8.10.jar", StringComparison.Ordinal));
        Assert.Equal("test", launch.Arguments[^1]);
    }

    [Fact]
    public void AnUnknownGradleHomeLayoutIsRefusedByName()
    {
        _workspace.Text("build.gradle", "plugins { id 'java' }");
        _workspace.Write("tools/gradle/lib/other.jar", [1]);

        var ex = Assert.Throws<ArgumentException>(() => JavaLaunch.Build(Detect(), JavaFixtures.Jdk(), ["build"], null, _workspace.PathOf("tools/gradle")));

        Assert.Contains("does not recognise", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GradleWithNothingInstalledIsRefused()
    {
        _workspace.Text("build.gradle", "plugins { id 'java' }");

        Assert.Throws<ArgumentException>(() => JavaLaunch.Build(Detect(), JavaFixtures.Jdk(), ["build"], null));
    }

    [Fact]
    public void MavenWrapperJarWithFilteredJvmConfig()
    {
        JavaFixtures.MavenSingle(_workspace);
        _workspace.Text(".mvn/jvm.config", "-Xmx1g -javaagent:/tmp/a.jar");
        var info = Detect();

        var launch = JavaLaunch.Build(info, JavaFixtures.Jdk(), ["compile"], null);

        Assert.Equal(
            ["-Xmx1g", $"-Dmaven.multiModuleProjectDirectory={info.BuildRoot}", "-classpath", info.Wrapper!.JarPath!, JavaLaunch.MavenWrapperMain, "-B", "-ntp", "compile"],
            launch.Arguments);
        Assert.Equal(["-javaagent:/tmp/a.jar"], launch.DroppedJvmOptions);
    }

    [Fact]
    public void MavenHomeUsesClassworlds()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        var home = WriteMavenHome("tools/maven", maven4: false);
        var info = Detect();

        var launch = JavaLaunch.Build(info, JavaFixtures.Jdk(), ["test"], null, home);

        Assert.Equal("-classpath", launch.Arguments[0]);
        Assert.EndsWith("plexus-classworlds-2.8.0.jar", launch.Arguments[1], StringComparison.Ordinal);
        Assert.Contains($"-Dclassworlds.conf={Path.Combine(home, "bin", "m2.conf")}", launch.Arguments);
        Assert.Contains($"-Dmaven.home={home}", launch.Arguments);
        Assert.Contains(JavaLaunch.ClassworldsLauncher, launch.Arguments);
        Assert.DoesNotContain(launch.Arguments, a => a.StartsWith("-Dmaven.mainClass", StringComparison.Ordinal));
    }

    [Fact]
    public void Maven4HomeNamesItsMainClass()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        var home = WriteMavenHome("tools/maven4", maven4: true);

        var launch = JavaLaunch.Build(Detect(), JavaFixtures.Jdk(), ["test"], null, home);

        Assert.Contains($"-Dmaven.mainClass={JavaLaunch.Maven4MainClass}", launch.Arguments);
    }

    [Fact]
    public void ScriptOnlyWrapperUsesTheUnpackedDistribution()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        _workspace.Text(".mvn/wrapper/maven-wrapper.properties", "distributionType=only-script\ndistributionUrl=https://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.9/apache-maven-3.9.9-bin.zip\n");
        var home = WriteMavenHome("userhome/.m2/wrapper/dists/apache-maven-3.9.9-bin/abc123/apache-maven-3.9.9", maven4: false);

        var launch = JavaLaunch.Build(Detect(), JavaFixtures.Jdk(), ["compile"], _workspace.PathOf("userhome"));

        Assert.Contains($"-Dmaven.home={home}", launch.Arguments);
        Assert.Contains("maven wrapper distribution", launch.Display, StringComparison.Ordinal);
    }

    [Fact]
    public void ScriptOnlyWrapperThatNeverRanIsRefused()
    {
        _workspace.Text("pom.xml", JavaFixtures.Pom("app"));
        _workspace.Text(".mvn/wrapper/maven-wrapper.properties", "distributionType=only-script\ndistributionUrl=https://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.9/apache-maven-3.9.9-bin.zip\n");

        var ex = Assert.Throws<ArgumentException>(() => JavaLaunch.Build(Detect(), JavaFixtures.Jdk(), ["compile"], _workspace.PathOf("userhome")));

        Assert.Contains("Run the wrapper once by hand", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-s")]
    [InlineData("--settings")]
    [InlineData("-gs")]
    [InlineData("--init-script")]
    [InlineData("--init-script=evil.gradle")]
    [InlineData("-I")]
    [InlineData("--scan")]
    [InlineData("-X")]
    [InlineData("--debug")]
    [InlineData("--debug-jvm")]
    [InlineData("-Dmaven.ext.class.path=/tmp")]
    public void AForbiddenArgumentIsNeverBuilt(string argument)
    {
        JavaFixtures.MavenSingle(_workspace);

        Assert.True(JavaLaunch.IsForbidden(argument));
        Assert.Throws<InvalidOperationException>(() => JavaLaunch.Build(Detect(), JavaFixtures.Jdk(), ["compile", argument], null));
    }

    [Theory]
    [InlineData("-DskipTests")]
    [InlineData("-Dtest=A")]
    [InlineData("--offline")]
    [InlineData("-pl")]
    public void OrdinaryArgumentsAreAllowed(string argument) => Assert.False(JavaLaunch.IsForbidden(argument));

    private string WriteMavenHome(string relative, bool maven4)
    {
        _workspace.Write($"{relative}/boot/plexus-classworlds-2.8.0.jar", [1]);
        _workspace.Text($"{relative}/bin/m2.conf", maven4 ? "main is ${maven.mainClass} from plexus.core\n" : "main is org.apache.maven.cli.MavenCli from plexus.core\n");
        return _workspace.PathOf(relative);
    }

    private JavaBuildInfo Detect() => JavaBuild.Detect(_workspace.Root, _workspace.Root, null);
}
