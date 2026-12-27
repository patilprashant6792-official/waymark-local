using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Calls;
using Waymark.Core.Commands;
using Waymark.Core.Events;
using Waymark.Core.LiveFeed;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Host.Ui;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

/// <summary>What a background agent calls stays under its own work, not on the Home line; what waits for the owner is there until it is decided.</summary>
public sealed class LineAgentCallsTests
{
    private const string Curator = "agent:curator";

    private static readonly DateTimeOffset Now = new(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Harness(TestDatabase Db, AuditStore Audit, FakeCommandRuns Runs, LiveActivity Activity, AgentApprovals Approvals, LineService Lines) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private async Task<Harness> CreateAsync()
    {
        var db = await TestDatabase.CreateAsync(_ct);
        var audit = new AuditStore(db.Connections, db.Writes, NullLogger<AuditStore>.Instance);
        var runs = new FakeCommandRuns();
        var activity = new LiveActivity(new StepClock(Now));
        var approvals = new AgentApprovals(new EventBus(NullLogger<EventBus>.Instance), new FakeAuditStore(), TimeProvider.System, AgentOptions.Defaults() with { ApprovalTimeout = TimeSpan.FromMinutes(5) }, NullLogger<AgentApprovals>.Instance);
        return new Harness(db, audit, runs, activity, approvals, new LineService(audit, runs, new FakeNoticeFeed(), new StepClock(Now), activity, null, approvals));
    }

    private static AuditEntry Call(string? actor, string tool, int minutesAgo, AuditOutcome outcome = AuditOutcome.Ok, long? runId = null, int? hidden = null) =>
        new(Now.AddMinutes(-minutesAgo), AuditCategory.Tool, actor, tool, "ws", null, 20, 400, outcome, null, 100, "why", hidden, hidden is null ? null : "jwt", null, runId);

    private static AgentApprovalRequest Request(string tool = "file_write", string? workspace = "Shop", AgentToolLabel? label = null) =>
        new(12, 3, "curator", tool, "{\"path\":\"a.cs\"}", workspace, label);

    // The pinned lines, then those among the calls.
    private async Task<LineItem[]> LinesAsync(Harness h, LineFilter filter, int limit = 20) =>
        await h.Lines.LoadAsync(filter, limit, _ct) is var page ? [.. page.AtWork.Items, .. page.Items] : [];

    private async Task<string[]> ToolsAsync(Harness h, LineFilter filter, int limit = 20) => [.. (await LinesAsync(h, filter, limit)).Select(item => item.Tool)];

    [Fact]
    public async Task AnAgentsStoredCallsAreNotOnTheLineNorInTheirFamily()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync([Call("claude", "code_read", 4), Call(Curator, "code_grep", 3), Call(Curator, "con_exa_web_search", 2), Call(null, "code_outline", 1)], _ct);

        Assert.Equal(["code_outline", "code_read"], await ToolsAsync(h, LineFilter.All));
        Assert.Equal(["code_outline", "code_read"], await ToolsAsync(h, LineFilter.Code));
    }

    [Fact]
    public async Task AgentCallsDoNotTakeThePlaceOfOlderCalls()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync([Call("claude", "code_read", 90), Call("claude", "agents", 80), .. Enumerable.Range(1, 60).Select(i => Call(Curator, "memory_recall", 61 - i))], _ct);

        var page = await h.Lines.LoadAsync(LineFilter.All, 2, _ct);

