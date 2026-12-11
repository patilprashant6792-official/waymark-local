using Waymark.Core.Commands;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Reporting;

namespace Waymark.Tests.Commands;

/// <summary>
/// dotnet test on Microsoft.Testing.Platform (xunit v3, the MSTest runner) prints its totals as a block of lines and each failed test on a
/// "failed Name (time)" line. The report needs both parsed: a test run shows no raw output on success and only a short tail on failure.
/// </summary>
public sealed class DiagnosticsParserPlatformTests
{
    private const string Failed = """
        Running tests from /ws/tests/App.Tests/bin/Debug/net10.0/App.Tests.dll (net10.0|arm64)
        failed App.Tests.OrderTests.Adds (495ms)
          from /ws/tests/App.Tests/bin/Debug/net10.0/App.Tests.dll (net10.0|arm64)
          Assert.Equal() Failure: Values differ
            at App.Tests.OrderTests.Adds() in /ws/tests/App.Tests/OrderTests.cs:12
        failed App.Tests.GistTests.Shortens(commandLine: "java -cp m.jar Launcher (x)", gist: "java") (1s 204ms)
          from /ws/tests/App.Tests/bin/Debug/net10.0/App.Tests.dll (net10.0|arm64)
        failed App.Tests.OrderTests.Adds (495ms)
        [+4313/x2/?0] App.Tests.dll (net10.0|arm64)(23s)

        /ws/tests/App.Tests/bin/Debug/net10.0/App.Tests.dll (net10.0|arm64) failed with 2 error(s) (25s 397ms)
        Exit code: 2

        Test run summary: Failed!
          total: 4387
          failed: 2
          succeeded: 4380
          skipped: 5
          duration: 26s 267ms
        Test run completed with non-success exit code: 2 (see: https://aka.ms/testingplatform/exitcodes)
        """;

    private const string Passed = """
        Running tests from /ws/tests/App.Tests/bin/Debug/net10.0/App.Tests.dll (net10.0|arm64)
        [+4260/x0/?0] App.Tests.dll (net10.0|arm64)(23s)

        Test run summary: Passed! - /ws/tests/App.Tests/bin/Debug/net10.0/App.Tests.dll (net10.0|arm64)
          total: 4260
          failed: 0
          succeeded: 4260
          skipped: 0
          duration: 24s 101ms
        """;

    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheTotalsOfAPlatformRunAreRead()
    {
        var summary = DiagnosticsParser.ParseTests(Passed);

        Assert.NotNull(summary);
        Assert.Equal((4260, 0, 0, 4260), (summary.Passed, summary.Failed, summary.Skipped, summary.Total));
        Assert.Empty(summary.FailedTests);
    }

    [Fact]
    public void FailedTestsAreNamedOnceWithTheirArguments()
    {
        var summary = DiagnosticsParser.ParseTests(Failed);

        Assert.NotNull(summary);
        Assert.Equal((4380, 2, 5, 4387), (summary.Passed, summary.Failed, summary.Skipped, summary.Total));
        Assert.Equal(
            ["App.Tests.OrderTests.Adds", "App.Tests.GistTests.Shortens(commandLine: \"java -cp m.jar Launcher (x)\", gist: \"java\")"],
            summary.FailedTests);
    }

    [Fact]
    public void SeveralTestRunsAreSummedUp()
    {
        var summary = DiagnosticsParser.ParseTests(Passed + "\n" + Failed);

        Assert.NotNull(summary);
        Assert.Equal((8640, 2, 5, 8647), (summary.Passed, summary.Failed, summary.Skipped, summary.Total));
    }

    [Fact]
    public void TheVsTestTotalsLineStillWins()
    {
        var summary = DiagnosticsParser.ParseTests("Passed!  - Failed:     0, Passed:    12, Skipped:     1, Total:    13, Duration: 2 s - App.Tests.dll (net10.0)\n");

        Assert.NotNull(summary);
        Assert.Equal((12, 0, 1, 13), (summary.Passed, summary.Failed, summary.Skipped, summary.Total));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Build succeeded.\n  total: 3\n  failed: 1\n")]
    [InlineData("Test run summary: Passed!\nno counts follow\n  total: 3\n")]
    public void OutputWithoutASummaryBlockHasNoTotals(string output)
    {
        Assert.Null(DiagnosticsParser.ParseTests(output));
    }

    [Fact]
    public void APassedPlatformRunIsReportedByItsTotalsAlone()
    {
        var report = RunReport.Build(Run(CommandRunStatus.Succeeded, 0), Passed, "/ws", Now, 50_000).ReplaceLineEndings("\n");

        Assert.Contains("tests: 4260 passed, 0 failed, 0 skipped, 4260 total", report, StringComparison.Ordinal);
        Assert.DoesNotContain("end of the output", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Running tests from", report, StringComparison.Ordinal);
        Assert.EndsWith("More: cmd_output(runId=7) with lines, fromLine or grep.", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedPlatformRunNamesItsFailedTestsBeforeTheTail()
    {
        var report = RunReport.Build(Run(CommandRunStatus.Failed, 2), Failed, "/ws", Now, 50_000).ReplaceLineEndings("\n");

        Assert.Contains("tests: 4380 passed, 2 failed, 5 skipped, 4387 total\n  failed: App.Tests.OrderTests.Adds\n  failed: App.Tests.GistTests.Shortens(", report, StringComparison.Ordinal);
        Assert.Contains("end of the output (15 of 20 lines):", report, StringComparison.Ordinal);
        Assert.EndsWith("More: cmd_output(runId=7) with lines, fromLine or grep.", report, StringComparison.Ordinal);
    }

    private static CommandRun Run(CommandRunStatus status, int exitCode) =>
        new(7, 1, "ws", CommandTier.Recipe, "dotnet.test", null, "dotnet test --solution /ws/App.slnx --no-build -v minimal", null, "/ws", "p", status, exitCode,
            Now, Now, Now, Now.AddSeconds(26), "claude", null, null, null, [], 0, null);
}
