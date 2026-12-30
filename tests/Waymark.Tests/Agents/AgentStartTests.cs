using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>What happens between the moment a task is claimed and its first step: a stop is kept, and what the owner changed while it waited holds.</summary>
public sealed class AgentStartTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private async Task<(AgentHarness H, AgentTask Task)> ClaimedAsync(AgentSettings? settings = null)
    {
        var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("never")), _ct);
        return (h, await h.ClaimedTaskAsync(await h.AgentAsync(_ct, settings), _ct));
    }

    [Fact]
    public async Task ACancelBeforeTheRunBeginsStopsIt()
    {
        var (h, task) = await ClaimedAsync();
        await using var _ = h;

        Assert.True(await h.Queue.CancelAsync(task.Id, _ct));
        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal((AgentTaskStatus.Cancelled, AgentEndReason.CancelledByCaller), (ended.Status, ended.EndReason));
        Assert.Empty(h.Provider.Requests);
        Assert.Equal((0, 0), (h.Grants.Count, h.Runs.Count));
    }

    [Fact]
    public async Task TheOwnersStopThenIsKeptToo()
    {
        var (h, task) = await ClaimedAsync();
        await using var _ = h;

        Assert.True((await h.Admin().CancelTaskAsync(task.Id, _ct)).Cancelled);
        await h.Executor.RunAsync(task, _ct);

        Assert.Equal(AgentEndReason.CancelledByOwner, (await h.Tasks.GetAsync(task.Id, _ct))!.EndReason);
    }

    [Fact]
    public async Task AnAgentDeletedBeforeTheRunBeginsNeverWorks()
    {
        var (h, task) = await ClaimedAsync();
        await using var _ = h;

        Assert.True(await h.Admin().DeleteAsync(task.AgentId, _ct));
        await h.Executor.RunAsync(task, _ct);

        Assert.Empty(h.Provider.Requests);
        Assert.Null(await h.Tasks.GetAsync(task.Id, _ct));
        Assert.Equal(0, h.Runs.Count);
    }

    [Fact]
    public async Task ATaskThatEndedIsNotStoppedLater()
    {
        var (h, task) = await ClaimedAsync();
        await using var _ = h;
        await h.Executor.RunAsync(task, _ct);

        Assert.False(await h.Queue.CancelAsync(task.Id, _ct));
        Assert.False(h.Runs.ForgetStop(task.Id));
    }

    [Fact]
    public void ARunTakesTheStopThatCameBeforeItOnce()
    {
        var runs = new AgentRuns();
        runs.StopWhenItBegins(7, AgentStopReason.Paused);
        runs.StopWhenItBegins(7, AgentStopReason.Owner);

        using (var stopped = runs.Begin(7, 1, _ct))
        {
            Assert.Equal((true, AgentStopReason.Paused), (stopped.Token.IsCancellationRequested, stopped.Reason));
        }

        using var again = runs.Begin(7, 1, _ct);
        Assert.False(again.Token.IsCancellationRequested);
        runs.StopWhenItBegins(7, AgentStopReason.Caller);
        Assert.Equal(AgentStopReason.Caller, again.Reason);
        Assert.False(runs.ForgetStop(7));
    }

    [Fact]
    public void TheTimeLimitRunsOnlyOnceStartedAndIsStartedOnce()
    {
        var runs = new AgentRuns();
        using var run = runs.Begin(7, 1, _ct);
        Assert.Equal(TimeSpan.Zero, run.TimeLimit);

        run.StartTimer(TimeSpan.FromMinutes(5));

        Assert.Equal(TimeSpan.FromMinutes(5), run.TimeLimit);
        Assert.Throws<InvalidOperationException>(() => run.StartTimer(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task AWorkspaceTakenAwayWhileTheTaskWaitedIsNotReached()
    {
        var (h, task) = await ClaimedAsync(AgentSamples.Settings(workspaces: ["Shop", "Api"]));
        await using var _ = h;
        var agent = (await h.Agents.GetAsync(task.AgentId, _ct))!;
        await h.Agents.UpdateAsync(agent.Id, agent.Settings with { Workspaces = ["Api"] }, "admin", DateTimeOffset.UtcNow, _ct);

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal((AgentTaskStatus.Failed, AgentEndReason.WorkspaceTaken, agent.Settings.Model), (ended.Status, ended.EndReason, ended.Model));
        Assert.Contains("may no longer work in 'Shop'", ended.Error, StringComparison.Ordinal);
        Assert.Contains("It works in Api.", ended.Error, StringComparison.Ordinal);
        Assert.Null(h.Factory.Grant);
        Assert.Empty(h.Provider.Requests);
    }

    [Fact]
    public async Task AWorkspaceSwitchedOffWhileTheTaskWaitedIsNotReached()
    {
        var (h, task) = await ClaimedAsync();
        await using var _ = h;
        await h.Workspaces.SetEnabledAsync(1, false, _ct);

        await h.Executor.RunAsync(task, _ct);

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentEndReason.WorkspaceTaken, ended.EndReason);
        Assert.Contains("removed or switched off", ended.Error, StringComparison.Ordinal);
        Assert.Empty(h.Provider.Requests);
    }
}
