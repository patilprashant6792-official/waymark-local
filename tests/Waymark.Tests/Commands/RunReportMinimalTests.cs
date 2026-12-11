using Waymark.Core.Commands;
using Waymark.Core.Text;
using Waymark.Modules.Commands.Reporting;
using Waymark.Tests.Support;

namespace Waymark.Tests.Commands;

/// <summary>
/// A command report is minimal by default: the state first, the parsed errors and test totals, and only a short tail of the raw output, with one
/// line on how to read more whenever something was left out. Never the whole output.
/// </summary>
public sealed class RunReportMinimalTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    private const string More = "More: cmd_output(runId=7) with lines, fromLine or grep.";
    private readonly TempDirectory _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void ASuccessWithoutAParsedSummaryShowsFiveLinesAndPointsToTheRest()
    {
        var report = Build(Run("dotnet.build"), Numbered(100));

        Assert.StartsWith("✅ Run #7 dotnet.build succeeded (exit code 0)", report, StringComparison.Ordinal);
        Assert.Contains("end of the output (5 of 100 lines):\n  line 96\n  line 97\n  line 98\n  line 99\n  line 100", report, StringComparison.Ordinal);
        Assert.DoesNotContain("line 95", report, StringComparison.Ordinal);
        Assert.EndsWith(More, report, StringComparison.Ordinal);
    }

    [Fact]
    public void ASuccessThatFitsInTheTailShowsAllOfItAndNoPointer()
    {
        var report = Build(Run("dotnet.build"), Numbered(4));

        Assert.Contains("end of the output (4 lines):", report, StringComparison.Ordinal);
        Assert.DoesNotContain("cmd_output", report, StringComparison.Ordinal);
    }

    [Fact]
    public void ASuccessWithAParsedSummaryShowsNoRawOutput()
    {
        var output = Numbered(50) + "[INFO] Results:\n[INFO] Tests run: 5, Failures: 0, Errors: 0, Skipped: 1\n";

        var report = Build(Run("java.test"), output);

        Assert.Contains("tests: 4 passed, 0 failed, 1 skipped, 5 total", report, StringComparison.Ordinal);
        Assert.DoesNotContain("end of the output", report, StringComparison.Ordinal);
        Assert.DoesNotContain("line 50", report, StringComparison.Ordinal);
        Assert.EndsWith(More, report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("git.read", CommandTier.Recipe)]
    [InlineData("dotnet.list", CommandTier.Recipe)]
    [InlineData("shell.run", CommandTier.Shell)]
    public void WhenTheOutputIsTheAnswerTwentyLinesAreShown(string operation, CommandTier tier)
    {
        var report = Build(Run(operation, tier: tier), Numbered(50));

        Assert.Contains("end of the output (20 of 50 lines):", report, StringComparison.Ordinal);
        Assert.Contains("  line 31\n", report, StringComparison.Ordinal);
        Assert.DoesNotContain("line 30\n", report, StringComparison.Ordinal);
        Assert.EndsWith(More, report, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailureWithNothingParsedShowsFifteenLines()
    {
        var report = Build(Run("dotnet.restore", CommandRunStatus.Failed, exitCode: 1), Numbered(100));

        Assert.StartsWith("❌ Run #7 dotnet.restore failed (exit code 1)", report, StringComparison.Ordinal);
        Assert.Contains("end of the output (15 of 100 lines):\n  line 86\n", report, StringComparison.Ordinal);
        Assert.DoesNotContain("line 85", report, StringComparison.Ordinal);
        Assert.EndsWith(More, report, StringComparison.Ordinal);
        Assert.DoesNotContain("Fix the errors above", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailureListsItsParsedErrorsThenAShortTail()
    {
        var output = Numbered(40) + $"[ERROR] {Path.Combine(_folder.Root, "src", "A.java")}:[3,1] cannot find symbol\n";

        var report = Build(Run("java.build", CommandRunStatus.Failed, exitCode: 1), output);

        var errors = report.IndexOf("errors (1):", StringComparison.Ordinal);
        var tail = report.IndexOf("end of the output (15 of 41 lines):", StringComparison.Ordinal);
        Assert.True(errors > 0 && tail > errors, "The parsed errors come before the tail.");
        Assert.Contains("cannot find symbol", report, StringComparison.Ordinal);
        Assert.EndsWith("Fix the errors above, then run the same action again. " + More, report, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailureThatShowedEverythingNeedsNoPointer()
    {
        var report = Build(Run("dotnet.restore", CommandRunStatus.Failed, exitCode: 1), Numbered(3));

        Assert.Contains("end of the output (3 lines):", report, StringComparison.Ordinal);
        Assert.DoesNotContain("cmd_output", report, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunningCommandSaysSoFirstAndShowsFiveLines()
    {
        var report = Build(Run("dotnet.build", CommandRunStatus.Running, exitCode: null) with { EndedUtc = null }, Numbered(30));

        Assert.StartsWith("🔄 Run #7 dotnet.build is running", report, StringComparison.Ordinal);
        Assert.Contains("The command is still going.", report, StringComparison.Ordinal);
        Assert.Contains("last output so far (5 of 30 lines):\n  line 26\n", report, StringComparison.Ordinal);
        Assert.DoesNotContain("line 25", report, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunningCommandWithNoOutputSaysSo()
    {
        var report = Build(Run("dotnet.build", CommandRunStatus.Running, exitCode: null) with { EndedUtc = null }, string.Empty);

        Assert.EndsWith("(no output yet)", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AWaitingCommandSaysNothingHasRunAndShowsNoOutput()
    {
        var report = Build(Run("dotnet.test", CommandRunStatus.WaitingApproval, exitCode: null) with { StartedUtc = null, EndedUtc = null }, string.Empty);

        Assert.StartsWith("⏳ Run #7 dotnet.test waits for the owner's approval", report, StringComparison.Ordinal);
        Assert.Contains("Nothing has run.", report, StringComparison.Ordinal);
        Assert.DoesNotContain("output", report.Replace("cmd_output", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void ADeniedCommandShowsOnlyItsState()
    {
        var report = Build(Run("dotnet.test", CommandRunStatus.Denied, exitCode: null), Numbered(10));

        Assert.StartsWith("⛔ Run #7 dotnet.test was not allowed", report, StringComparison.Ordinal);
        Assert.DoesNotContain("line 10", report, StringComparison.Ordinal);
    }

    [Fact]
    public void TheExitCodeFooterIsDroppedBecauseTheFirstLineSaysIt()
    {
        var report = Build(Run("dotnet.build"), "Build succeeded.\n    0 Warning(s)\n    0 Error(s)\n\n[exit code 0 - 1.2s]\n");

        Assert.DoesNotContain("[exit code", report, StringComparison.Ordinal);
        Assert.Contains("end of the output (3 lines):\n  Build succeeded.\n      0 Warning(s)\n      0 Error(s)", report, StringComparison.Ordinal);
        Assert.DoesNotContain("cmd_output", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AVeryLongLineIsCutToTheWidthCodeGrepUses()
    {
        var report = Build(Run("dotnet.build"), "short\n" + new string('x', 5000) + "\n");

        Assert.Contains("  " + new string('x', LineCut.DefaultChars) + LineCut.Ellipsis, report, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', LineCut.DefaultChars + 1), report, StringComparison.Ordinal);
        Assert.Equal(240, ReportLimits.LineChars);
    }

    [Fact]
    public void ARecipeCommandLineIsShownInShortForm()
    {
        var run = Run("dotnet.build") with { CommandLine = "dotnet build /Users/me/waymark/Waymark.slnx -v minimal -nodeReuse:false -p:UseSharedCompilation=false -tl:off -clp:ForceConsoleColor" };

        var report = Build(run, Numbered(2));

        Assert.Contains("\ncommand: dotnet build Waymark.slnx\n", report, StringComparison.Ordinal);
        Assert.DoesNotContain("nodeReuse", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dotnet.build", CommandTier.Recipe, false, false, ReportLimits.TailOnSuccess)]
    [InlineData("dotnet.build", CommandTier.Recipe, false, true, 0)]
    [InlineData("git.read", CommandTier.Recipe, false, false, ReportLimits.TailWhenOutputIsTheAnswer)]
    [InlineData("git.read", CommandTier.Recipe, false, true, 0)]
    [InlineData("git.commit", CommandTier.Recipe, false, false, ReportLimits.TailOnSuccess)]
    [InlineData("shell.run", CommandTier.Shell, false, false, ReportLimits.TailWhenOutputIsTheAnswer)]
    [InlineData("not.in.the.catalog", CommandTier.Recipe, false, false, ReportLimits.TailOnSuccess)]
    [InlineData("dotnet.build", CommandTier.Recipe, true, false, ReportLimits.TailOnFailure)]
    [InlineData("dotnet.build", CommandTier.Recipe, true, true, ReportLimits.TailOnFailure)]
    [InlineData("shell.run", CommandTier.Shell, true, false, ReportLimits.TailOnFailure)]
    public void TheTailFollowsTheStateAndWhatWasParsed(string operation, CommandTier tier, bool failed, bool parsed, int expected)
    {
        Assert.Equal(expected, RunReport.TailLines(Run(operation, tier: tier), failed, parsed));
    }

    [Fact]
    public void TheDefaultsAreSmall()
    {
        Assert.Equal(5, ReportLimits.TailOnSuccess);
        Assert.Equal(20, ReportLimits.TailWhenOutputIsTheAnswer);
        Assert.Equal(15, ReportLimits.TailOnFailure);
        Assert.Equal(5, ReportLimits.TailWhileRunning);
        Assert.Equal(15, ReportLimits.TailWhileStarting);
    }

    private string Build(CommandRun run, string output) =>
        RunReport.Build(run with { WorkingDirectory = _folder.Root }, output, _folder.Root, Now, 50_000).ReplaceLineEndings("\n");

    private static string Numbered(int lines) => string.Concat(Enumerable.Range(1, lines).Select(i => $"line {i}\n"));

    private static CommandRun Run(string operation, CommandRunStatus status = CommandRunStatus.Succeeded, int? exitCode = 0, CommandTier tier = CommandTier.Recipe) => new(
        Id: 7,
        WorkspaceId: 1,
        WorkspaceName: "ws",
        Tier: tier,
        Operation: operation,
        Shell: tier == CommandTier.Shell ? "zsh" : null,
        CommandLine: tier == CommandTier.Shell ? "echo hi" : "tool run",
        OriginalCommand: null,
        WorkingDirectory: "/ws",
        Purpose: "p",
        Status: status,
        ExitCode: exitCode,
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
