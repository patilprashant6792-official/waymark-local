using Waymark.Core.Commands;

namespace Waymark.Tests.Commands;

/// <summary>A command line Waymark built is shown by the words that say what it does.</summary>
public sealed class CommandWordsTests
{
    [Theory]
    [InlineData("git --no-pager -c core.fsmonitor=false -c core.quotepath=false status --short --branch", "git status")]
    [InlineData("git --no-pager -c core.fsmonitor=false diff --no-ext-diff --stat -- src/Waymark.Host/Ui", "git diff Ui")]
    [InlineData("dotnet build /Users/me/waymark/Waymark.slnx -v minimal -nodeReuse:false -p:UseSharedCompilation=false -tl:off", "dotnet build Waymark.slnx")]
    [InlineData("java -cp m.jar Launcher -B verify", "java m.jar Launcher")]
    public void OptionsGoAndPathsKeepTheirLastPart(string commandLine, string gist)
    {
        Assert.Equal(gist, CommandWords.Gist(commandLine));
    }

    [Fact]
    public void AtMostFiveWordsAreKept()
    {
        Assert.Equal("dotnet test a b c", CommandWords.Gist("dotnet test a b c d e f"));
    }

    [Fact]
    public void OnlyTheFirstLineCounts()
    {
        Assert.Equal("echo one", CommandWords.Gist("echo one\necho two"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("--version")]
    [InlineData("-v minimal KEY=value")]
    public void NothingButOptionsGivesNothing(string commandLine)
    {
        Assert.Equal(string.Empty, CommandWords.Gist(commandLine));
    }
}
