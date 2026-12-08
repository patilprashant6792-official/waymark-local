using Waymark.Core.Security;

namespace Waymark.Tests.Security;

/// <summary>N22 of the Java lab: the build-output refusal names what marks the folder, not always "a build file".</summary>
public sealed class OutputMarkerTextTests
{
    [Theory]
    [InlineData("out", "an IntelliJ module file (.iml) or .idea folder")]
    [InlineData("OUT", "an IntelliJ module file (.iml) or .idea folder")]
    [InlineData("target", "a pom.xml or an sbt build")]
    [InlineData("build", "a Gradle build file")]
    [InlineData("bin", "a .NET project file")]
    [InlineData("obj", "a .NET project file")]
    [InlineData("dist", "a build file")]
    public void TheMarkerIsNamedByTheFolder(string folder, string expected) => Assert.Equal(expected, WorkspaceAccessRules.MarkerText(folder));
}
