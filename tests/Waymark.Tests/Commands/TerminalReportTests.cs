using Waymark.Core.Commands;
using Waymark.Core.Text;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Reporting;
using Waymark.Modules.Commands.Terminals;
using Waymark.Tests.Support;

namespace Waymark.Tests.Commands;

/// <summary>
/// Terminal reports follow the rules of every command report: the state first, a short tail (longer only while nothing says the program is up),
/// lines cut to one width, and no whole output.
/// </summary>
public sealed class TerminalReportTests
{
    private const long Megabyte = 1_048_576;
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AProgramWithNoSignThatItIsUpShowsFifteenLines()
    {
        var report = TerminalReport.Build(Run(CommandRunStatus.Running), null, null, Numbered(40), "/ws", Now, 50_000);

        Assert.StartsWith("◌ Run #7 node.run is starting in terminal 'terminal'", report, StringComparison.Ordinal);
        Assert.Contains("last output (15 of 40 lines):\n  line 26\n", report.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("line 25", report, StringComparison.Ordinal);
        Assert.Contains("Read new output: cmd_terminal(action='read', name='terminal'", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AProgramThatIsUpShowsFiveLines()
    {
        using var folder = new TempDirectory();
        var launch = new TerminalLaunch(1, "web", IsShell: false, ["READY"], [], [], null, TimeSpan.FromSeconds(30), null, null, null, ReadyOnAnyPort: false);
        var runtime = new TerminalRuntime(launch, new TerminalLog(folder.PathOf("run-7.log"), Megabyte, 2));
        try
        {
            runtime.OnText("READY\n", fromProgram: true);

            var report = TerminalReport.Build(Run(CommandRunStatus.Running), null, runtime, Numbered(40), "/ws", Now, 50_000);

            Assert.StartsWith("🟢 Run #7 node.run is up in terminal 'terminal'", report, StringComparison.Ordinal);
            Assert.Contains("last output (5 of 40 lines):\n  line 36\n", report.ReplaceLineEndings("\n"), StringComparison.Ordinal);
            Assert.DoesNotContain("line 35", report, StringComparison.Ordinal);
        }
        finally
        {
            runtime.Log.Dispose();
        }
    }

    [Fact]
    public void AShortOutputIsShownWhole()
    {
        var report = TerminalReport.Build(Run(CommandRunStatus.Running), null, null, Numbered(3), "/ws", Now, 50_000);

        Assert.Contains("last output (3 lines):", report, StringComparison.Ordinal);
    }

    [Fact]
    public void NoOutputYetSaysSo()
    {
        var report = TerminalReport.Build(Run(CommandRunStatus.Running), null, null, string.Empty, "/ws", Now, 50_000);

        Assert.Contains("(no output yet)", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEndedProgramGetsTheMinimalRunReport()
    {
        var report = TerminalReport.Build(Run(CommandRunStatus.Failed) with { ExitCode = 1 }, null, null, Numbered(100), "/ws", Now, 50_000).ReplaceLineEndings("\n");

        Assert.StartsWith("Terminal 'terminal': the program ended with an error.\n❌ Run #7 node.run failed (exit code 1)", report, StringComparison.Ordinal);
        Assert.Contains("end of the output (15 of 100 lines):", report, StringComparison.Ordinal);
        Assert.Contains("More: cmd_output(runId=7) with lines, fromLine or grep.", report, StringComparison.Ordinal);
        Assert.EndsWith("Start it again: cmd_terminal(action='rerun', name='terminal').", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Read all of it", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AProgramWaitingForApprovalShowsNoOutput()
    {
        var run = Run(CommandRunStatus.WaitingApproval) with { StartedUtc = null, EndedUtc = null };

        var report = TerminalReport.Build(run, null, null, string.Empty, "/ws", Now, 50_000);

        Assert.StartsWith("Terminal 'terminal': once approved, this keeps running until it is stopped.", report, StringComparison.Ordinal);
        Assert.Contains("Nothing has run.", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Start it again", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AVeryLongLineIsCutInTheTail()
    {
        var report = TerminalReport.Build(Run(CommandRunStatus.Running), null, null, new string('x', 9_000) + "\n", "/ws", Now, 50_000);

        Assert.Contains("  " + new string('x', LineCut.DefaultChars) + LineCut.Ellipsis, report, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', LineCut.DefaultChars + 1), report, StringComparison.Ordinal);
    }

    [Fact]
    public void AReadCutsLongLinesAndASearchCutsAroundTheMatch()
    {
        var terminal = Terminal();
        var longLine = new string('a', 2_000) + "Unhandled exception" + new string('b', 2_000);

        var read = TerminalReport.Read(terminal, null, new LogRead([new LogLine(9, longLine)], 0, 9, 1), 8, null, null, Now, 50_000, 9);
        var search = TerminalReport.Read(terminal, null, new LogRead([], 0, 9, 1), 0, new LogRead([new LogLine(9, longLine)], 0, 9, 1), "exception", Now, 50_000, 9);

        Assert.Contains("     9 | " + new string('a', LineCut.DefaultChars) + LineCut.Ellipsis, read, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", read, StringComparison.Ordinal);
        var hit = search.ReplaceLineEndings("\n").Split('\n').Single(l => l.StartsWith("     9 | ", StringComparison.Ordinal));
        Assert.Contains("Unhandled exception", hit, StringComparison.Ordinal);
        Assert.Equal("     9 | ".Length + LineCut.DefaultChars + 2, hit.Length);
    }

    private static string Numbered(int lines) => string.Concat(Enumerable.Range(1, lines).Select(i => $"line {i}\n"));

    private static Terminal Terminal() => new(
        Id: 3,
        WorkspaceId: 1,
        WorkspaceName: "ws",
        Name: "web",
        Folder: "/ws",
        State: default,
        CurrentRunId: null,
        LastRunId: 7,
        Operation: "node.run",
        CommandLine: "npm run dev",
        Urls: [],
        Ports: [],
        Pid: null,
        PidStartUtc: null,
        Program: null,
        ExitCode: null,
        StateNote: null,
        StoppedBy: null,
        ReadyHow: null,
        StartedUtc: null,
        ReadyUtc: null,
        EndedUtc: null,
        LastOutputUtc: null,
        Approval: null,
        Launch: null,
        CreatedUtc: Now,
        UpdatedUtc: Now);

    private static CommandRun Run(CommandRunStatus status) => new(
        Id: 7,
        WorkspaceId: 1,
        WorkspaceName: "ws",
        Tier: CommandTier.Recipe,
        Operation: "node.run",
        Shell: null,
        CommandLine: "npm run dev",
        OriginalCommand: null,
        WorkingDirectory: "/ws",
        Purpose: "p",
        Status: status,
        ExitCode: null,
        RequestedUtc: Now,
        DecidedUtc: Now,
        StartedUtc: Now,
        EndedUtc: status.IsActive() ? null : Now,
        Actor: "claude",
        DecidedBy: "owner",
        AskReason: null,
        Note: null,
        Risks: [],
        OutputBytes: 0,
        OutputPath: null,
        TerminalId: 3);
}
