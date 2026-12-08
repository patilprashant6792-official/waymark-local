using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Platform;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Policy;
using Waymark.Modules.Commands.Recipes;
using Waymark.Tests.Replace;

namespace Waymark.Tests.Commands;

/// <summary>Maven and Gradle projects written into a temporary workspace, a fake JDK and a wrapper checksum check that answers what the test says.</summary>
internal static class JavaFixtures
{
    public const string GradleWrapperProperties =
        "distributionUrl=https\\://services.gradle.org/distributions/gradle-8.10-bin.zip\ndistributionSha256Sum=5b9c5eb3f9fc2c94abaea57d90bd78747ca117ddbbf96c859d3741181a12bf2a\n";

    public const string MavenWrapperProperties =
        "wrapperVersion=3.3.2\ndistributionType=bin\ndistributionUrl=https://repo.maven.apache.org/maven2/org/apache/maven/apache-maven/3.9.9/apache-maven-3.9.9-bin.zip\n";

    public static void Text(this TempWorkspace workspace, string relative, string text) => workspace.Write(relative, System.Text.Encoding.UTF8.GetBytes(text));

    public static string Pom(string artifact, string body = "", string packaging = "jar") =>
        $"<project xmlns=\"http://maven.apache.org/POM/4.0.0\"><modelVersion>4.0.0</modelVersion><groupId>com.example</groupId><artifactId>{artifact}</artifactId>" +
        $"<version>1.0</version><packaging>{packaging}</packaging><properties><maven.compiler.release>17</maven.compiler.release></properties>{body}</project>";

    /// <summary>A Maven reactor with modules core and web, a profile 'it', the Checkstyle and Spotless plugins and a jar wrapper.</summary>
    public static void MavenMultiModule(TempWorkspace workspace)
    {
        workspace.Text("pom.xml", Pom(
            "parent",
            "<modules><module>core</module><module>web</module></modules>" +
            "<profiles><profile><id>it</id></profile></profiles>" +
            "<build><plugins><plugin><artifactId>maven-checkstyle-plugin</artifactId></plugin>" +
            "<plugin><groupId>com.diffplug.spotless</groupId><artifactId>spotless-maven-plugin</artifactId></plugin></plugins></build>",
            "pom"));
        workspace.Text("core/pom.xml", Pom("core"));
        workspace.Text("web/pom.xml", Pom("web"));
        MavenWrapper(workspace);
    }

    public static void MavenSingle(TempWorkspace workspace, string plugins = "")
    {
        workspace.Text("pom.xml", Pom("app", plugins.Length == 0 ? string.Empty : $"<build><plugins>{plugins}</plugins></build>"));
        MavenWrapper(workspace);
    }

    public static void MavenWrapper(TempWorkspace workspace)
    {
        workspace.Text(".mvn/wrapper/maven-wrapper.properties", MavenWrapperProperties);
        workspace.Write(".mvn/wrapper/maven-wrapper.jar", [1, 2, 3]);
    }

    /// <summary>A Gradle build with projects :app and :lib, Groovy DSL, the java, checkstyle and Spotless plugins and a wrapper.</summary>
    public static void GradleMultiProject(TempWorkspace workspace, bool kotlin = false)
    {
        workspace.Text(kotlin ? "settings.gradle.kts" : "settings.gradle", kotlin
            ? "rootProject.name = \"demo\"\ninclude(\":app\", \":lib\")\n"
            : "rootProject.name = 'demo'\ninclude ':app', ':lib'\n");
        workspace.Text(kotlin ? "app/build.gradle.kts" : "app/build.gradle", kotlin
            ? "plugins {\n    id(\"org.springframework.boot\") version \"3.3.0\"\n    id(\"checkstyle\")\n    kotlin(\"jvm\") version \"2.0.0\"\n}\n"
            : "plugins {\n    id 'java'\n    id 'checkstyle'\n    id 'com.diffplug.spotless' version '6.25.0'\n    id 'org.springframework.boot' version '3.3.0'\n}\ntasks.register('integrationTest', Test)\n");
        workspace.Text(kotlin ? "lib/build.gradle.kts" : "lib/build.gradle", kotlin ? "plugins { `java-library` }\n" : "plugins { id 'java-library' }\n");
        GradleWrapper(workspace);
    }

    public static void GradleWrapper(TempWorkspace workspace)
    {
        workspace.Text("gradle/wrapper/gradle-wrapper.properties", GradleWrapperProperties);
        workspace.Write("gradle/wrapper/gradle-wrapper.jar", [4, 5, 6]);
    }

    public static JdkInfo Jdk(int major = 21, string? home = null) =>
        new(home ?? Path.Combine(Path.GetTempPath(), "waymark-test-jdk-" + major), major, major + ".0.1", "Test Vendor");

    public static RecipeContext Context(TempWorkspace workspace, string optionsJson) =>
        new(workspace.Workspace, new FolderPathGuard(workspace.Workspace), RecipeOptions.Parse(optionsJson));

    public static JavaRecipes Recipes(TempWorkspace workspace, IReadOnlyList<JdkInfo>? jdks = null, bool? wrapperKnown = true) =>
        new(new ExecutableLocator(), new ProcessRunner(), new FakeChecksums(wrapperKnown), new JavaDepsCache(Path.Combine(workspace.Root, ".waymark-deps"), NullLogger<JavaDepsCache>.Instance))
        {
            FindJdks = _ => jdks ?? [Jdk(17), Jdk(21)],
            UserHome = Path.Combine(workspace.Root, ".home"),
        };

    /// <summary>Answers every wrapper check with the given value, without the network.</summary>
    internal sealed class FakeChecksums(bool? answer)
        : WrapperChecksums(new HttpClientHandler(), Path.Combine(Path.GetTempPath(), "waymark-tests-checksums"), NullLogger.Instance)
    {
        public int Calls { get; private set; }

        public override Task<bool?> IsKnownAsync(WrapperInfo wrapper, string jarSha256, string jarSha1, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer);
        }
    }
}
