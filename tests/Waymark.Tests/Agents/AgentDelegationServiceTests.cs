using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentDelegationServiceTests
{
    private const string Client = "claude-code";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Team(AgentHarness H, AgentDefinition Planner, AgentDefinition Curator, AgentDefinition Reviewer) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    /// <summary>A planner that may call the curator (not the reviewer), all three on, keys saved.</summary>
    private async Task<Team> TeamAsync()
    {
        var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var curator = await h.AgentAsync(_ct, AgentSamples.Settings(name: "curator") with { Description = "Keeps flows current." });
        var reviewer = await h.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer") with { Description = "Reviews changes." });
        var planner = await h.AgentAsync(_ct, AgentSamples.Settings(name: "planner", tools: ["code_read", "agents"], delegates: [curator.Id]));
        return new Team(h, planner, curator, reviewer);
    }

    /// <summary>The planner calling from a running task of its own (depth as given), as the pipeline would set it.</summary>
    private async Task<(AgentToolCaller Caller, AgentTask Task)> PlannerCallerAsync(Team t, int depth = 0, long? parentTaskId = null, IReadOnlyList<string>? workspaces = null)
    {
        var (queued, _) = await t.H.Tasks.EnqueueAsync(
            new NewAgentTask(t.Planner.Id, "Plan.", null, depth == 0 ? AgentTaskSources.Manual : AgentTaskSources.Agent, ParentTaskId: parentTaskId, Depth: depth),
            DateTimeOffset.UtcNow,
            _ct);
        var task = (await t.H.Tasks.ClaimNextAsync([t.Curator.Id, t.Reviewer.Id], DateTimeOffset.UtcNow, _ct))!;
        Assert.Equal(queued.Id, task.Id);
        var (_, grant) = t.H.Grants.Issue(t.Planner.Id, t.Planner.Name, task.Id, t.Planner.Settings.Tools, workspaces, TimeSpan.FromMinutes(5));
        return (new AgentToolCaller(t.Planner.ClientId, grant), task);
    }

    private static AgentToolCaller McpClient => new(Client, null);

    private static long TaskIdIn(string text)
    {
        var start = text.IndexOf('#', StringComparison.Ordinal) + 1;
        var end = text.IndexOf(' ', start);
        return long.Parse(text[start..end], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task AClientListsEveryAgentWithItsPurpose()
    {
        await using var t = await TeamAsync();

        var text = await t.H.Delegation().ListAsync(McpClient, null, null, null, _ct);

        Assert.StartsWith("Agents, page 1 of 1 (3 in all):", text, StringComparison.Ordinal);
        Assert.Contains("- curator: Keeps flows current.", text, StringComparison.Ordinal);
        Assert.Contains("- planner:", text, StringComparison.Ordinal);
        Assert.Contains("can call agents", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListFiltersByNameOrDescriptionAndPages()
    {
        await using var t = await TeamAsync();
        var delegation = t.H.Delegation();

        Assert.Contains("- reviewer:", await delegation.ListAsync(McpClient, "REVIEWS", null, null, _ct), StringComparison.Ordinal);
        Assert.StartsWith("No agent matches 'nothing'", await delegation.ListAsync(McpClient, "nothing", null, null, _ct), StringComparison.Ordinal);

        var second = await delegation.ListAsync(McpClient, null, 2, 1, _ct);
        Assert.StartsWith("Agents, page 2 of 3", second, StringComparison.Ordinal);
        Assert.Contains("agents(action='list', page=3)", second, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => delegation.ListAsync(McpClient, null, 4, 1, _ct));
        Assert.Contains("There is only 1 page of agents.", (await Assert.ThrowsAsync<ArgumentException>(() => delegation.ListAsync(McpClient, null, 2, null, _ct))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => delegation.ListAsync(McpClient, null, 0, 1, _ct));
    }

    [Fact]
    public async Task AnAgentListsOnlyTheAgentsItMayCall()
    {
        await using var t = await TeamAsync();
        var (caller, _) = await PlannerCallerAsync(t);

        var text = await t.H.Delegation().ListAsync(caller, null, null, null, _ct);

        Assert.Contains("- curator:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("reviewer", text, StringComparison.Ordinal);
        Assert.DoesNotContain("- planner:", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheListShowsEachAgentsJobs()
    {
        await using var t = await TeamAsync();
        await t.H.Jobs.CreateAsync(t.Curator.Id, AgentSamples.Job(name: "nightly", cron: "0 2 * * *"), new DateTimeOffset(2026, 12, 13, 2, 0, 0, TimeSpan.Zero), "t", DateTimeOffset.UtcNow, _ct);

        var text = await t.H.Delegation().ListAsync(McpClient, "curator", null, null, _ct);

        Assert.Contains("jobs: nightly (0 2 * * * (UTC), next 2026-12-13 02:00 UTC)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AClientQueuesWorkThatGoesAheadOfJobs()
    {
        await using var t = await TeamAsync();

        var text = await t.H.Delegation().RunAsync(McpClient, "curator", " Refresh the flows. ", "Shop", "high", null, _ct);

        Assert.StartsWith("Task #", text, StringComparison.Ordinal);
        Assert.Contains("for curator: queued, next in line for this agent (priority 80)", text, StringComparison.Ordinal);
        var task = (await t.H.Tasks.GetAsync(TaskIdIn(text), _ct))!;
        Assert.Equal((AgentTaskSources.Api, Client, (long?)null, 0, AgentPriorities.High, "Refresh the flows.", "Shop"), (task.Source, task.RequestedBy, task.ParentTaskId, task.Depth, task.Priority, task.Prompt, task.Workspace));
    }

    [Fact]
    public async Task NormalPriorityIsTheDefault()
    {
        await using var t = await TeamAsync();

        var text = await t.H.Delegation().RunAsync(McpClient, "curator", "x", null, null, 0, _ct);

        Assert.Equal(AgentPriorities.Normal, (await t.H.Tasks.GetAsync(TaskIdIn(text), _ct))!.Priority);
    }

    [Fact]
    public async Task BadRunRequestsSayWhatToFix()
    {
        await using var t = await TeamAsync();
        var delegation = t.H.Delegation();

        await Assert.ThrowsAsync<ArgumentException>(() => delegation.RunAsync(McpClient, " ", "x", null, null, null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => delegation.RunAsync(McpClient, "curator", "  ", null, null, null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => delegation.RunAsync(McpClient, "curator", "x", null, "urgent", null, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.RunAsync(McpClient, "ghost", "x", null, null, null, _ct));
        var queueRefusal = await Assert.ThrowsAsync<InvalidOperationException>(() => delegation.RunAsync(McpClient, "curator", "x", "Gone", null, null, _ct));
        Assert.Contains("no workspace named 'Gone'", queueRefusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NothingIsQueuedWhenAgentsCannotRun()
    {
        await using var t = await TeamAsync();

        var refusal = await Assert.ThrowsAsync<AgentRefusedException>(() =>
            t.H.Delegation(AgentOptions.Defaults(mcpAvailable: false)).RunAsync(McpClient, "curator", "x", null, null, null, _ct));

        Assert.Contains("--stdio", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(await t.H.Tasks.ListAsync(new AgentTaskQuery(AgentId: t.Curator.Id), _ct));
    }

    [Fact]
    public async Task AnAgentsRequestIsChainedToItsTask()
    {
        await using var t = await TeamAsync();
        var (caller, own) = await PlannerCallerAsync(t, depth: 1, parentTaskId: 500);

        var text = await t.H.Delegation().RunAsync(caller, "curator", "Refresh.", null, null, null, _ct);

        var task = (await t.H.Tasks.GetAsync(TaskIdIn(text), _ct))!;
        Assert.Equal((AgentTaskSources.Agent, "agent:planner", (long?)own.Id, 2), (task.Source, task.RequestedBy, task.ParentTaskId, task.Depth));
    }

    [Fact]
    public async Task AnAgentMayNotCallAnAgentItWasNotGiven()
    {
        await using var t = await TeamAsync();
        var (caller, _) = await PlannerCallerAsync(t);

        var refusal = await Assert.ThrowsAsync<AgentRefusedException>(() => t.H.Delegation().RunAsync(caller, "reviewer", "x", null, null, null, _ct));

        Assert.Contains("may not call 'reviewer'. It may call: curator.", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(await t.H.Tasks.ListAsync(new AgentTaskQuery(AgentId: t.Reviewer.Id), _ct));
    }

    [Fact]
    public async Task AnAgentCannotCallBackAnAgentAboveIt()
    {
        await using var t = await TeamAsync();
        // The curator asked the planner (task 1 of the curator), and the planner now calls the curator.
        var (curatorTask, _) = await t.H.Tasks.EnqueueAsync(new NewAgentTask(t.Curator.Id, "Ask the planner.", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var (caller, _) = await PlannerCallerAsync(t, depth: 1, parentTaskId: curatorTask.Id);

        var refusal = await Assert.ThrowsAsync<AgentRefusedException>(() => t.H.Delegation().RunAsync(caller, "curator", "x", null, null, null, _ct));

        Assert.Contains("would loop", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheChainNamesEveryAgentAbove()
    {
        await using var t = await TeamAsync();
        var (top, _) = await t.H.Tasks.EnqueueAsync(new NewAgentTask(t.Reviewer.Id, "top", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var (middle, _) = await t.H.Tasks.EnqueueAsync(new NewAgentTask(t.Curator.Id, "middle", null, AgentTaskSources.Agent, ParentTaskId: top.Id, Depth: 1), DateTimeOffset.UtcNow, _ct);
        var (caller, own) = await PlannerCallerAsync(t, depth: 2, parentTaskId: middle.Id);

        var (agent, chain) = await t.H.Delegation().ResolveAsync(caller, _ct);

        Assert.Equal(t.Planner.Id, agent!.Id);
        Assert.Equal(new AgentCallChain(own.Id, t.Planner.Id, 2, [t.Curator.Id, t.Reviewer.Id]), chain! with { AncestorAgentIds = [.. chain.AncestorAgentIds] }, new ChainComparer());
        Assert.Equal((null, null), await t.H.Delegation().ResolveAsync(McpClient, _ct));
    }

    [Fact]
    public async Task AGrantWhoseTaskIsGoneCannotCall()
    {
        await using var t = await TeamAsync();
        var (_, grant) = t.H.Grants.Issue(t.Planner.Id, t.Planner.Name, 9_999, ["agents"], null, TimeSpan.FromMinutes(1));

        await Assert.ThrowsAsync<InvalidOperationException>(() => t.H.Delegation().RunAsync(new AgentToolCaller("agent:planner", grant), "curator", "x", null, null, null, _ct));
    }

    [Fact]
    public async Task AClientHasACapOnOpenWork()
    {
        await using var t = await TeamAsync();
        for (var i = 0; i < AgentDelegation.MaxOpenPerClient; i++)
        {
            await t.H.Tasks.EnqueueAsync(new NewAgentTask(t.Curator.Id, "x", null, AgentTaskSources.Api, RequestedBy: Client), DateTimeOffset.UtcNow, _ct);
        }

        await Assert.ThrowsAsync<AgentRefusedException>(() => t.H.Delegation().RunAsync(McpClient, "curator", "x", null, null, null, _ct));
        Assert.NotNull(await t.H.Delegation().RunAsync(new AgentToolCaller("another-client", null), "curator", "x", null, null, null, _ct));
    }

    [Fact]
    public void ALimitedAgentPassesOnWorkOnlyInItsWorkspaces()
    {
        var grant = new AgentGrant("g", 1, "planner", 1, new HashSet<string>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Shop" }, DateTimeOffset.MaxValue);
        var two = grant with { Workspaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Shop", "Api" } };

        Assert.Equal("Shop", AgentDelegationService.WorkspaceFor(new AgentToolCaller("agent:planner", grant), null));
        Assert.Equal("Api", AgentDelegationService.WorkspaceFor(new AgentToolCaller("agent:planner", two), " Api "));
        Assert.Throws<ArgumentException>(() => AgentDelegationService.WorkspaceFor(new AgentToolCaller("agent:planner", two), " "));
        Assert.Null(AgentDelegationService.WorkspaceFor(new AgentToolCaller("agent:planner", grant with { Workspaces = null }), null));
        Assert.Null(AgentDelegationService.WorkspaceFor(McpClient, null));
    }

    [Fact]
    public async Task AWaitEndsWhenTheTaskEndsAndBringsTheAnswer()
    {
        await using var t = await TeamAsync();
        var (caller, _) = await PlannerCallerAsync(t);
        var queued = await t.H.Delegation().RunAsync(caller, "curator", "Refresh.", null, null, 0, _ct);
        var id = TaskIdIn(queued);

        var waiting = t.H.Delegation().StatusAsync(caller, id, 30, _ct);
        await WaitUntilAsync(() => t.H.Runs.WaitingCount == 1);
        var claimed = (await t.H.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!;
        Assert.Equal(id, claimed.Id);
        await t.H.Tasks.CompleteAsync(id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "Updated flow 12.", null, new AgentUsage(10, 5, 0, 0), 2, 3, "m"), DateTimeOffset.UtcNow, _ct);
        await t.H.Events.PublishAsync(new AgentTaskChanged(id, t.Curator.Id, AgentTaskStatus.Succeeded));
        var started = DateTime.UtcNow;

        var text = await waiting;

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Contains("done in", text, StringComparison.Ordinal);
        Assert.EndsWith("Answer:\nUpdated flow 12.", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Equal(0, t.H.Runs.WaitingCount);
    }

    [Fact]
    public async Task AWaitEndsAtItsTimeAndTheTaskKeepsWaiting()
    {
        await using var t = await TeamAsync();
        var started = DateTime.UtcNow;

        var text = await t.H.Delegation().RunAsync(McpClient, "curator", "x", null, null, 1, _ct);

        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(0.9));
        Assert.Contains("queued", text, StringComparison.Ordinal);
        Assert.Contains("agents(action='status', taskId=", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EventsThatArriveWhileAWaitEndsHarmNothing()
    {
        await using var t = await TeamAsync();
        var delegation = t.H.Delegation();
        var id = TaskIdIn(await delegation.RunAsync(McpClient, "curator", "x", null, null, 0, _ct));

        var waiting = delegation.StatusAsync(McpClient, id, 1, _ct);
        while (!waiting.IsCompleted)
        {
            await t.H.Events.PublishAsync(new AgentTaskChanged(id, t.Curator.Id, AgentTaskStatus.Queued));
            await Task.Delay(1, _ct);
        }

        Assert.Contains("queued", await waiting, StringComparison.Ordinal);
        await t.H.Events.PublishAsync(new AgentTaskChanged(id, t.Curator.Id, AgentTaskStatus.Queued));
    }

    [Fact]
    public async Task AWaitThatCouldNeverEndIsRefusedWithANote()
    {
        await using var t = await TeamAsync();
        var (caller, plannerTask) = await PlannerCallerAsync(t);
        using var plannerRun = t.H.Runs.Begin(plannerTask.Id, t.Planner.Id, TimeSpan.FromMinutes(1), _ct);
        var queued = await t.H.Delegation().RunAsync(caller, "curator", "x", null, null, 0, _ct);
        // The curator is busy with task 77, which waits for the planner.
        using var curatorRun = t.H.Runs.Begin(77, t.Curator.Id, TimeSpan.FromMinutes(1), _ct);
        using var curatorWait = t.H.Runs.TryBeginWait(77, t.Curator.Id, t.Planner.Id);
        Assert.NotNull(curatorWait);
        var started = DateTime.UtcNow;

        var text = await t.H.Delegation().StatusAsync(caller, TaskIdIn(queued), 30, _ct);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Contains("Not waiting: curator is busy with work that waits for you", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusOfAQueuedTaskSaysWhatIsAhead()
    {
        await using var t = await TeamAsync();
        await t.H.Tasks.EnqueueAsync(new NewAgentTask(t.Curator.Id, "first", null, AgentTaskSources.Manual, Priority: AgentPriorities.Owner), DateTimeOffset.UtcNow, _ct);
        var queued = await t.H.Delegation().RunAsync(McpClient, "curator", "x", null, null, 0, _ct);

        var text = await t.H.Delegation().StatusAsync(McpClient, TaskIdIn(queued), null, _ct);

        Assert.Contains("queued, 1 ahead of it for this agent (priority 50)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentSeesOnlyTheTasksItAskedFor()
    {
        await using var t = await TeamAsync();
        var (caller, _) = await PlannerCallerAsync(t);
        var others = await t.H.Delegation().RunAsync(McpClient, "curator", "someone else's", null, null, 0, _ct);
        var mine = await t.H.Delegation().RunAsync(caller, "curator", "mine", null, null, 0, _ct);
        var delegation = t.H.Delegation();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.StatusAsync(caller, TaskIdIn(others), null, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.CancelAsync(caller, TaskIdIn(others), _ct));
        Assert.Contains("queued", await delegation.StatusAsync(caller, TaskIdIn(mine), null, _ct), StringComparison.Ordinal);
        Assert.Contains("queued", await delegation.StatusAsync(McpClient, TaskIdIn(mine), null, _ct), StringComparison.Ordinal);

        var tasks = await delegation.TasksAsync(caller, null, null, null, null, _ct);
        Assert.Contains("mine", tasks, StringComparison.Ordinal);
        Assert.DoesNotContain("someone else's", tasks, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusNeedsATaskId()
    {
        await using var t = await TeamAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => t.H.Delegation().StatusAsync(McpClient, null, null, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => t.H.Delegation().StatusAsync(McpClient, 4_242, null, _ct));
    }

    [Fact]
    public async Task AClientSeesItsOwnTasksOrOneAgentsWholeQueue()
    {
        await using var t = await TeamAsync();
        await t.H.Delegation().RunAsync(McpClient, "curator", "from me", null, null, 0, _ct);
        await t.H.Delegation().RunAsync(McpClient, "reviewer", "review this", null, null, 0, _ct);
        await t.H.Tasks.EnqueueAsync(new NewAgentTask(t.Curator.Id, "from a job", null, AgentTaskSources.Schedule), DateTimeOffset.UtcNow, _ct);
        var delegation = t.H.Delegation();

        var mine = await delegation.TasksAsync(McpClient, null, null, null, null, _ct);
        Assert.Contains("from me", mine, StringComparison.Ordinal);
        Assert.Contains("review this", mine, StringComparison.Ordinal);
        Assert.DoesNotContain("from a job", mine, StringComparison.Ordinal);

        var curatorQueue = await delegation.TasksAsync(McpClient, "curator", null, null, null, _ct);
        Assert.Contains("every task of curator", curatorQueue, StringComparison.Ordinal);
        Assert.Contains("from a job", curatorQueue, StringComparison.Ordinal);
        Assert.DoesNotContain("review this", curatorQueue, StringComparison.Ordinal);

        Assert.StartsWith("No tasks", await delegation.TasksAsync(McpClient, null, "failed", null, null, _ct), StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => delegation.TasksAsync(McpClient, null, "sleeping", null, null, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.TasksAsync(McpClient, "ghost", null, null, null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => delegation.TasksAsync(McpClient, null, null, 0, null, _ct));
    }

    [Fact]
    public async Task TasksPageThroughWhatTheClientAskedFor()
    {
        await using var t = await TeamAsync();
        for (var i = 1; i <= 3; i++)
        {
            await t.H.Delegation().RunAsync(McpClient, "curator", $"task {i}", null, null, 0, _ct);
        }

        var first = await t.H.Delegation().TasksAsync(McpClient, null, null, 1, 2, _ct);
        var second = await t.H.Delegation().TasksAsync(McpClient, null, null, 2, 2, _ct);

        Assert.Contains("task 3", first, StringComparison.Ordinal);
        Assert.Contains("task 2", first, StringComparison.Ordinal);
        Assert.Contains("More: the same call with page=2.", first, StringComparison.Ordinal);
        Assert.Contains("task 1", second, StringComparison.Ordinal);
        Assert.DoesNotContain("More:", second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelStopsAQueuedTaskAndLeavesAnEndedOne()
    {
        await using var t = await TeamAsync();
        var queued = TaskIdIn(await t.H.Delegation().RunAsync(McpClient, "curator", "x", null, null, 0, _ct));

        var cancelled = await t.H.Delegation().CancelAsync(McpClient, queued, _ct);
        var again = await t.H.Delegation().CancelAsync(McpClient, queued, _ct);

        Assert.Contains("cancelled: Cancelled before it started.", cancelled, StringComparison.Ordinal);
        Assert.Contains("It had already ended, so nothing was cancelled.", again, StringComparison.Ordinal);
        Assert.Equal(AgentTaskStatus.Cancelled, (await t.H.Tasks.GetAsync(queued, _ct))!.Status);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The condition did not hold in time.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class ChainComparer : IEqualityComparer<AgentCallChain>
    {
        public bool Equals(AgentCallChain? x, AgentCallChain? y) =>
            x is not null && y is not null && (x.TaskId, x.AgentId, x.Depth) == (y.TaskId, y.AgentId, y.Depth) && x.AncestorAgentIds.SequenceEqual(y.AncestorAgentIds);

        public int GetHashCode(AgentCallChain obj) => obj.TaskId.GetHashCode();
    }
}
