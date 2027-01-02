using Waymark.Core.Commands;
using Waymark.Host.Ui;
using Waymark.Modules.Commands.Policy;

namespace Waymark.Tests.Ui;

public sealed class CommandApprovalTextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData(CommandPolicy.ShellAlwaysAsks)]
    public void AReasonToAskThatSaysNothingNewIsLeftOut(string? reason) =>
        Assert.Null(CommandApprovalText.AskLine(Run() with { AskReason = reason }));

    [Theory]
    [InlineData("Project or git files changed since you last approved a command: a.csproj")]
    [InlineData("Your setting for 'Build' is Ask.")]
    public void AReasonToAskThatTellsSomethingIsShownWhole(string reason) =>
        Assert.Equal(reason, CommandApprovalText.AskLine(Run() with { AskReason = reason }));

    [Fact]
    public void AMissingPurposeIsSaidNotHidden()
    {
        Assert.Equal(CommandApprovalText.NoPurpose, CommandApprovalText.Purpose(Run() with { Purpose = " " }));
        Assert.Equal("Look at something", CommandApprovalText.Purpose(Run()));
    }

    [Fact]
    public void TheKindNamesTheShellOrSaysThereIsNone()
    {
        Assert.Equal("Shell script (zsh)", CommandApprovalText.Kind(Run()));
        Assert.Contains("without a shell", CommandApprovalText.Kind(Run() with { Tier = CommandTier.Recipe }), StringComparison.Ordinal);
    }

    [Fact]
    public void ATerminalSaysWhetherClaudeMayStartItAgainWithoutAsking()
    {
        var age = TimeSpan.FromDays(7);

        Assert.Contains("asks every time", CommandApprovalText.TerminalLine(Run(), age), StringComparison.Ordinal);
        Assert.Contains("for 7 days without asking", CommandApprovalText.TerminalLine(Run() with { Tier = CommandTier.Recipe }, age), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "0 lines")]
    [InlineData("ls", "1 line")]
    [InlineData("set -e\r\ncd ~/x\r\n\r\nls", "3 lines")]
    public void LinesAreCountedAsOnTheRow(string script, string expected) =>
        Assert.Equal(expected, CommandApprovalText.Lines(script));

    [Theory]
    [InlineData(0, false)]
    [InlineData(CommandApprovalText.ShortScriptLines - 1, false)]
    [InlineData(CommandApprovalText.ShortScriptLines, true)]
    [InlineData(400, true)]
    public void OnlyALongScriptMayShrinkAndScroll(int breaks, bool expected)
    {
        Assert.Equal(expected, CommandApprovalText.IsLong("a" + string.Concat(Enumerable.Repeat("\nb", breaks))));
        Assert.Equal(expected, CommandApprovalText.IsLong("a" + string.Concat(Enumerable.Repeat("\r\nb", breaks))));
    }

    [Fact]
    public void TheCautionStillNamesKeysAndTheInternet()
    {
        Assert.Contains("user rights", CommandApprovalText.CodeCaution, StringComparison.Ordinal);
        Assert.Contains("keys", CommandApprovalText.CodeCaution, StringComparison.Ordinal);
        Assert.Contains("internet", CommandApprovalText.CodeCaution, StringComparison.Ordinal);
    }

    private static CommandRun Run() => new(
        1,
        null,
        "system",
        CommandTier.Shell,
        CommandCatalog.ShellRun,
        "zsh",
        "ls",
        null,
        "/Users/someone",
        "Look at something",
        CommandRunStatus.WaitingApproval,
        null,
        DateTimeOffset.UnixEpoch,
        null,
        null,
        null,
        "claude",
        null,
        null,
        null,
        [],
        0,
        null);
}
