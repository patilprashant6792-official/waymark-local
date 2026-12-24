using Waymark.Core.Commands;
using Waymark.Host.Ui;
using Waymark.Tests.Support;
using TerminalModel = Waymark.Core.Commands.Terminal;

namespace Waymark.Tests.Ui;

public sealed class HomeFactsTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 12, 7, 0, TimeSpan.Zero);

    private static DateTimeOffset Slot(int slotsAgo) => new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero).AddMinutes(-15 * slotsAgo);

    private static TerminalModel Lane(long id, TerminalState state, DateTimeOffset? started, DateTimeOffset? ended = null, long? currentRun = null, long? lastRun = null) =>
        new(id, 1, "ws", "web" + id, "/ws", state, currentRun, lastRun, "node.run", "npm run dev", [], [], null, null, null, null, null, null, null,
            started, null, ended, null, null, null, Now.AddHours(-2), Now);

    private static TerminalInfo Info(TerminalModel terminal) => new(terminal, 0, null, 0, null, 0);

    private static LineItem At(DateTimeOffset at, CommandRun? run = null, TerminalNotice? notice = null) =>
        new("k", at, notice is null ? LineVerdict.Passed : LineVerdict.Notice, "cmd_project", "ws", "why", null, null, 1, run, 0, null, null, notice);

    [Fact]
    public void TheSessionReachesBackThroughSlotsWithoutAGap()
    {
        Assert.Equal(Slot(2), HomeFactsService.SessionStart([Slot(0), Slot(1), Slot(2), Slot(4)], Now));
        Assert.Equal(Slot(1), HomeFactsService.SessionStart([Slot(1), Slot(1)], Now));
    }

    [Fact]
    public void NoSessionWhenTheNewestCallIsOlderThanTheSlotBefore()
    {
        Assert.Null(HomeFactsService.SessionStart([Slot(2), Slot(3)], Now));
        Assert.Null(HomeFactsService.SessionStart([], Now));
    }

    [Theory]
    [InlineData("stdio:claude-code", "claude-code")]
    [InlineData("stdio:", null)]
    [InlineData("oauth-client-1", null)]
    public void LocalClientsAreNamedFromTheirActor(string actor, string? name) =>
        Assert.Equal(name, HomeFactsService.LocalClientName(actor));

    [Theory]
    [InlineData(false, "Claude", "waiting for Claude's next call")]
    [InlineData(false, "claude-code", "waiting for claude-code's next call")]
    [InlineData(false, HomeFactsService.UnknownClient, "waiting for your AI app's next call")]
    [InlineData(true, "Claude", "paused: every call is refused at the line")]
    [InlineData(true, "claude-code", "paused: every call is refused at the line")]
    public void TheHeadOfTheNewestPageSaysWhatTheLineWaitsFor(bool paused, string client, string text) =>
        Assert.Equal(text, HomeFactsService.NowText(paused, client));

    [Theory]
    [InlineData("Claude", "why it asked")]
    [InlineData("claude", "why it asked")]
    [InlineData("claude-code", "claude-code · why it asked")]
    [InlineData(HomeFactsService.UnknownClient, "your AI app · why it asked")]
    public void TheHeadOfAnEarlierPageNamesTheClientOnlyWhenItIsNotClaude(string client, string text) =>
        Assert.Equal(text, HomeFactsService.AskedText(client));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void TheHeadNeedsAClientName(string? client)
    {
        Assert.ThrowsAny<ArgumentException>(() => HomeFactsService.NowText(false, client!));
        Assert.ThrowsAny<ArgumentException>(() => HomeFactsService.AskedText(client!));
    }

    [Fact]
    public void LanesAreRunningTerminalsThenCrashedOnesAtMostFour()
    {
        var live = Enumerable.Range(1, 3).Select(i => Info(Lane(i, TerminalState.Ready, Now.AddHours(-1)))).ToList();
        var crashed = new[] { Info(Lane(8, TerminalState.Crashed, Now.AddHours(-1), Now)), Info(Lane(9, TerminalState.Crashed, Now.AddHours(-1), Now)), live[0] };

        Assert.Equal([1L, 2, 3, 8], HomeFactsService.LanesOf(live, crashed).Select(t => t.Id));
    }

    [Fact]
    public void ALaneRunsBetweenItsStartAndItsEnd()
    {
        var lane = Lane(1, TerminalState.Crashed, Now.AddMinutes(-30), Now.AddMinutes(-10));

        Assert.Equal(LaneMark.None, HomeFactsService.MarkOf(At(Now.AddMinutes(-40)), lane));
        Assert.Equal(LaneMark.Running, HomeFactsService.MarkOf(At(Now.AddMinutes(-20)), lane));
        Assert.Equal(LaneMark.None, HomeFactsService.MarkOf(At(Now.AddMinutes(-5)), lane));
        Assert.Equal(LaneMark.Running, HomeFactsService.MarkOf(At(Now), Lane(2, TerminalState.Ready, Now.AddMinutes(-1))));
    }

    [Fact]
    public void TheCommandThatStartedTheProgramMarksItsStart()
    {
        var lane = Lane(1, TerminalState.Ready, Now.AddMinutes(-30), currentRun: 5);

        Assert.Equal(LaneMark.Started, HomeFactsService.MarkOf(At(Now.AddMinutes(-31), FakeCommandRuns.Run(5, CommandRunStatus.Running, Now, terminalId: 1)), lane));
        Assert.Equal(LaneMark.None, HomeFactsService.MarkOf(At(Now.AddMinutes(-31), FakeCommandRuns.Run(5, CommandRunStatus.WaitingApproval, Now, terminalId: 1)), lane));
        Assert.Equal(LaneMark.Running, HomeFactsService.MarkOf(At(Now.AddMinutes(-1), FakeCommandRuns.Run(6, CommandRunStatus.Running, Now, terminalId: 1)), lane));
    }

    [Theory]
    [InlineData(TerminalNoticeKind.Crashed, LaneMark.Crashed)]
    [InlineData(TerminalNoticeKind.Exited, LaneMark.Ended)]
    [InlineData(TerminalNoticeKind.StoppedByOwner, LaneMark.Ended)]
    [InlineData(TerminalNoticeKind.NewErrors, LaneMark.Errors)]
    [InlineData(TerminalNoticeKind.WaitsForInput, LaneMark.Errors)]
    public void ATerminalsOwnEventsMarkItsLane(TerminalNoticeKind kind, LaneMark mark)
    {
        var lane = Lane(1, TerminalState.Crashed, Now.AddMinutes(-30), Now.AddMinutes(-10));
        var notice = new TerminalNotice(1, 1, "web1", kind, "text", 3, Now.AddMinutes(-10));

        Assert.Equal(mark, HomeFactsService.MarkOf(At(notice.AtUtc, notice: notice), lane));
        Assert.Equal(LaneMark.None, HomeFactsService.MarkOf(At(notice.AtUtc, notice: notice with { TerminalId = 2 }), lane));
    }
}
