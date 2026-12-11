using Waymark.Core.Commands;
using Waymark.Modules.Commands.Reporting;

namespace Waymark.Tests.Commands;

/// <summary>
/// A command report does not echo back what Claude wrote itself: the shell script in front of the log, the script's text and the purpose. It
/// still names what Claude has not seen: a recipe's command line, a script the owner edited, a folder other than the workspace's.
/// </summary>
public sealed class ReportLinesTests
{
    private const string Root = "/ws";
    private const string Script = "echo one\necho two";
    private const string ShellLog = "/ws $ # zsh\necho one\necho two\n# output\none\ntwo\n";

    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheEchoedScriptIsLeftOutOfWhatClaudeReads()
    {
        Assert.Equal("one\ntwo\n", ReportLines.WithoutScriptEcho(ShellLog));
    }

    [Fact]
    public void ATerminalScriptEchoIsLeftOutToo()
    {
        const string log = "/ws $ # zsh, keeps running in terminal web\nnpm run dev\n# output\nready on 3000\n";

        Assert.Equal("ready on 3000\n", ReportLines.WithoutScriptEcho(log));
    }

    [Theory]
    [InlineData("/ws $ dotnet build\nBuild succeeded.\n")]
    [InlineData("plain output\n# output\nmore\n")]
    [InlineData("/ws $ # zsh\necho cut before the marker")]
    [InlineData("")]
    public void AnyOtherLogIsReturnedAsItIs(string log)
    {
        Assert.Equal(log, ReportLines.WithoutScriptEcho(log));
    }

    [Fact]
    public void AScriptThatPrintsNothingLeavesNothing()
    {
        Assert.Equal(string.Empty, ReportLines.WithoutScriptEcho("/ws $ # bash\ntrue\n# output"));
    }

    [Fact]
    public void AShellScriptClaudeWroteIsNotEchoed()
    {
        Assert.Empty(ReportLines.About(Run(CommandTier.Shell, Script), Root));
    }

    [Fact]
    public void AScriptTheOwnerEditedIsNamed()
    {
        var run = Run(CommandTier.Shell, "echo edited\necho two") with { OriginalCommand = Script };

        Assert.Equal(["command (edited by the owner before it ran): echo edited (script continues)"], ReportLines.About(run, Root));
        Assert.True(ReportLines.EditedByOwner(run));
    }

    [Fact]
    public void ARecipeCommandLineIsShownInShortFormBecauseWaymarkBuiltIt()
    {
        var run = Run(CommandTier.Recipe, "dotnet build Waymark.slnx -v minimal", "dotnet.build");

        Assert.Equal(["command: dotnet build Waymark.slnx"], ReportLines.About(run, Root));
    }

    [Fact]
    public void TheFolderIsNamedOnlyWhenItIsNotTheWorkspaceRoot()
    {
        var inRoot = Run(CommandTier.Shell, Script);
        var below = inRoot with { WorkingDirectory = "/ws/src/App" };

        Assert.Empty(ReportLines.About(inRoot with { WorkingDirectory = "/ws/" }, Root));
        Assert.Equal(["folder: /ws/src/App"], ReportLines.About(below, Root));
        Assert.Empty(ReportLines.About(below, workspaceRoot: null));
    }

