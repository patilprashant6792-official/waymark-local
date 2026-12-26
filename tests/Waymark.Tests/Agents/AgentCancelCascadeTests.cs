using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>Cancelling a task takes the work it handed on with it, at every level, so no agent keeps working for an answer nobody reads.</summary>
public sealed class AgentCancelCascadeTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static async Task<(AgentTask Top, AgentTask Child, AgentTask Grandchild)> TreeAsync(AgentHarness h, AgentDefinition agent, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var (top, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "top", null, AgentTaskSources.Manual), now, ct);
        var (child, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "child", null, AgentTaskSources.Agent, ParentTaskId: top.Id, Depth: 1), now, ct);
        var (grandchild, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "grandchild", null, AgentTaskSources.Agent, ParentTaskId: child.Id, Depth: 2), now, ct);
        return (top, child, grandchild);
    }

    [Fact]
    public async Task CancellingAQueuedTaskCancelsEveryQueuedTaskBelowIt()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var (top, child, grandchild) = await TreeAsync(h, await h.AgentAsync(_ct), _ct);

        var outcome = await h.Queue.CancelTreeAsync(top.Id, _ct);

        Assert.Equal(new AgentCancelOutcome(true, 2), outcome);
        Assert.Equal(AgentEndReason.CancelledByOwner, (await h.Tasks.GetAsync(top.Id, _ct))!.EndReason);
        Assert.Equal(AgentEndReason.CancelledWithParent, (await h.Tasks.GetAsync(child.Id, _ct))!.EndReason);
        Assert.Equal(AgentEndReason.CancelledWithParent, (await h.Tasks.GetAsync(grandchild.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task EachCancelledTaskIsAnnounced()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var (top, child, grandchild) = await TreeAsync(h, await h.AgentAsync(_ct), _ct);
        var announced = new List<long>();
        using var subscription = h.Events.Subscribe<AgentTaskChanged>(change =>
        {
            lock (announced)
            {
                announced.Add(change.TaskId);
            }

            return ValueTask.CompletedTask;
        });

        await h.Queue.CancelTreeAsync(top.Id, _ct);

        Assert.Equal(new[] { top.Id, child.Id, grandchild.Id }.Order(), announced.Order());
    }

    [Fact]
    public async Task ARunningTaskBelowIsAskedToStopAsCancelledWithItsParent()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);

        // One task per agent runs at a time, so the child belongs to a second agent to be running alongside its parent.
        var helper = await h.AgentAsync(_ct, AgentSamples.Settings(name: "helper-agent"));
        var (top, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "top", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var (child, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(helper.Id, "child", null, AgentTaskSources.Agent, ParentTaskId: top.Id, Depth: 1), DateTimeOffset.UtcNow, _ct);
        Assert.Equal(top.Id, (await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!.Id);
        Assert.Equal(child.Id, (await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!.Id);
        using var topRun = h.Runs.Begin(top.Id, agent.Id, TimeSpan.FromMinutes(5), CancellationToken.None);
        using var childRun = h.Runs.Begin(child.Id, helper.Id, TimeSpan.FromMinutes(5), CancellationToken.None);

        var outcome = await h.Queue.CancelTreeAsync(top.Id, _ct);

        Assert.Equal(new AgentCancelOutcome(true, 1), outcome);
        Assert.True(topRun.Token.IsCancellationRequested);
        Assert.Equal(AgentStopReason.Owner, topRun.Reason);
        Assert.True(childRun.Token.IsCancellationRequested);
        Assert.Equal(AgentStopReason.ParentCancelled, childRun.Reason);
    }

    [Fact]
    public async Task AFinishedTaskBelowIsLeftAsItEnded()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var (top, child, grandchild) = await TreeAsync(h, await h.AgentAsync(_ct), _ct);
        await h.Tasks.CancelQueuedAsync(child.Id, DateTimeOffset.UtcNow, _ct);

        var outcome = await h.Queue.CancelTreeAsync(top.Id, _ct);

        // The child had ended on its own; the grandchild under it was still open, so it goes.
        Assert.Equal(new AgentCancelOutcome(true, 1), outcome);
        Assert.Equal(AgentEndReason.CancelledByOwner, (await h.Tasks.GetAsync(child.Id, _ct))!.EndReason);
        Assert.Equal(AgentEndReason.CancelledWithParent, (await h.Tasks.GetAsync(grandchild.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task OtherTasksAreNotTouched()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var (top, _, _) = await TreeAsync(h, agent, _ct);
        var (other, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "other", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);

        await h.Queue.CancelTreeAsync(top.Id, _ct);

        Assert.Equal(AgentTaskStatus.Queued, (await h.Tasks.GetAsync(other.Id, _ct))!.Status);
    }

    [Fact]
    public async Task CancelStillAnswersWhetherTheTaskItselfWasCancelled()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var (top, child, _) = await TreeAsync(h, await h.AgentAsync(_ct), _ct);

        Assert.True(await h.Queue.CancelAsync(top.Id, _ct));
        Assert.False(await h.Queue.CancelAsync(top.Id, _ct));
        Assert.Equal((AgentTaskStatus.Cancelled, AgentEndReason.CancelledWithParent), ((await h.Tasks.GetAsync(child.Id, _ct))!.Status, (await h.Tasks.GetAsync(child.Id, _ct))!.EndReason));
        // Taken back by whoever asked for it, not by the owner.
        Assert.Equal((AgentEndReason.CancelledByCaller, "Cancelled before it started."), ((await h.Tasks.GetAsync(top.Id, _ct))!.EndReason, (await h.Tasks.GetAsync(top.Id, _ct))!.Error));
    }

    [Fact]
    public async Task AMissingTaskCancelsNothing()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        Assert.Equal(new AgentCancelOutcome(false, 0), await h.Queue.CancelTreeAsync(999, _ct));
    }

    [Fact]
    public async Task TheOwnersCancelReportsTheCascadeAndAuditsIt()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var (top, _, _) = await TreeAsync(h, await h.AgentAsync(_ct), _ct);

        var outcome = await h.Admin().CancelTaskAsync(top.Id, _ct);

        Assert.Equal(new AgentCancelOutcome(true, 2), outcome);
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "agent.task.cancelled" && entry.ArgsRedacted!.Contains("and 2 handed on", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOwnersCancelOfAnEndedOrMissingTaskDoesNothing()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var (top, _, _) = await TreeAsync(h, await h.AgentAsync(_ct), _ct);
        await h.Tasks.CancelQueuedAsync(top.Id, DateTimeOffset.UtcNow, _ct);

        Assert.Equal(new AgentCancelOutcome(false, 0), await h.Admin().CancelTaskAsync(top.Id, _ct));
        Assert.Equal(new AgentCancelOutcome(false, 0), await h.Admin().CancelTaskAsync(999, _ct));
        Assert.DoesNotContain(h.Audit.Entries, entry => entry.Action == "agent.task.cancelled");
    }
}
