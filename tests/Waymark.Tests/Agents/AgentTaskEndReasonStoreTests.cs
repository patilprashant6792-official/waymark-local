using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

/// <summary>
/// What the task store keeps for the redesigned pages: why each task ended, the activity filters, the open work below a task (for the cancel
/// cascade) and the owner's recent prompts (for Give work's "Again").
/// </summary>
public sealed class AgentTaskEndReasonStoreTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigrationAddsTheEndReasonColumn()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        Assert.Equal(1, await h.Db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_table_info('agent_tasks') WHERE name = 'end_reason'", _ct));
    }

    [Fact]
    public async Task TheMigrationRunsOnADatabaseAtTheVersionBeforeAndKeepsTheTasks()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Keep me.", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        await h.Db.UndoEndReasonMigrationAsync(_ct);

        await h.Db.CreateMigrator().MigrateAsync(_ct);

        var task = Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(), _ct));
        Assert.Equal("Keep me.", task.Prompt);
        Assert.Null(task.EndReason);
    }

    [Theory]
    [InlineData(AgentEndReason.Done, AgentTaskStatus.Succeeded)]
    [InlineData(AgentEndReason.TurnLimit, AgentTaskStatus.Failed)]
    [InlineData(AgentEndReason.CancelledWithParent, AgentTaskStatus.Cancelled)]
    [InlineData(AgentEndReason.CancelledByCaller, AgentTaskStatus.Cancelled)]
    public async Task ATaskEndsWithItsReasonAndReadsItBack(AgentEndReason reason, AgentTaskStatus status)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        Assert.True(await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(status, "s", null, AgentUsage.Zero, 1, 0, "fake-model", reason), DateTimeOffset.UtcNow, _ct));

        var read = await h.Tasks.GetAsync(task.Id, _ct);
        Assert.Equal(reason, read!.EndReason);
        Assert.Equal(status, read.Status);
    }

    [Fact]
    public async Task AnEndingWithoutAReasonReadsBackAsNone()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Failed, null, "x", AgentUsage.Zero, 0, 0, null), DateTimeOffset.UtcNow, _ct);

        Assert.Null((await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task AReasonThisVersionDoesNotKnowReadsBackAsNoneNotAnError()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);
        await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Failed, null, "x", AgentUsage.Zero, 0, 0, null, AgentEndReason.ModelError), DateTimeOffset.UtcNow, _ct);
        await h.Db.ExecuteAsync($"UPDATE agent_tasks SET end_reason = 'from-a-later-version' WHERE id = {task.Id}", _ct);

        var read = await h.Tasks.GetAsync(task.Id, _ct);

        Assert.NotNull(read);
        Assert.Null(read.EndReason);
    }

    [Fact]
    public async Task CancellingAQueuedTaskRecordsWhoCancelledIt()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var (mine, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "one", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var (below, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "two", null, AgentTaskSources.Agent, ParentTaskId: mine.Id, Depth: 1), DateTimeOffset.UtcNow, _ct);

        Assert.True(await h.Tasks.CancelQueuedAsync(mine.Id, DateTimeOffset.UtcNow, _ct));
        Assert.True(await h.Tasks.CancelQueuedAsync(below.Id, DateTimeOffset.UtcNow, _ct, AgentEndReason.CancelledWithParent));

        var first = (await h.Tasks.GetAsync(mine.Id, _ct))!;
        var second = (await h.Tasks.GetAsync(below.Id, _ct))!;
        Assert.Equal((AgentTaskStatus.Cancelled, AgentEndReason.CancelledByOwner, "Cancelled before it started."), (first.Status, first.EndReason, first.Error));
        Assert.Equal((AgentTaskStatus.Cancelled, AgentEndReason.CancelledWithParent, "Cancelled with the task that handed it on, before it started."), (second.Status, second.EndReason, second.Error));
    }

    [Fact]
    public async Task ARunningTaskIsNotCancelledByTheQueuedCancel()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        Assert.False(await h.Tasks.CancelQueuedAsync(task.Id, DateTimeOffset.UtcNow, _ct));
        Assert.Null((await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task ATaskInterruptedTooOftenFailsAsInterrupted()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        Assert.Equal(1, await h.Tasks.RecoverInterruptedAsync(1, DateTimeOffset.UtcNow, _ct));

        var read = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, read.Status);
        Assert.Equal(AgentEndReason.Interrupted, read.EndReason);
    }

    [Fact]
    public async Task ATaskRequeuedAfterAnInterruptionHasNoReasonYet()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);

        await h.Tasks.RecoverInterruptedAsync(5, DateTimeOffset.UtcNow, _ct);

        var read = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Queued, read.Status);
        Assert.Null(read.EndReason);
    }

    [Fact]
    public async Task TheActivityFiltersKeepOneSourceOpenTasksOrOneJob()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var job = (await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(), null, "test", DateTimeOffset.UtcNow, _ct))!;
        var (manual, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "manual", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var (scheduled, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "scheduled", null, AgentTaskSources.Schedule, JobId: job.Id), DateTimeOffset.UtcNow, _ct);
        var (done, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "done", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        await h.Tasks.CancelQueuedAsync(done.Id, DateTimeOffset.UtcNow, _ct);

        var bySource = await h.Tasks.ListAsync(new AgentTaskQuery(Source: AgentTaskSources.Schedule), _ct);
        var open = await h.Tasks.ListAsync(new AgentTaskQuery(OpenOnly: true), _ct);
        var byJob = await h.Tasks.ListAsync(new AgentTaskQuery(JobId: job.Id), _ct);
        var all = await h.Tasks.ListAsync(new AgentTaskQuery(), _ct);

        Assert.Equal([scheduled.Id], bySource.Select(task => task.Id));
        Assert.Equal([scheduled.Id, manual.Id], open.Select(task => task.Id));
        Assert.Equal([scheduled.Id], byJob.Select(task => task.Id));
        Assert.Equal(3, all.Count);
    }

    [Fact]
    public async Task TheOpenWorkBelowATaskIsFoundAtEveryLevelAndTheEndedIsLeftOut()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var now = DateTimeOffset.UtcNow;
        var (top, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "top", null, AgentTaskSources.Manual), now, _ct);
        var (child, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "child", null, AgentTaskSources.Agent, ParentTaskId: top.Id, Depth: 1), now, _ct);
        var (grandchild, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "grandchild", null, AgentTaskSources.Agent, ParentTaskId: child.Id, Depth: 2), now, _ct);
        var (ended, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "ended", null, AgentTaskSources.Agent, ParentTaskId: top.Id, Depth: 1), now, _ct);
        var (underEnded, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "under the ended one", null, AgentTaskSources.Agent, ParentTaskId: ended.Id, Depth: 2), now, _ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "elsewhere", null, AgentTaskSources.Manual), now, _ct);
        await h.Tasks.CancelQueuedAsync(ended.Id, now, _ct);

        var below = await h.Tasks.ListOpenDescendantsAsync(top.Id, _ct);

        // Level by level: the child, then what lies under the child and under the ended task, whose own open work is still found.
        Assert.Equal([child.Id, grandchild.Id, underEnded.Id], below.Select(task => task.Id));
    }

    [Fact]
    public async Task ATaskWithNothingBelowItHasNoOpenDescendants()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var (task, _) = await h.Tasks.EnqueueAsync(new NewAgentTask((await h.AgentAsync(_ct)).Id, "alone", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);

        Assert.Empty(await h.Tasks.ListOpenDescendantsAsync(task.Id, _ct));
        Assert.Empty(await h.Tasks.ListOpenDescendantsAsync(999, _ct));
    }

    [Fact]
    public async Task ALoopOfParentLinksEndsTheWalkInsteadOfRunningForever()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var (a, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "a", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var (b, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "b", null, AgentTaskSources.Agent, ParentTaskId: a.Id, Depth: 1), DateTimeOffset.UtcNow, _ct);

        // A damaged row: a points back at b, and b at a. Waymark never writes this; the walk must still end.
        await h.Db.ExecuteAsync($"UPDATE agent_tasks SET parent_task_id = {b.Id} WHERE id = {a.Id}", _ct);

        var below = await h.Tasks.ListOpenDescendantsAsync(a.Id, _ct);

        Assert.Equal([b.Id], below.Select(task => task.Id));
    }

    [Fact]
    public async Task RecentPromptsAreTheOwnersOwnNewestFirstWithoutRepeats()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var other = await h.AgentAsync(_ct, AgentSamples.Settings(name: "other-agent"));
        var now = DateTimeOffset.UtcNow;
        foreach (var prompt in new[] { "first", "second", "first", "third" })
        {
            var (task, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, prompt, null, AgentTaskSources.Manual), now, _ct);
            await h.Tasks.CancelQueuedAsync(task.Id, now, _ct);
        }

        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "from a job", null, AgentTaskSources.Schedule), now, _ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(other.Id, "for another agent", null, AgentTaskSources.Manual), now, _ct);

        Assert.Equal(["third", "first", "second"], await h.Tasks.RecentPromptsAsync(agent.Id, 5, _ct));
        Assert.Equal(["third", "first"], await h.Tasks.RecentPromptsAsync(agent.Id, 2, _ct));
        Assert.Equal(["third"], await h.Tasks.RecentPromptsAsync(agent.Id, 0, _ct));
        Assert.Empty(await h.Tasks.RecentPromptsAsync(999, 3, _ct));
    }
}
