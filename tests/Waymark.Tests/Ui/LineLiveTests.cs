using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Audit;
using Waymark.Core.Calls;
using Waymark.Core.Commands;
using Waymark.Core.LiveFeed;
using Waymark.Data.Stores;
using Waymark.Host.Ui;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

/// <summary>The Home line shows a call from the moment it arrives: on its way, held for the owner, approved and running, then back.</summary>
public sealed class LineLiveTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACallOnItsWayHasALineUntilItsRowIsStored()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var audit = new AuditStore(db.Connections, db.Writes, NullLogger<AuditStore>.Instance);
        var activity = new LiveActivity(new StepClock(Now));
        var lines = new LineService(audit, new FakeCommandRuns(), new FakeNoticeFeed(), new StepClock(Now), activity);

        var running = activity.BeginCall("code_read", "Read the endpoint", "ws");
        var line = Assert.Single((await lines.LoadAsync(LineFilter.All, 10, _ct)).Items);
        Assert.Equal((LineVerdict.Running, "code_read", "Read the endpoint"), (line.Verdict, line.Tool, line.Purpose));
        Assert.Equal("working on it", LineView.Outcome(line, LinePhase.Processing));
        Assert.Equal("Running", LineView.Gate(line, LinePhase.Processing));
        Assert.Equal("ws", LineView.Scope(line));
        Assert.Equal("working on it", LineView.Outcome(line, LinePhase.Processing));
        Assert.Empty((await lines.LoadAsync(LineFilter.Packages, 10, _ct)).Items);

        running.Dispose();
        Assert.Empty((await lines.LoadAsync(LineFilter.All, 10, _ct)).Items);
    }

    [Fact]
    public async Task AnApprovedCommandKeepsItsLineWhileItRunsAndUntilItsCallReturns()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var audit = new AuditStore(db.Connections, db.Writes, NullLogger<AuditStore>.Instance);
        var runs = new FakeCommandRuns();
        var activity = new LiveActivity(new StepClock(Now));
        var lines = new LineService(audit, runs, new FakeNoticeFeed(), new StepClock(Now), activity);

        using var running = activity.BeginCall("cmd_project", "Check the tests", "ws");
        using (CallFacts.Begin(running.AttachRun))
        {
            CallFacts.SetRunId(3);
        }

        // Held: one line, the waiting run's.
        runs.Runs.Add(FakeCommandRuns.Run(3, CommandRunStatus.WaitingApproval, Now));
        var held = Assert.Single((await lines.LoadAsync(LineFilter.All, 10, _ct)).AtWork.Items);
        Assert.Equal(("r3", LineVerdict.Held), (held.Key, held.Verdict));

        // Approved and running, the call has not returned: the same key, now on the machine.
        runs.Runs[0] = FakeCommandRuns.Run(3, CommandRunStatus.Running, Now, decidedBy: "owner");
        var approved = Assert.Single((await lines.LoadAsync(LineFilter.All, 10, _ct)).Items);
        Assert.Equal(("r3", LineVerdict.Approved), (approved.Key, approved.Verdict));
        Assert.Equal(LinePhase.Processing, LineView.Phase(approved));
        Assert.Equal("approved, running", LineView.Outcome(approved, LinePhase.Processing));

        // Back: the stored call takes the line over under the same key.
        runs.Runs[0] = FakeCommandRuns.Run(3, CommandRunStatus.Failed, Now, decidedBy: "owner", exitCode: 1);
        await audit.AppendAsync(new AuditEntry(Now, AuditCategory.Tool, "claude", "cmd_project", "ws", null, 900, 40, AuditOutcome.Ok, null, 10, "Check the tests", RunId: 3), _ct);
        running.Dispose();
        var back = Assert.Single((await lines.LoadAsync(LineFilter.All, 10, _ct)).Items);
        Assert.Equal("r3", back.Key);
        Assert.Equal(LinePhase.Failed, LineView.Phase(back));
        Assert.Equal("failed, exit 1", LineView.Outcome(back, LinePhase.Failed));
        Assert.Equal("dotnet test", LineView.Subject(back));
        Assert.Equal("Failed", LineView.Gate(back, LinePhase.Failed));
        Assert.Null(LineView.Took(approved, LinePhase.Processing));
    }
}
