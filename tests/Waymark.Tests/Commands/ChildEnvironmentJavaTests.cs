using Waymark.Modules.Commands.Execution;

namespace Waymark.Tests.Commands;

/// <summary>JVM option variables never reach a child process; the Java and Android home variables do; a plan's own values win.</summary>
[Collection("ProcessEnvironment")]
public sealed class ChildEnvironmentJavaTests
{
    [Theory]
    [InlineData("JAVA_TOOL_OPTIONS")]
    [InlineData("_JAVA_OPTIONS")]
    [InlineData("JDK_JAVA_OPTIONS")]
    [InlineData("JAVA_OPTS")]
    [InlineData("MAVEN_OPTS")]
    [InlineData("MAVEN_ARGS")]
    [InlineData("GRADLE_OPTS")]
    [InlineData("CLASSPATH")]
    public void DeniedVariablesAreAbsentEvenWhenSet(string name)
    {
        WithVariable(name, "-javaagent:/tmp/evil.jar", () =>
        {
            Assert.False(ChildEnvironment.Build().ContainsKey(name));
            Assert.False(ChildEnvironment.BuildForTerminal().ContainsKey(name));
        });
    }

    [Theory]
    [InlineData("ANDROID_SDK_ROOT")]
    [InlineData("GRADLE_USER_HOME")]
    [InlineData("JAVA_HOME")]
    public void JavaHomeVariablesPass(string name)
    {
        WithVariable(name, "/opt/some/where", () => Assert.Equal("/opt/some/where", ChildEnvironment.Build()[name]));
    }

    [Fact]
    public void ExtraValuesOverrideForOneShotAndTerminalRuns()
    {
        var extra = new Dictionary<string, string> { ["JAVA_HOME"] = "/jdk/21", ["QUARKUS_ANALYTICS_DISABLED"] = "true" };

        WithVariable("JAVA_HOME", "/jdk/8", () =>
        {
            Assert.Equal("/jdk/21", ChildEnvironment.Build(extra)["JAVA_HOME"]);
            Assert.Equal("/jdk/21", ChildEnvironment.BuildForTerminal(extra)["JAVA_HOME"]);
            Assert.Equal("true", ChildEnvironment.Build(extra)["QUARKUS_ANALYTICS_DISABLED"]);
        });
    }

    private static void WithVariable(string name, string value, Action test)
    {
        var before = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        try
        {
            test();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, before);
        }
    }
}
