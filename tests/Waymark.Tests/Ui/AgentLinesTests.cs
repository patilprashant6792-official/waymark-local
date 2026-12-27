using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Calls;
using Waymark.Core.LiveFeed;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

/// <summary>Home shows the agents' work: on the calls that asked for it, and above them what is open now, with the real stores.</summary>
public sealed class AgentLinesTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Page(AgentHarness H, AuditStore Audit, LiveActivity Activity, LineService Lines) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    private async Task<Page> CreateAsync(bool withKey = true)
    {
        var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct, withKey);
        var audit = new AuditStore(h.Db.Connections, h.Db.Writes, NullLogger<AuditStore>.Instance);
        var activity = new LiveActivity(TimeProvider.System);
        var agents = new AgentLines(h.Tasks, h.Agents, h.Readiness, TimeProvider.System);
        return new Page(h, audit, activity, new LineService(audit, new FakeCommandRuns(), new FakeNoticeFeed(), TimeProvider.System, activity, agents));
    }

    private async Task<AgentTask> QueueAsync(Page page, long agentId, string prompt, int priority = 0, string source = AgentTaskSources.Api) =>
        (await page.H.Tasks.EnqueueAsync(new NewAgentTask(agentId, prompt, null, source, Priority: priority), DateTimeOffset.UtcNow, _ct)).Task;

    private Task<long> CallAsync(Page page, string input, string output) =>
        page.Audit.AppendToolCallAsync(
            new AuditEntry(DateTimeOffset.UtcNow, AuditCategory.Tool, "claude", "agents", null, null, 20, 400, AuditOutcome.Ok, null, 100),
            new ToolPayload(input, false, input.Length, output, false, output.Length),
            _ct);

    [Fact]
    public async Task ACallShowsHowItsTaskStandsNowNotWhenItReturned()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct, AgentSamples.Settings(name: "curator"));
        var task = await QueueAsync(page, agent.Id, "Refresh the flows.");
        var id = await CallAsync(page, "{\"action\":\"run\",\"agent\":\"curator\",\"prompt\":\"Refresh the flows.\"}", $"Task #{task.Id} for curator: queued, next in line for this agent (priority 50).");

        await page.H.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct);
        await page.H.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolCall, "{}", "code_read", Intent: "Read Orders.cs"), DateTimeOffset.UtcNow, _ct);
        var line = Assert.Single((await page.Lines.LoadAsync(LineFilter.All, 10, _ct)).Items);

        Assert.Equal(("curator", "Working: Read Orders.cs", true), (line.Work!.Agent, line.Work.Doing, line.Work.Live));
        Assert.Equal(("Refresh the flows.", "run"), (line.Intent, line.Operation));
        Assert.Equal([task.Id], line.Work.TaskIds);
        Assert.Equal("Working: Read Orders.cs", (await page.Lines.ForCallsAsync([id], _ct))[id].Work!.Doing);
    }

    [Fact]
    public async Task ACallThatWaitsForAnAgentCanBeWatchedBeforeItReturns()
    {
        await using var page = await CreateAsync();
        await page.H.AgentAsync(_ct, AgentSamples.Settings(name: "curator"));
        using var running = page.Activity.BeginCall("agents", null, null, "curator: Refresh the flows.");
        using var facts = CallFacts.Begin(running.AttachRun, running.AttachAgentTask);
        Assert.Null(Assert.Single((await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct)).Items).Work);

        await page.H.Delegation().RunAsync(new AgentToolCaller("claude-code", null), "curator", "Refresh the flows.", null, null, 0, _ct);
        var page2 = await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct);

        // The work has a line of its own now, so the call that waits for it does not repeat it.
        Assert.Empty(page2.Items);
        var line = Assert.Single(page2.AtWork.Items);
        Assert.Equal((LineVerdict.Running, "curator", "Refresh the flows."), (line.Verdict, line.Work!.Agent, line.Intent));
        Assert.Single(line.Work.TaskIds);
    }

    [Fact]
    public async Task AStatusOfSeveralNamesThemAllAtOnce()
    {
        await using var page = await CreateAsync();
        var one = await page.H.AgentAsync(_ct, AgentSamples.Settings(name: "one"));
        var two = await page.H.AgentAsync(_ct, AgentSamples.Settings(name: "two"));
        // The owner's work: until a client's call about it has returned it has no line above every call, so the call on its way speaks for it.
        var first = await QueueAsync(page, one.Id, "First.", source: AgentTaskSources.Manual);
        var second = await QueueAsync(page, two.Id, "Second.", source: AgentTaskSources.Manual);
        using var running = page.Activity.BeginCall("agents", null, null);
        using var facts = CallFacts.Begin(running.AttachRun, running.AttachAgentTask);

        await page.H.Delegation().StatusOfSeveralAsync(new AgentToolCaller("claude-code", null), $"{first.Id},{second.Id}", 0, _ct);
        var line = Assert.Single((await page.Lines.LoadAsync(LineFilter.All, 10, _ct)).Items);

        Assert.Equal(("one, two", "2 queued"), (line.Work!.Agent, line.Work.Doing));
        Assert.Equal([first.Id, second.Id], line.Work.TaskIds);
        // The Agents family shows that work itself, so there the call would only repeat it.
        var family = await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct);
        Assert.Equal((0, 2), (family.Items.Count, family.AtWork.Items.Count));
    }

    [Fact]
    public async Task TheAgentsFamilyListsOpenWorkRunningFirstThenByItsTurn()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct, AgentSamples.Settings(name: "curator"));
        var running = await page.H.ClaimedTaskAsync(agent, _ct);
        var later = await QueueAsync(page, agent.Id, "Later.");
        var next = await QueueAsync(page, agent.Id, "Next.", priority: 80);

        var work = (await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct)).AtWork;

        Assert.Equal(new[] { running.Id, next.Id, later.Id }.Select(AgentLineView.KeyOf), work.Items.Select(item => item.Key));
        Assert.StartsWith("Working", work.Items[0].Work!.Doing, StringComparison.Ordinal);
        Assert.Equal([false, true, true], work.Items.Select(item => item.Work!.Waits));
        Assert.Equal(0, work.More);
        // Above every call only what a client gave: not the owner's own run.
        Assert.Equal(new[] { next.Id, later.Id }.Select(id => AgentLineView.KeyOf(id)), (await page.Lines.LoadAsync(LineFilter.All, 10, _ct)).AtWork.Items.Select(item => item.Key));
        Assert.Empty((await page.Lines.LoadAsync(LineFilter.Code, 10, _ct)).AtWork.Items);
    }

    [Fact]
    public async Task ATaskThatEndsStaysWhileItIsWatched()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var task = await page.H.ClaimedTaskAsync(agent, _ct);
        await page.H.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "All good.", null, AgentUsage.Zero, 1, 2, "fake-model", AgentEndReason.Done), DateTimeOffset.UtcNow, _ct);

        Assert.Empty((await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct)).AtWork.Items);
        var watched = Assert.Single((await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct, new WatchedLine(AgentLineView.KeyOf(task.Id), true, DateTimeOffset.UtcNow))).AtWork.Items);
        Assert.StartsWith("Done", watched.Work!.Doing, StringComparison.Ordinal);
        Assert.Empty((await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct, new WatchedLine("t9999", true, DateTimeOffset.UtcNow))).AtWork.Items);
    }

    [Fact]
    public async Task WithoutAProviderKeyTheLineSaysThatTheWorkWaitsForIt()
    {
        await using var page = await CreateAsync(withKey: false);
        var agent = await page.H.AgentAsync(_ct);
        await QueueAsync(page, agent.Id, "Refresh the flows.");

        var line = Assert.Single((await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct)).AtWork.Items);

        Assert.Equal(("Queued: No provider key", true), (line.Work!.Doing, line.Work.Waits));
    }

    [Fact]
    public async Task ALongQueueIsCutAndSaysSo()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        for (var i = 0; i <= AgentLines.MaxWaiting; i++)
        {
            await QueueAsync(page, agent.Id, $"Task {i}");
        }

        var work = (await page.Lines.LoadAsync(LineFilter.Agents, 10, _ct)).AtWork;

        Assert.Equal((AgentLines.MaxWaiting, 1), (work.Items.Count, work.More));
        Assert.Equal("Task 0", work.Items[0].Intent);
    }

    [Fact]
    public async Task ChosenTasksAreReadInOneGo()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var one = await QueueAsync(page, agent.Id, "One.");
        var two = await QueueAsync(page, agent.Id, "Two.");

        Assert.Equal([one.Id, two.Id], (await page.H.Tasks.ListByIdsAsync([two.Id, one.Id, one.Id, 9_999], _ct)).Select(task => task.Id).Order());
        Assert.Empty(await page.H.Tasks.ListByIdsAsync([], _ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => page.H.Tasks.ListByIdsAsync([.. Enumerable.Range(1, 501).Select(i => (long)i)], _ct));
    }

    [Fact]
    public async Task OneAgentsOverviewSaysWhyItsWorkWaits()
    {
        await using var page = await CreateAsync(withKey: false);
        var agent = await page.H.AgentAsync(_ct);
        await QueueAsync(page, agent.Id, "Refresh the flows.");

        var row = (await page.H.Admin().OverviewOfAsync(agent.Id, _ct))!;

        Assert.Equal((agent.Id, 1, "No provider key", AgentHoldFix.AddKey), (row.Agent.Id, row.Summary.Queued, row.Brief, row.Fix));
        Assert.Null(await page.H.Admin().OverviewOfAsync(9_999, _ct));
    }

    [Fact]
    public async Task ATurnIsReadWithTheLinesOfItsCalls()
    {
        await using var page = await CreateAsync();
        var agent = await page.H.AgentAsync(_ct);
        var task = await page.H.ClaimedTaskAsync(agent, _ct);
        var call = await page.Audit.AppendToolCallAsync(new AuditEntry(DateTimeOffset.UtcNow, AuditCategory.Tool, agent.ClientId, "code_read", "Shop", null, 4, 40, AuditOutcome.Ok, null, 10), null, _ct);
        await page.H.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolCall, "{}", "code_read", Intent: "Read Orders.cs"), DateTimeOffset.UtcNow, _ct);
        await page.H.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolResult, "text", "code_read", CallId: call), DateTimeOffset.UtcNow, _ct);
        var calls = new Dictionary<long, LineItem>();

        var turn = await AgentTurnReader.ReadAsync(page.H.Admin(), page.Lines, task, calls, _ct);

        Assert.Equal(ChatPartKind.Calls, Assert.Single(turn.Parts).Kind);
        Assert.Equal("code_read", calls[call].Tool);
        Assert.Null(turn.Chain);
    }
}
