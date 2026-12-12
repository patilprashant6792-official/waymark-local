using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentTaskStoreTests
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Setup(TestDatabase Db, AgentStore Agents, AgentTaskStore Tasks, long First, long Second) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private async Task<Setup> CreateAsync()
    {
        var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var first = (await agents.CreateAsync(AgentSamples.Settings(name: "first"), "owner", T1, _ct))!.Id;
        var second = (await agents.CreateAsync(AgentSamples.Settings(name: "second"), "owner", T1, _ct))!.Id;
        return new Setup(db, agents, new AgentTaskStore(db.Connections, db.Writes), first, second);
    }

    private Task<(AgentTask Task, bool Duplicate)> Queue(Setup s, long agent, string? dedupe = null, int priority = 0) =>
        s.Tasks.EnqueueAsync(new NewAgentTask(agent, "Do it.", "Shop", AgentTaskSources.Manual, dedupe, priority), T1, _ct);

    private static AgentTaskOutcome Done(AgentTaskStatus status = AgentTaskStatus.Succeeded) =>
        new(status, "Summary.", status == AgentTaskStatus.Succeeded ? null : "Error.", new AgentUsage(100, 20, 300, 5), 3, 4, "fake-model");

    [Fact]
    public async Task AQueuedTaskKeepsWhatWasAsked()
    {
        await using var s = await CreateAsync();

        var (task, duplicate) = await s.Tasks.EnqueueAsync(new NewAgentTask(s.First, "Refresh.", "Shop", AgentTaskSources.Schedule, "schedule", 5), T1, _ct);

        Assert.False(duplicate);
        Assert.Equal((s.First, "first", "Refresh.", "Shop", "schedule", "schedule", 5), (task.AgentId, task.AgentName, task.Prompt, task.Workspace, task.Source, task.DedupeKey, task.Priority));
        Assert.Equal(AgentTaskStatus.Queued, task.Status);
        Assert.Equal(T1, task.CreatedUtc);
        Assert.Equal(0, task.Attempts);
        Assert.False(task.IsFinished);
    }

    [Fact]
    public async Task ADuplicateKeyReturnsTheWaitingTaskUntilItEnds()
    {
        await using var s = await CreateAsync();
        var (first, _) = await Queue(s, s.First, "schedule");

        var (again, duplicate) = await Queue(s, s.First, "schedule");
        Assert.True(duplicate);
        Assert.Equal(first.Id, again.Id);

        var (otherAgent, otherDuplicate) = await Queue(s, s.Second, "schedule");
        Assert.False(otherDuplicate);
        Assert.NotEqual(first.Id, otherAgent.Id);

        var claimed = await s.Tasks.ClaimNextAsync([s.Second], T1, _ct);
        Assert.Equal(first.Id, claimed!.Id);
        Assert.True((await Queue(s, s.First, "schedule")).Duplicate);
        await s.Tasks.CompleteAsync(first.Id, Done(), T1, _ct);

        Assert.False((await Queue(s, s.First, "schedule")).Duplicate);
    }

    [Fact]
    public async Task ClaimTakesTheHighestPriorityThenTheOldest()
    {
        await using var s = await CreateAsync();
        var (low, _) = await Queue(s, s.First);
        var (high, _) = await Queue(s, s.Second, priority: 10);

        var claimed = await s.Tasks.ClaimNextAsync([], T1, _ct);

        Assert.Equal(high.Id, claimed!.Id);
        Assert.Equal(AgentTaskStatus.Running, claimed.Status);
        Assert.Equal(1, claimed.Attempts);
        Assert.Equal(T1, claimed.StartedUtc);
        Assert.Equal(low.Id, (await s.Tasks.ClaimNextAsync([], T1, _ct))!.Id);
    }

    [Fact]
    public async Task AnAgentRunsOneTaskAtATime()
    {
        await using var s = await CreateAsync();
        await Queue(s, s.First);
        await Queue(s, s.First);

        Assert.NotNull(await s.Tasks.ClaimNextAsync([], T1, _ct));
        Assert.Null(await s.Tasks.ClaimNextAsync([], T1, _ct));
    }

    [Fact]
    public async Task ExcludedAndSwitchedOffAgentsAreSkipped()
    {
        await using var s = await CreateAsync();
        await Queue(s, s.First);
        var (second, _) = await Queue(s, s.Second);

        await s.Agents.SetEnabledAsync(s.Second, false, "owner", T1, _ct);
        Assert.Null(await s.Tasks.ClaimNextAsync([s.First], T1, _ct));

        await s.Agents.SetEnabledAsync(s.Second, true, "owner", T1, _ct);
        Assert.Equal(second.Id, (await s.Tasks.ClaimNextAsync([s.First], T1, _ct))!.Id);
    }

    [Fact]
    public async Task CompleteWritesTheEndOnlyOfARunningTask()
    {
        await using var s = await CreateAsync();
        var (task, _) = await Queue(s, s.First);

        Assert.False(await s.Tasks.CompleteAsync(task.Id, Done(), T1, _ct));
        await s.Tasks.ClaimNextAsync([], T1, _ct);
        Assert.True(await s.Tasks.CompleteAsync(task.Id, Done(AgentTaskStatus.Failed), T1.AddMinutes(2), _ct));

        var ended = (await s.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, ended.Status);
        Assert.Equal("Error.", ended.Error);
        Assert.Equal("Summary.", ended.Summary);
        Assert.Equal(new AgentUsage(100, 20, 300, 5), ended.Usage);
        Assert.Equal((3, 4, "fake-model"), (ended.Turns, ended.ToolCalls, ended.Model));
        Assert.Equal(T1.AddMinutes(2), ended.FinishedUtc);
        Assert.True(ended.IsFinished);
    }

    [Fact]
    public async Task ATaskCannotEndAsQueuedOrRunning()
    {
        await using var s = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => s.Tasks.CompleteAsync(1, Done(AgentTaskStatus.Running), T1, _ct));
    }

    [Fact]
    public async Task OnlyAQueuedTaskCanBeCancelledThatWay()
    {
        await using var s = await CreateAsync();
        var (queued, _) = await Queue(s, s.First);
        var (running, _) = await Queue(s, s.Second);
        await s.Tasks.ClaimNextAsync([s.First], T1, _ct);

        Assert.True(await s.Tasks.CancelQueuedAsync(queued.Id, T1, _ct));
        Assert.False(await s.Tasks.CancelQueuedAsync(running.Id, T1, _ct));
        Assert.Equal(AgentTaskStatus.Cancelled, (await s.Tasks.GetAsync(queued.Id, _ct))!.Status);
    }

    [Fact]
    public async Task RequeuePutsARunningTaskBack()
    {
        await using var s = await CreateAsync();
        var (task, _) = await Queue(s, s.First);
        await s.Tasks.ClaimNextAsync([], T1, _ct);

        Assert.True(await s.Tasks.RequeueAsync(task.Id, _ct));
        Assert.False(await s.Tasks.RequeueAsync(task.Id, _ct));

        var back = (await s.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Queued, back.Status);
        Assert.Null(back.StartedUtc);
        Assert.Equal(1, back.Attempts);
    }

    [Fact]
    public async Task RecoveryRequeuesOnceThenFails()
    {
        await using var s = await CreateAsync();
        var (task, _) = await Queue(s, s.First);
        await s.Tasks.ClaimNextAsync([], T1, _ct);

        Assert.Equal(1, await s.Tasks.RecoverInterruptedAsync(2, T1, _ct));
        Assert.Equal(AgentTaskStatus.Queued, (await s.Tasks.GetAsync(task.Id, _ct))!.Status);

        await s.Tasks.ClaimNextAsync([], T1, _ct);
        Assert.Equal(1, await s.Tasks.RecoverInterruptedAsync(2, T1, _ct));
        var failed = (await s.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, failed.Status);
        Assert.Contains("Waymark stopped", failed.Error, StringComparison.Ordinal);
        Assert.Equal(0, await s.Tasks.RecoverInterruptedAsync(2, T1, _ct));
    }

    [Fact]
    public async Task ProgressIsWrittenWhileRunning()
    {
        await using var s = await CreateAsync();
        var (task, _) = await Queue(s, s.First);
        await s.Tasks.ClaimNextAsync([], T1, _ct);

        await s.Tasks.UpdateProgressAsync(task.Id, new AgentUsage(1, 2, 3, 4), 5, 6, _ct);

        var read = (await s.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(new AgentUsage(1, 2, 3, 4), read.Usage);
        Assert.Equal((5, 6), (read.Turns, read.ToolCalls));
    }

    [Fact]
    public async Task StepsKeepTheirOrderAndLongTextIsCut()
    {
        await using var s = await CreateAsync();
        var (task, _) = await Queue(s, s.First);

        await s.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolCall, "{}", "code_read"), T1, _ct);
        await s.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.ToolResult, new string('x', AgentTaskStore.MaxStepChars + 50), "code_read", true), T1, _ct);
        await s.Tasks.AppendStepAsync(999, new AgentStep(AgentStepKind.Note, "ignored"), T1, _ct);

        var steps = await s.Tasks.ListStepsAsync(task.Id, 100, _ct);
        Assert.Equal([1, 2], steps.Select(step => step.Seq));
        Assert.Equal(new AgentStep(AgentStepKind.ToolCall, "{}", "code_read"), steps[0].Step);
        Assert.True(steps[1].Step.IsError);
        Assert.Equal(AgentTaskStore.MaxStepChars, steps[1].Step.Text.Length);
        Assert.Equal(2, await s.Db.CountAsync("agent_task_steps", _ct));
    }

    [Fact]
    public async Task SummaryCountsWaitingRunningTheLastEndAndTodaysBudgetTokens()
    {
        await using var s = await CreateAsync();
        var (done, _) = await Queue(s, s.First);
        await s.Tasks.ClaimNextAsync([], T1, _ct);
        await s.Tasks.CompleteAsync(done.Id, Done(AgentTaskStatus.Failed), T1.AddMinutes(1), _ct);
        await Queue(s, s.First);
        await s.Tasks.ClaimNextAsync([s.Second], T1, _ct);
        await Queue(s, s.First);

        var summary = Assert.Single(await s.Tasks.SummarizeAsync(T1, _ct), row => row.AgentId == s.First);

        Assert.Equal((1, 1), (summary.Queued, summary.Running));
        Assert.Equal(AgentTaskStatus.Failed, summary.LastStatus);
        Assert.Equal(T1.AddMinutes(1), summary.LastFinishedUtc);
        // input 100 + output 20 + cache writes 5; cache reads are not counted against a budget.
        Assert.Equal(125, summary.TokensToday);
        Assert.Equal(125, await s.Tasks.TokensSinceAsync(s.First, T1, _ct));
        Assert.Equal(0, await s.Tasks.TokensSinceAsync(s.First, T1.AddDays(1), _ct));
        Assert.Equal(0, Assert.Single(await s.Tasks.SummarizeAsync(T1, _ct), row => row.AgentId == s.Second).Queued);
    }

    [Fact]
    public async Task ListFiltersAndPagesNewestFirst()
    {
        await using var s = await CreateAsync();
        var (a, _) = await Queue(s, s.First);
        var (b, _) = await Queue(s, s.Second);
        var (c, _) = await Queue(s, s.First);

        Assert.Equal([c.Id, b.Id, a.Id], (await s.Tasks.ListAsync(new AgentTaskQuery(), _ct)).Select(t => t.Id));
        Assert.Equal([c.Id, a.Id], (await s.Tasks.ListAsync(new AgentTaskQuery(AgentId: s.First), _ct)).Select(t => t.Id));
        Assert.Equal([a.Id], (await s.Tasks.ListAsync(new AgentTaskQuery(BeforeId: b.Id), _ct)).Select(t => t.Id));
        Assert.Empty(await s.Tasks.ListAsync(new AgentTaskQuery(Status: AgentTaskStatus.Running), _ct));
    }

    [Fact]
    public async Task PruneRemovesOnlyTasksThatEndedBeforeTheMoment()
    {
        await using var s = await CreateAsync();
        var (old, _) = await Queue(s, s.First);
        await s.Tasks.ClaimNextAsync([], T1, _ct);
        await s.Tasks.CompleteAsync(old.Id, Done(), T1, _ct);
        await s.Tasks.AppendStepAsync(old.Id, new AgentStep(AgentStepKind.Note, "x"), T1, _ct);
        var (waiting, _) = await Queue(s, s.First);

        Assert.Equal(1, await s.Tasks.PruneAsync(T1.AddDays(1), _ct));

        Assert.Null(await s.Tasks.GetAsync(old.Id, _ct));
        Assert.NotNull(await s.Tasks.GetAsync(waiting.Id, _ct));
        Assert.Equal(0, await s.Db.CountAsync("agent_task_steps", _ct));
    }

    [Fact]
    public async Task WhoAskedIsKeptWithTheTask()
    {
        await using var s = await CreateAsync();

        var (task, _) = await s.Tasks.EnqueueAsync(
            new NewAgentTask(s.Second, "Check.", null, AgentTaskSources.Agent, null, AgentPriorities.High, ParentTaskId: 41, RequestedBy: "agent:first", Depth: 2, JobId: 9),
            T1,
            _ct);
        var read = (await s.Tasks.GetAsync(task.Id, _ct))!;

        Assert.Equal((41L, "agent:first", 2, 9L, AgentPriorities.High), (read.ParentTaskId!.Value, read.RequestedBy, read.Depth, read.JobId!.Value, read.Priority));
        Assert.True(read.IsOpen);
    }

    [Fact]
    public async Task TaskWithoutAnAskerHasNoChain()
    {
        await using var s = await CreateAsync();

        var (task, _) = await Queue(s, s.First);

        Assert.Equal((null, null, 0, null), (task.ParentTaskId, task.RequestedBy, task.Depth, task.JobId));
    }

    [Fact]
    public async Task OpenTasksAreCountedPerClientAndPerParent()
    {
        await using var s = await CreateAsync();
        async Task<AgentTask> Ask(long agent, string client, long? parent) =>
            (await s.Tasks.EnqueueAsync(new NewAgentTask(agent, "x", null, AgentTaskSources.Agent, ParentTaskId: parent, RequestedBy: client), T1, _ct)).Task;
        await Ask(s.First, "agent:a", 10);
        await Ask(s.Second, "agent:a", 10);
        await Ask(s.Second, "agent:a", 11);
        await Ask(s.Second, "claude", null);
        var ended = await Ask(s.First, "agent:a", 10);
        await s.Tasks.CancelQueuedAsync(ended.Id, T1, _ct);

        Assert.Equal(3, await s.Tasks.CountOpenAsync("agent:a", null, _ct));
        Assert.Equal(2, await s.Tasks.CountOpenAsync(null, 10, _ct));
        Assert.Equal(1, await s.Tasks.CountOpenAsync("claude", null, _ct));
        Assert.Equal(0, await s.Tasks.CountOpenAsync("nobody", null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => s.Tasks.CountOpenAsync(null, null, _ct));
    }

    [Fact]
    public async Task AheadCountsTheSameAgentsQueuedTasksThatStartFirst()
    {
        await using var s = await CreateAsync();
        var (low, _) = await Queue(s, s.First, priority: 0);
        var (high, _) = await Queue(s, s.First, priority: 80);
        var (normal, _) = await Queue(s, s.First, priority: 50);
        var (sameNormal, _) = await Queue(s, s.First, priority: 50);
        await Queue(s, s.Second, priority: 100);

        Assert.Equal(0, await s.Tasks.AheadOfAsync(high.Id, _ct));
        Assert.Equal(1, await s.Tasks.AheadOfAsync(normal.Id, _ct));
        Assert.Equal(2, await s.Tasks.AheadOfAsync(sameNormal.Id, _ct));
        Assert.Equal(3, await s.Tasks.AheadOfAsync(low.Id, _ct));

        var claimed = (await s.Tasks.ClaimNextAsync([s.Second], T1, _ct))!;
        Assert.Equal(high.Id, claimed.Id);
        Assert.Null(await s.Tasks.AheadOfAsync(high.Id, _ct));
        Assert.Null(await s.Tasks.AheadOfAsync(999, _ct));
    }

    [Fact]
    public async Task ListFiltersByWhoAskedAndByParent()
    {
        await using var s = await CreateAsync();
        await s.Tasks.EnqueueAsync(new NewAgentTask(s.First, "a", null, AgentTaskSources.Agent, ParentTaskId: 5, RequestedBy: "agent:x"), T1, _ct);
        await s.Tasks.EnqueueAsync(new NewAgentTask(s.Second, "b", null, AgentTaskSources.Agent, ParentTaskId: 6, RequestedBy: "agent:x"), T1, _ct);
        await s.Tasks.EnqueueAsync(new NewAgentTask(s.Second, "c", null, AgentTaskSources.Api, RequestedBy: "claude"), T1, _ct);

        Assert.Equal(["b", "a"], (await s.Tasks.ListAsync(new AgentTaskQuery(RequestedBy: "agent:x"), _ct)).Select(t => t.Prompt));
        Assert.Equal(["b"], (await s.Tasks.ListAsync(new AgentTaskQuery(ParentTaskId: 6), _ct)).Select(t => t.Prompt));
        Assert.Equal(["c"], (await s.Tasks.ListAsync(new AgentTaskQuery(AgentId: s.Second, RequestedBy: "claude"), _ct)).Select(t => t.Prompt));
    }
}