        Assert.Equal(["agents", "code_read"], page.Items.Select(item => item.Tool));
        Assert.False(page.HasOlder);
    }

    [Fact]
    public async Task ConnectorsRefusalsAndSecretsKeepAnAgentsCallsAndNameIt()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync([Call(Curator, "con_exa_web_search", 3), Call(Curator, "code_read", 2, AuditOutcome.Denied), Call(Curator, "code_grep", 1, hidden: 2)], _ct);

        var app = Assert.Single((await h.Lines.LoadAsync(LineFilter.Connectors, 20, _ct)).Items);

        Assert.Equal(("con_exa_web_search", "curator"), (app.Tool, app.Agent));
        Assert.Equal(["code_read"], await ToolsAsync(h, LineFilter.Refused));
        Assert.Equal(["code_grep"], await ToolsAsync(h, LineFilter.Secrets));
    }

    [Fact]
    public async Task AnAgentsCallOnItsWayShowsOnlyAmongTheConnectors()
    {
        await using var h = await CreateAsync();
        using var app = h.Activity.BeginCall("con_exa_web_search", null, null, null, Curator);
        using var read = h.Activity.BeginCall("code_read", null, "ws", null, Curator);
        using var own = h.Activity.BeginCall("code_grep", null, "ws", null, "claude");

        Assert.Equal(["code_grep"], await ToolsAsync(h, LineFilter.All));
        Assert.Equal(["code_grep"], await ToolsAsync(h, LineFilter.Code));
        Assert.Equal("curator", Assert.Single((await h.Lines.LoadAsync(LineFilter.Connectors, 20, _ct)).Items).Agent);
    }

    [Fact]
    public async Task AnAgentsCommandHasALineOnlyWhileItWaitsForTheOwner()
    {
        await using var h = await CreateAsync();
        using var running = h.Activity.BeginCall("cmd_project", "Check the tests", "ws", null, Curator);
        using (CallFacts.Begin(running.AttachRun))
        {
            CallFacts.SetRunId(3);
        }

        h.Runs.Runs.Add(FakeCommandRuns.Run(3, CommandRunStatus.WaitingApproval, Now) with { Actor = Curator });
        foreach (var filter in new[] { LineFilter.All, LineFilter.Held, LineFilter.Commands })
        {
            var held = Assert.Single(await LinesAsync(h, filter));
            Assert.Equal(("r3", LineVerdict.Held, "curator"), (held.Key, held.Verdict, held.Agent));
        }

        h.Runs.Runs[0] = FakeCommandRuns.Run(3, CommandRunStatus.Running, Now, decidedBy: "owner") with { Actor = Curator };
        Assert.Empty(await ToolsAsync(h, LineFilter.All));
    }

    [Fact]
    public async Task AnAgentsCommandStillWaitsOnTheLineAfterItsCallReturned()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendAsync(Call(Curator, "cmd_project", 1, runId: 3), _ct);
        h.Runs.Runs.Add(FakeCommandRuns.Run(3, CommandRunStatus.WaitingApproval, Now) with { Actor = Curator });

        var line = Assert.Single((await h.Lines.LoadAsync(LineFilter.All, 20, _ct)).AtWork.Items);
        Assert.Equal(("r3", LineVerdict.Held, "curator"), (line.Key, line.Verdict, line.Agent));
        Assert.Single((await h.Lines.LoadAsync(LineFilter.Held, 20, _ct)).Items);
    }

    [Theory]
    [InlineData(true, AgentApprovalDecision.Approved)]
    [InlineData(false, AgentApprovalDecision.Denied)]
    public async Task AnAgentsCallThatAsksFirstIsHeldOnTheLineUntilItIsDecided(bool approve, AgentApprovalDecision expected)
    {
        await using var h = await CreateAsync();
        var waiting = h.Approvals.RequestAsync(Request(), _ct);

        var line = Assert.Single((await h.Lines.LoadAsync(LineFilter.All, 20, _ct)).AtWork.Items);

        Assert.Equal((LineVerdict.Held, "file_write", "curator", "Shop"), (line.Verdict, line.Tool, line.Agent, LineView.Scope(line)));
        Assert.Equal(LineView.HeldGate, LineView.Gate(line, LineView.Phase(line)));
        Assert.Contains("a.cs", LineView.Intent(line), StringComparison.Ordinal);
        Assert.Null(AgentLineView.TaskOf(line.Key));

        Assert.True(await h.Approvals.DecideAsync(line.AgentCall!.Id, approve, _ct));
        Assert.Equal(expected, await waiting);
        Assert.Empty(await ToolsAsync(h, LineFilter.All));
    }

    [Fact]
    public async Task AWaitingAgentCallShowsInHeldAndInItsOwnFamilyOnly()
    {
        await using var h = await CreateAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var waiting = h.Approvals.RequestAsync(Request("con_tickets_add_comment", null, new AgentToolLabel("Comment on a ticket", "Tickets")), stop.Token);

        Assert.Equal(["con_tickets_add_comment"], await ToolsAsync(h, LineFilter.Held));
        Assert.Equal("Comment on a ticket in Tickets", Assert.Single(await LinesAsync(h, LineFilter.Connectors)).Intent);
        foreach (var other in new[] { LineFilter.Files, LineFilter.Commands, LineFilter.Refused, LineFilter.Secrets, LineFilter.Notices })
        {
            Assert.Empty(await ToolsAsync(h, other));
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Empty(await ToolsAsync(h, LineFilter.All));
    }

    [Fact]
    public async Task TheAgentsOwnTranscriptStillReadsItsCalls()
    {
        await using var h = await CreateAsync();
        var id = await h.Audit.AppendToolCallAsync(Call(Curator, "code_read", 1), null, _ct);

        Assert.Equal("code_read", (await h.Lines.ForCallsAsync([id], _ct))[id].Tool);
    }

    [Fact]
    public async Task TheActorPrefixIsLeftOutLiterallyAndRowsWithoutAnActorStay()
    {
        await using var h = await CreateAsync();
        await h.Audit.AppendBatchAsync([Call("a_b:one", "t1", 5), Call("axb:one", "t2", 4), Call(null, "t3", 3), Call("x a_b:", "t4", 2)], _ct);
        var query = new AuditQuery(AuditCategory.Tool, NotActorPrefix: "a_b:");

        Assert.Equal(["t4", "t3", "t2"], (await h.Audit.QueryAsync(query, _ct)).Select(row => row.Entry.Action));
        Assert.Equal(3, await h.Audit.CountAsync(query, _ct));
        Assert.Equal(4, await h.Audit.CountAsync(new AuditQuery(AuditCategory.Tool, NotActorPrefix: ""), _ct));
    }

    [Theory]
    [InlineData(Curator, "curator")]
    [InlineData("agent:", null)]
    [InlineData("Agent:curator", null)]
    [InlineData("claude", null)]
    [InlineData(null, null)]
    public void AnAgentIsKnownByItsClientId(string? client, string? name) => Assert.Equal(name, AgentRules.NameOf(client));
}
