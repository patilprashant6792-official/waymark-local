using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Audit;
using Waymark.Core.Calls;
using Waymark.Core.Commands;
using Waymark.Core.LiveFeed;
using Waymark.Data.Stores;
using Waymark.Host.Ui;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

/// <summary>
/// A command that takes long is one line from its start to its end: pinned while it goes on, however many calls come after it, and among the calls
/// where it ended. The calls that wait for it have no line.
/// </summary>
public sealed class LineLongCallsTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Harness(TestDatabase Db, AuditStore Audit, FakeCommandRuns Runs, LiveActivity Activity, StepClock Clock, LineService Lines) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private async Task<Harness> CreateAsync()
    {
        var db = await TestDatabase.CreateAsync(_ct);
        var audit = new AuditStore(db.Connections, db.Writes, NullLogger<AuditStore>.Instance);
        var runs = new FakeCommandRuns();
        var clock = new StepClock(Now);
        var activity = new LiveActivity(clock);
        return new Harness(db, audit, runs, activity, clock, new LineService(audit, runs, new FakeNoticeFeed(), clock, activity));
    }

    private static DateTimeOffset Ago(int seconds) => Now.AddSeconds(-seconds);

    private static CommandRun Run(long id, CommandRunStatus status, int requested, int? ended = null, string? decidedBy = null, long? terminal = null, string actor = "claude") =>
        FakeCommandRuns.Run(id, status, Ago(requested), decidedBy, terminalId: terminal) with { StartedUtc = Ago(requested), EndedUtc = ended is { } at ? Ago(at) : null, Actor = actor };

    private Task<long> CallAsync(Harness h, string tool, int ago, long? run = null, AuditOutcome outcome = AuditOutcome.Ok, string actor = "claude", int? hidden = null) =>
        h.Audit.AppendToolCallAsync(new AuditEntry(Ago(ago), AuditCategory.Tool, actor, tool, "ws", null, 20, 400, outcome, null, 100, "why", hidden, hidden is null ? null : "jwt", RunId: run), null, _ct);

    private Task<LinePage> LoadAsync(Harness h, LineFilter filter = LineFilter.All, int limit = 20, WatchedLine? watched = null) => h.Lines.LoadAsync(filter, limit, _ct, watched);

    private static string[] Tools(IEnumerable<LineItem> items) => [.. items.Select(item => item.Tool)];

    [Theory]
    [InlineData(LineFilter.All)]
    [InlineData(LineFilter.Commands)]
    public async Task ALongCommandIsPinnedWithItsOwnCallHoweverOldThatIs(LineFilter filter)
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(Run(3, CommandRunStatus.Running, 300));
        var call = await CallAsync(h, "cmd_project", 270, 3);
        for (var i = 0; i < 8; i++)
        {
            await CallAsync(h, "cmd_git", 200 - i);
        }

        var page = await LoadAsync(h, filter, 5);

        var line = Assert.Single(page.AtWork.Items);
        Assert.Equal(("r3", call, "cmd_project"), (line.Key, line.CallId, line.Tool));
        Assert.Equal((LinePhase.Processing, LineView.RunningGate, true), (LineView.Phase(line), LineView.Gate(line, LineView.Phase(line)), LineView.CanStop(line)));
        Assert.Equal((5, true, 0), (page.Items.Count, page.HasOlder, page.AtWork.More));
        Assert.DoesNotContain(page.Items, item => item.Key == "r3");
        // On a page that holds its call it is pinned as well, not shown twice.
        var whole = await LoadAsync(h, filter);
        Assert.Equal((1, 8), (whole.AtWork.Items.Count, whole.Items.Count));
    }

    [Fact]
    public async Task OnceItEndsItSettlesWhereItEndedAlsoWhenItsCallIsOlderThanThePage()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(Run(3, CommandRunStatus.Succeeded, 300, ended: 50));
        await CallAsync(h, "cmd_project", 270, 3);
        await CallAsync(h, "code_read", 100);
        await CallAsync(h, "code_grep", 60);
        await CallAsync(h, "code_method", 40);

        foreach (var limit in new[] { 3, 20 })
        {
            var page = await LoadAsync(h, limit: limit);
            Assert.Empty(page.AtWork.Items);
            Assert.Equal(new[] { "code_method", "cmd_project", "code_grep", "code_read" }.Take(limit), Tools(page.Items));
            Assert.Equal((Ago(50), Ago(270)), (page.Items[1].AtUtc, page.Items[1].WhenUtc));
            Assert.Equal(limit == 3, page.HasOlder);
        }

        // It ended before this page's time: it belongs to an earlier page.
        Assert.Equal(["code_method"], Tools((await LoadAsync(h, limit: 1)).Items));
    }

    [Fact]
    public async Task TheCallsThatWaitForItHaveNoLineButAFailedWaitDoes()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(Run(3, CommandRunStatus.Running, 100));
        await CallAsync(h, "cmd_project", 90, 3);
        await CallAsync(h, "cmd_wait", 60);
        await CallAsync(h, "cmd_wait", 30, hidden: 1);
        await CallAsync(h, "cmd_output", 20);
        await CallAsync(h, "cmd_wait", 10, outcome: AuditOutcome.Error);
        using var waiting = h.Activity.BeginCall("cmd_wait", null, null, null, "claude");
        h.Clock.Advance(TimeSpan.FromSeconds(30));

        foreach (var filter in new[] { LineFilter.All, LineFilter.Commands })
        {
            var page = await LoadAsync(h, filter);
            Assert.Equal(["cmd_project"], Tools(page.AtWork.Items));
            Assert.Equal(["cmd_wait", "cmd_output"], Tools(page.Items));
            Assert.Equal(LineVerdict.Failed, page.Items[0].Verdict);
        }

        // A secret that was hidden counts wherever it was.
        Assert.Equal(["cmd_wait"], Tools((await LoadAsync(h, LineFilter.Secrets)).Items));
    }

    [Fact]
    public async Task AQuickCommandStaysAmongTheCallsAndThePageLearnsWhenItIsDue()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(Run(3, CommandRunStatus.Running, 2));
        await CallAsync(h, "cmd_project", 1, 3);
        using var call = h.Activity.BeginCall("pkg_search", "Find it", null, null, "claude");

        var early = await LoadAsync(h);
        Assert.Empty(early.AtWork.Items);
        Assert.Equal(2, early.Items.Count);
        Assert.Equal(Ago(2) + LinePins.After, early.NextPinUtc);

        h.Clock.Advance(LinePins.After - TimeSpan.FromSeconds(2));
        var first = await LoadAsync(h);
        Assert.Equal(["cmd_project"], Tools(first.AtWork.Items));
        Assert.Equal(Now + LinePins.After, first.NextPinUtc);

        // Any call that takes long, not only a command.
        h.Clock.Advance(TimeSpan.FromSeconds(2));
        var both = await LoadAsync(h);
        Assert.Equal(["cmd_project", "pkg_search"], Tools(both.AtWork.Items));
        Assert.Empty(both.Items);
        Assert.Null(both.NextPinUtc);
        Assert.Equal(["pkg_search"], Tools((await LoadAsync(h, LineFilter.Packages)).AtWork.Items));
    }

    [Fact]
    public async Task WhatWaitsForTheOwnerIsPinnedAtOnceAndStaysWhenItIsApproved()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(Run(3, CommandRunStatus.WaitingApproval, 0));
        var held = await LoadAsync(h);
        Assert.Equal(("r3", LineVerdict.Held, 1), (Assert.Single(held.AtWork.Items).Key, held.AtWork.Items[0].Verdict, held.HeldCount));

        h.Clock.Advance(TimeSpan.FromSeconds(60));
        h.Runs.Runs[0] = Run(3, CommandRunStatus.Queued, 0, decidedBy: "owner") with { StartedUtc = null };
        Assert.Equal(LineVerdict.Approved, Assert.Single((await LoadAsync(h)).AtWork.Items).Verdict);

        // The other families do not show commands.
        Assert.Empty((await LoadAsync(h, LineFilter.Code)).AtWork.Items);
    }

    [Fact]
    public async Task ProgramsInATerminalAndAgentsCommandsAreNotPinned()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(Run(3, CommandRunStatus.Running, 300, terminal: 7));
        h.Runs.Runs.Add(Run(4, CommandRunStatus.Running, 300, actor: "agent:curator"));
        h.Runs.Runs.Add(Run(5, CommandRunStatus.Cancelled, 300, ended: 5, terminal: 8));
        await CallAsync(h, "cmd_project", 290, 3);
        await CallAsync(h, "cmd_project", 280, 4, actor: "agent:curator");
        await CallAsync(h, "cmd_shell", 270, 5);

        var page = await LoadAsync(h);

        Assert.Empty(page.AtWork.Items);
        Assert.Null(page.NextPinUtc);
        Assert.Equal(["r5", "r3"], page.Items.Select(item => item.Key));
        Assert.Equal((LinePhase.Done, Ago(270)), (LineView.Phase(page.Items[1]), page.Items[0].AtUtc));
    }

    [Fact]
    public async Task AProgramThatIsNotUpYetIsPinnedWhileItsCallWaitsForIt()
    {
        await using var h = await CreateAsync();
        using var running = h.Activity.BeginCall("cmd_project", "Run the app", "ws", null, "claude");
        using (CallFacts.Begin(running.AttachRun))
        {
            CallFacts.SetRunId(3);
        }

        h.Runs.Runs.Add(Run(3, CommandRunStatus.Running, 0, terminal: 7));
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal("r3", Assert.Single((await LoadAsync(h)).AtWork.Items).Key);
    }

    [Fact]
    public async Task ACommandWhoseCallIsNotStoredIsStillPinned()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(Run(3, CommandRunStatus.Running, 30));

        var line = Assert.Single((await LoadAsync(h)).AtWork.Items);

        Assert.Equal(("r3", null, LineVerdict.Running, "Check the tests"), (line.Key, line.CallId, line.Verdict, line.What));
    }

    [Fact]
    public async Task TheOpenLineKeepsItsPlaceUntilItIsClosed()
    {
        await using var h = await CreateAsync();
        h.Runs.Runs.Add(Run(3, CommandRunStatus.Running, 300));
        await CallAsync(h, "cmd_project", 270, 3);
        await CallAsync(h, "code_read", 100);
        var pinned = Assert.Single((await LoadAsync(h)).AtWork.Items);

        // Opened while pinned: it stays pinned after it ended, also once its end is older than the page.
        h.Runs.Runs[0] = Run(3, CommandRunStatus.Failed, 300, ended: 90);
        await CallAsync(h, "code_grep", 50);
        foreach (var limit in new[] { 1, 20 })
        {
            var read = await LoadAsync(h, limit: limit, watched: new WatchedLine("r3", true, pinned.AtUtc));
            Assert.Equal(LinePhase.Failed, LineView.Phase(Assert.Single(read.AtWork.Items)));
            Assert.DoesNotContain(read.Items, item => item.Key == "r3");
        }

        Assert.Equal(["code_grep", "cmd_project", "code_read"], Tools((await LoadAsync(h)).Items));

        // Opened among the calls: it stays there though it has gone on for long.
        h.Runs.Runs[0] = Run(3, CommandRunStatus.Running, 300);
        var among = await LoadAsync(h, watched: new WatchedLine("r3", false, Ago(270)));
        Assert.Empty(among.AtWork.Items);
        Assert.Equal(("r3", Ago(270)), (among.Items[^1].Key, among.Items[^1].AtUtc));
    }

    [Fact]
    public void TheLongestGoingComesFirstAndApprovalMovesNothing()
    {
        var old = LineService.FromRun(Run(1, CommandRunStatus.Running, 90));
        var held = LineService.FromRun(Run(2, CommandRunStatus.WaitingApproval, 60));
        var late = LineService.FromRun(Run(3, CommandRunStatus.Running, 30));
        var approved = LineService.FromRun(Run(2, CommandRunStatus.Running, 60, decidedBy: "owner"));

        Assert.Equal(["r1", "r2", "r3"], LinePins.Split([late, held, old], null, Now).Pinned.Select(item => item.Key));
        Assert.Equal(["r1", "r2", "r3"], LinePins.Split([late, approved, old], null, Now).Pinned.Select(item => item.Key));
        Assert.Empty(LinePins.Split([], null, Now).Pinned);
    }

    [Theory]
    [InlineData("r12", true, 12L)]
    [InlineData("a4", true, null)]
    [InlineData("h4", true, null)]
    [InlineData("t4", true, null)]
    [InlineData("c4", false, null)]
    [InlineData("g4", false, null)]
    [InlineData("n4", false, null)]
    [InlineData("r", false, null)]
    [InlineData("rx", true, null)]
    [InlineData("", false, null)]
    [InlineData(null, false, null)]
    public void AKeySaysWhetherItsLineCanMoveAndWhichRunItIs(string? key, bool moves, long? run)
    {
        Assert.Equal(moves, LinePins.Moves(key));
        Assert.Equal(run, LinePins.RunOf(key));
    }

    [Fact]
    public async Task TheCallsOfRunsAreReadByTheirRun()
    {
        await using var h = await CreateAsync();
        var one = await CallAsync(h, "cmd_project", 30, 1);
        await CallAsync(h, "cmd_project", 20, 2);
        var three = await CallAsync(h, "cmd_shell", 10, 3);
        await CallAsync(h, "code_read", 5);

        Assert.Equal([one, three], (await h.Audit.ListByRunsAsync([3, 1, 1, 99], _ct)).Select(call => call.Id));
        Assert.Empty(await h.Audit.ListByRunsAsync([], _ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => h.Audit.ListByRunsAsync([.. Enumerable.Range(1, 501).Select(i => (long)i)], _ct));
    }

    [Fact]
    public async Task AToolsCallsThatWentThroughCanBeLeftOut()
    {
        await using var h = await CreateAsync();
        await CallAsync(h, "cmd_wait", 40);
        await CallAsync(h, "cmd_wait", 30, outcome: AuditOutcome.Error);
        await CallAsync(h, "cmd_wait_more", 20);
        var query = new AuditQuery(AuditCategory.Tool, WithoutAction: "cmd_wait");

        var left = await h.Audit.QueryAsync(query, _ct);

        Assert.Equal([("cmd_wait_more", AuditOutcome.Ok), ("cmd_wait", AuditOutcome.Error)], left.Select(call => (call.Entry.Action, call.Entry.Outcome)));
        Assert.Equal(3, await h.Audit.CountAsync(query with { WithoutAction = " " }, _ct));
    }
}
