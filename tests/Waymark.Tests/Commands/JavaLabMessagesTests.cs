using Waymark.Core.Platform;
using Waymark.Modules.Code.Skeleton;
using Waymark.Modules.Commands.Recipes;
using Waymark.Modules.NuGet.Tools;

namespace Waymark.Tests.Commands;

/// <summary>
/// Messages from the Java lab: java_info lists one JDK per line (known 10), a failed search names no empty package (known 3), a starter with no
/// public types is not called unresolved (known 2), and code_changes_since says deletions are not listed (N24).
/// </summary>
public sealed class JavaLabMessagesTests
{
    [Fact]
    public void EveryJdkIsOnItsOwnLineLowestFirst()
    {
        var text = JavaRecipes.JdksText([JavaFixtures.Jdk(21, "/jdk/21"), JavaFixtures.Jdk(8, "/jdk/8"), JavaFixtures.Jdk(17, "/jdk/17")], "hint");

        Assert.Equal("jdks     3 found\n  8.0.1  /jdk/8\n  17.0.1  /jdk/17\n  21.0.1  /jdk/21\n", text);
        Assert.Equal("jdks     none found. hint\n", JavaRecipes.JdksText(Array.Empty<JdkInfo>(), "hint"));
    }

    [Theory]
    [InlineData(null, null, "The Maven Central search service did not answer.", "The package lookup failed: The Maven Central search service did not answer.")]
    [InlineData("", "1.0", "offline.", "The package lookup failed: offline.")]
    public void AFailedSearchNamesNoEmptyPackage(string? id, string? version, string reason, string start)
    {
        var message = PackageTools.LoadFailureMessage(id, version, reason);

        Assert.StartsWith(start, message, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not resolve :", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AStarterWithNoPublicTypesIsFoundNotUnresolved()
    {
        var message = PackageTools.LoadFailureMessage(
            "org.springframework.boot:spring-boot-starter-web", "4.2.0", "'org.springframework.boot:spring-boot-starter-web' 4.2.0 exposes no public Java types.");

        Assert.StartsWith("Found 'org.springframework.boot:spring-boot-starter-web' version '4.2.0', but ", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not resolve", message, StringComparison.Ordinal);
        Assert.Contains("packages it depends on", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOrdinaryFailureStillSaysCouldNotResolveWithTheVersion()
    {
        var message = PackageTools.LoadFailureMessage("com.acme:gone", null, "Not found on Maven Central.");

        Assert.StartsWith("Could not resolve 'com.acme:gone' version 'latest': Not found on Maven Central.", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChangesSinceSaysDeletionsAreNotListedAndWhereToSeeThem()
    {
        Assert.Contains("Deleted files are not listed", SkeletonService.DeletionsNote, StringComparison.Ordinal);
        Assert.Contains("cmd_git status", SkeletonService.DeletionsNote, StringComparison.Ordinal);
    }
}