    [Fact]
    public void ALongFirstLineIsCut()
    {
        var line = ReportLines.FirstLine(new string('x', 400));

        Assert.Equal(303, line.Length);
        Assert.EndsWith("...", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AShellReportHasNeitherTheScriptNorThePurpose()
    {
        var report = RunReport.Build(Run(CommandTier.Shell, Script), ShellLog, Root, Now, 20_000);

        Assert.DoesNotContain("echo one", report, StringComparison.Ordinal);
        Assert.DoesNotContain("purpose:", report, StringComparison.Ordinal);
        Assert.DoesNotContain("command:", report, StringComparison.Ordinal);
        Assert.DoesNotContain("folder:", report, StringComparison.Ordinal);
        Assert.Contains("end of the output (2 lines):\n  one\n  two", report.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void ASuccessThatShowedAllItsOutputNeedsNoPointerToTheRest()
    {
        var report = RunReport.Build(Run(CommandTier.Shell, Script), ShellLog, Root, Now, 20_000);

        Assert.DoesNotContain("cmd_output", report, StringComparison.Ordinal);
    }

    [Fact]
    public void ASuccessWithMoreOutputThanShownPointsToTheRest()
    {
        var log = "/ws $ # zsh\nseq 100\n# output\n" + string.Join('\n', Enumerable.Range(1, 100)) + "\n";

        var report = RunReport.Build(Run(CommandTier.Shell, "seq 100"), log, Root, Now, 20_000);

        Assert.Contains("(20 of 100 lines)", report, StringComparison.Ordinal);
        Assert.Contains("More: cmd_output(runId=7) with lines, fromLine or grep.", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedRunWithMoreOutputThanShownSaysWhereToReadMore()
    {
        var log = "/ws $ # zsh\nseq 100\n# output\n" + string.Join('\n', Enumerable.Range(1, 100)) + "\n";
        var run = Run(CommandTier.Shell, "seq 100") with { Status = CommandRunStatus.Failed, ExitCode = 1 };

        var report = RunReport.Build(run, log, Root, Now, 20_000);

        Assert.Contains("(15 of 100 lines)", report, StringComparison.Ordinal);
        Assert.Contains("More: cmd_output(runId=7) with lines, fromLine or grep.", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("one\ntwo\n\n[exit code 0 - 0.2s]\n", "one\ntwo\n\n")]
    [InlineData("one\n[exit code 137 - 12.5s]", "one\n")]
    [InlineData("one\r\n[exit code -1 - 3.0s]\r\n", "one\r\n")]
    [InlineData("one\n[timedout - 300.0s]\n", "one\n")]
    [InlineData("one\n[cancelled - 4.1s]\n\n", "one\n")]
    [InlineData("[exit code 0 - 0.0s]\n", "")]
    public void TheExitCodeFooterIsLeftOut(string log, string expected)
    {
        Assert.Equal(expected, ReportLines.WithoutFooter(log));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("one\ntwo\n")]
    [InlineData("[exit code 0 - 0.2s]\nmore output after it\n")]
    [InlineData("[INFO] done - 3s]\n")]
    [InlineData("[exit code zero - 0.2s]\n")]
    [InlineData("[exit code 0 - fast]\n")]
    [InlineData("[Step 2 - 3.5s]\n")]
    [InlineData("[exit code 0 - 0.2s] trailing\n")]
    public void AnyOtherLastLineIsKept(string log)
    {
        Assert.Equal(log, ReportLines.WithoutFooter(log));
    }

    [Fact]
    public void ACommandLineOfOnlyOptionsFallsBackToItsFirstLine()
    {
        Assert.Equal("dotnet build Waymark.slnx", ReportLines.ShortForm("dotnet build /x/Waymark.slnx -v minimal"));
        Assert.Equal("--version", ReportLines.ShortForm("--version"));
    }

    private static CommandRun Run(CommandTier tier, string commandLine, string operation = "shell.run") => new(
        Id: 7,
        WorkspaceId: 1,
        WorkspaceName: "ws",
        Tier: tier,
        Operation: operation,
        Shell: tier == CommandTier.Shell ? "zsh" : null,
        CommandLine: commandLine,
        OriginalCommand: null,
        WorkingDirectory: Root,
        Purpose: "say hello",
        Status: CommandRunStatus.Succeeded,
        ExitCode: 0,
        RequestedUtc: Now,
        DecidedUtc: Now,
        StartedUtc: Now,
        EndedUtc: Now,
        Actor: "claude",
        DecidedBy: "owner",
        AskReason: null,
        Note: null,
        Risks: [],
        OutputBytes: 0,
        OutputPath: null);
}
