using Waymark.Modules.Commands.Execution;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>Java build files are part of the drift fingerprint; Java build output and the .gradle cache are not.</summary>
public sealed class BuildFingerprintJavaTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Theory]
    [InlineData("pom.xml")]
    [InlineData("settings.gradle")]
    [InlineData("settings.gradle.kts")]
    [InlineData("build.gradle")]
    [InlineData("build.gradle.kts")]
    [InlineData("gradle.properties")]
    [InlineData("gradle.lockfile")]
    [InlineData("gradle/libs.versions.toml")]
    [InlineData("gradle/verification-metadata.xml")]
    [InlineData("gradle/wrapper/gradle-wrapper.properties")]
    [InlineData("gradle/wrapper/gradle-wrapper.jar")]
    [InlineData(".mvn/wrapper/maven-wrapper.properties")]
    [InlineData(".mvn/wrapper/maven-wrapper.jar")]
    [InlineData("gradlew")]
    [InlineData("gradlew.bat")]
    [InlineData("mvnw")]
    [InlineData("mvnw.cmd")]
    [InlineData(".mvn/extensions.xml")]
    [InlineData(".mvn/maven.config")]
    [InlineData(".mvn/jvm.config")]
    [InlineData("toolchains.xml")]
    [InlineData("lombok.config")]
    [InlineData(".java-version")]
    [InlineData(".sdkmanrc")]
    [InlineData(".tool-versions")]
    [InlineData("build.xml")]
    [InlineData("gradle/conventions/java.gradle.kts")]
    [InlineData("buildSrc/src/main/groovy/Conventions.groovy")]
    public async Task EveryJavaBuildFileIsHashed(string relative)
    {
        _workspace.Text(relative, "x");

        var fingerprint = await BuildFingerprint.ComputeAsync(_workspace.Root, CancellationToken.None);

        Assert.Contains(fingerprint.Keys, k => k.Replace('\\', '/').EndsWith(relative, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OutputFoldersBesideTheirBuildFileAndTheGradleCacheAreSkipped()
    {
        _workspace.Text("pom.xml", "<project/>");
        _workspace.Text("target/classes/pom.xml", "<project/>");
        _workspace.Text("app/build.gradle", "x");
        _workspace.Text("app/build/tmp/build.gradle", "x");
        _workspace.Text(".gradle/8.10/settings.gradle", "x");
        _workspace.Text("docs/build/build.gradle", "x");

        var keys = (await BuildFingerprint.ComputeAsync(_workspace.Root, CancellationToken.None)).Keys.Select(k => k.Replace('\\', '/')).ToList();

        Assert.DoesNotContain(keys, k => k.Contains("target/", StringComparison.Ordinal));
        Assert.DoesNotContain(keys, k => k.Contains("app/build/", StringComparison.Ordinal));
        Assert.DoesNotContain(keys, k => k.Contains(".gradle/", StringComparison.Ordinal));
        Assert.Contains(keys, k => k.EndsWith("docs/build/build.gradle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AChangedWrapperJarShowsInTheDifferences()
    {
        _workspace.Write("gradle/wrapper/gradle-wrapper.jar", [1]);
        var trusted = await BuildFingerprint.ComputeAsync(_workspace.Root, CancellationToken.None);
        _workspace.Write("gradle/wrapper/gradle-wrapper.jar", [2]);
        var current = await BuildFingerprint.ComputeAsync(_workspace.Root, CancellationToken.None);

        var change = Assert.Single(BuildFingerprint.Differences(trusted, current));

        Assert.Contains("gradle-wrapper.jar (changed)", change, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("target", "pom.xml", true)]
    [InlineData("target", "build.gradle", false)]
    [InlineData("build", "build.gradle.kts", true)]
    [InlineData("build", "pom.xml", false)]
    [InlineData("out", "a.iml", true)]
    [InlineData("out", "README.md", false)]
    public void JavaOutputNeedsItsBuildFileBesideIt(string folder, string sibling, bool expected)
    {
        _workspace.Text(sibling, "x");
        Directory.CreateDirectory(_workspace.PathOf(folder));

        Assert.Equal(expected, BuildFingerprint.IsJavaOutput(_workspace.PathOf(folder)));
    }
}
