using Waymark.Core.Commands;
using Waymark.Host.Ui;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

/// <summary>A line offers Stop while its command waits for its turn or runs, and never once it ended, while it waits for the owner, or without a command.</summary>
public sealed class LineStopTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 30, 0, TimeSpan.Zero);

    private static LineItem Line(CommandRun? run, long? callId = null, LineVerdict verdict = LineVerdict.Passed) =>
        new($"r{run?.Id ?? 0}", Now, verdict, "cmd_project", "ws", string.Empty, null, null, callId, run, 0, null, "Check the tests", null);

    [Theory]
    [InlineData(CommandRunStatus.Queued)]
    [InlineData(CommandRunStatus.Running)]
    public void AQueuedOrRunningCommandCanBeStopped(CommandRunStatus status) =>
        Assert.True(LineView.CanStop(Line(FakeCommandRuns.Run(3, status, Now))));

    [Theory]
    [InlineData(CommandRunStatus.WaitingApproval)]
    [InlineData(CommandRunStatus.Succeeded)]
    [InlineData(CommandRunStatus.Failed)]
    [InlineData(CommandRunStatus.Denied)]
    [InlineData(CommandRunStatus.TimedOut)]
    [InlineData(CommandRunStatus.Cancelled)]
    public void ACommandThatWaitsForTheOwnerOrEndedHasNoStop(CommandRunStatus status) =>
        Assert.False(LineView.CanStop(Line(FakeCommandRuns.Run(3, status, Now))));

    [Fact]
    public void ACallWithoutACommandHasNoStop() =>
        Assert.False(LineView.CanStop(Line(null, verdict: LineVerdict.Running)));

    [Fact]
    public void AProgramInATerminalCanBeStoppedAfterItsCallCameBack()
    {
        // The call that started it returned long ago (it has a stored call id), but the program still runs in its terminal.
        var line = Line(FakeCommandRuns.Run(7, CommandRunStatus.Running, Now, terminalId: 2), callId: 41);

        Assert.Equal(LinePhase.Done, LineView.Phase(line));
        Assert.True(LineView.CanStop(line));
    }

    [Fact]
    public void ARunningCommandOnItsWayIsProcessingAndCanBeStopped()
    {
        var line = Line(FakeCommandRuns.Run(3, CommandRunStatus.Running, Now, decidedBy: "owner"), verdict: LineVerdict.Approved);

        Assert.Equal(LinePhase.Processing, LineView.Phase(line));
        Assert.True(LineView.CanStop(line));
        Assert.Null(LineView.Took(line, LinePhase.Processing));
    }

    [Fact]
    public void ALineIsRequired() =>
        Assert.Throws<ArgumentNullException>(() => LineView.CanStop(null!));
}
