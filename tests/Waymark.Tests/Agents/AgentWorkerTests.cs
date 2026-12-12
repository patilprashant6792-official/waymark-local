using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Core.Settings;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentWorkerTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static async Task WaitForAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The condition did not hold in time.");
            }

            await Task.Delay(25, ct);
        }
    }

    [Fact]
    public async Task ADueJobIsQueuedOnceAndNotPiledUp()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var past = DateTimeOffset.UtcNow.AddHours(-3);
        var job = (await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(cron: null, every: 30, workspace: "Shop"), past, "test", past, _ct))!;
        var worker = h.Worker();

        // Due for three hours (six missed times): queued once, then moved on from now.
        Assert.Equal(1, await worker.QueueDueJobsAsync(_ct));
        Assert.Equal(0, await worker.QueueDueJobsAsync(_ct));

        var queued = Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(AgentId: agent.Id), _ct));
        Assert.Equal((AgentTaskSources.Schedule, job.DedupeKey, "Shop", job.Id, AgentPriorities.Job), (queued.Source, queued.DedupeKey, queued.Workspace, queued.JobId, queued.Priority));
        var after = (await h.Jobs.GetAsync(job.Id, _ct))!;
        Assert.NotNull(after.LastRunUtc);
        Assert.InRange(after.NextRunUtc!.Value, DateTimeOffset.UtcNow.AddMinutes(29), DateTimeOffset.UtcNow.AddMinutes(31));

        // Due again while the last one still waits: skipped as a duplicate, and the job moves on.
        await h.Jobs.MarkRunAsync(job.Id, past, DateTimeOffset.UtcNow.AddMinutes(-1), _ct);
        Assert.Equal(0, await worker.QueueDueJobsAsync(_ct));
        Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(AgentId: agent.Id), _ct));
    }

    [Fact]
    public async Task AgentsWithoutAKeyABlockedProviderOrASpentBudgetWait()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var ready = await h.AgentAsync(_ct, AgentSamples.Settings(name: "ready"));
        var unknown = await h.AgentAsync(_ct, AgentSamples.Settings(name: "unknown", provider: "gone"));
        var spent = await h.AgentAsync(_ct, AgentSamples.Settings(name: "spent", limits: AgentRules.DefaultLimits with { DailyTokenBudget = 100 }));
        var task = await h.ClaimedTaskAsync(spent, _ct);
        await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "ok", null, new AgentUsage(90, 20, 0, 0), 1, 0, "m"), DateTimeOffset.UtcNow, _ct);
        var worker = h.Worker();

        Assert.Equal([unknown.Id, spent.Id], (await worker.ExcludedAgentsAsync(_ct)).Order());

        h.Health.ReportFailure("fake", ModelFailure.Unauthorized, null, "401");
        Assert.Contains(ready.Id, await worker.ExcludedAgentsAsync(_ct));

        h.Health.ReportOk("fake");
        await h.Keys.ClearAsync("fake", "test", _ct);
        Assert.Contains(ready.Id, await worker.ExcludedAgentsAsync(_ct));
    }

    [Fact]
    public async Task TheWorkerRunsAQueuedTaskToTheEnd()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("Done.")), _ct);
        var agent = await h.AgentAsync(_ct);
        var outcome = await h.Queue.EnqueueAsync(new NewAgentTask(agent.Id, "Refresh.", "Shop", AgentTaskSources.Manual), _ct);
        var worker = h.Worker();

        await worker.StartAsync(_ct);
        try
        {
            await WaitForAsync(async () => (await h.Tasks.GetAsync(outcome.Task!.Id, _ct))!.IsFinished, _ct);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Equal(AgentTaskStatus.Succeeded, (await h.Tasks.GetAsync(outcome.Task!.Id, _ct))!.Status);
    }

    [Fact]
    public async Task AtStartTasksLeftRunningAreRecovered()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("Done.")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);
        var worker = h.Worker();

        await worker.StartAsync(_ct);
        try
        {
            await WaitForAsync(async () => (await h.Tasks.GetAsync(task.Id, _ct))!.IsFinished, _ct);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Succeeded, ended.Status);
        Assert.Equal(2, ended.Attempts);
    }

    [Fact]
    public async Task NothingStartsWhileWaymarkIsPaused()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("Done.")), _ct);
        await h.Config.SetAsync(SettingScope.Global, SettingKeys.Paused, JsonSerializer.Serialize(true), "test", _ct);
        var outcome = await h.Queue.EnqueueAsync(new NewAgentTask((await h.AgentAsync(_ct)).Id, "Refresh.", null, AgentTaskSources.Manual), _ct);
        var worker = h.Worker();

        await worker.StartAsync(_ct);
        await Task.Delay(400, _ct);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(AgentTaskStatus.Queued, (await h.Tasks.GetAsync(outcome.Task!.Id, _ct))!.Status);
        Assert.Empty(h.Provider.Requests);
    }

    [Fact]
    public async Task PausingStopsARunningTask()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("never"));
        await using var h = await AgentHarness.CreateAsync(provider, _ct);
        provider.Before = async ct =>
        {
            await h.Config.SetAsync(SettingScope.Global, SettingKeys.Paused, JsonSerializer.Serialize(true), "test", CancellationToken.None);
            await Task.Delay(Timeout.Infinite, ct);
        };
        var outcome = await h.Queue.EnqueueAsync(new NewAgentTask((await h.AgentAsync(_ct)).Id, "Refresh.", null, AgentTaskSources.Manual), _ct);
        var worker = h.Worker();

        await worker.StartAsync(_ct);
        try
        {
            await WaitForAsync(async () => (await h.Tasks.GetAsync(outcome.Task!.Id, _ct))!.IsFinished, _ct);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var ended = (await h.Tasks.GetAsync(outcome.Task!.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Cancelled, ended.Status);
        Assert.Contains("paused", ended.Error, StringComparison.Ordinal);
    }
    [Fact]
    public async Task InStdioModeTheWorkerStartsNothing()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("Done.")), _ct, options: AgentOptions.Defaults(mcpAvailable: false));
        var outcome = await h.Queue.EnqueueAsync(new NewAgentTask((await h.AgentAsync(_ct)).Id, "Refresh.", null, AgentTaskSources.Manual), _ct);
        var worker = h.Worker();

        await worker.StartAsync(_ct);
        await Task.Delay(200, _ct);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(AgentTaskStatus.Queued, (await h.Tasks.GetAsync(outcome.Task!.Id, _ct))!.Status);
    }

    [Fact]
    public void TheDayStartsAtMidnightUtc() =>
        Assert.Equal(
            new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero),
            AgentWorker.StartOfDay(new DateTimeOffset(2026, 12, 12, 5, 30, 0, TimeSpan.FromHours(5.5))));

    [Theory]
    [InlineData(0, 0, 2, true)]
    [InlineData(1, 0, 2, true)]
    [InlineData(2, 0, 2, false)]
    [InlineData(2, 1, 2, true)]   // one of the two waits: its place is free
    [InlineData(3, 2, 2, true)]
    [InlineData(4, 2, 2, false)]
    [InlineData(7, 7, 2, true)]   // all wait, below the hard cap
    [InlineData(8, 8, 2, false)]  // the hard cap: MaxConcurrent x MaxRunsFactor
    [InlineData(1, 5, 2, true)]   // a stale wait count never makes room negative
    public void RoomCountsOnlyRunsThatAreNotWaiting(int running, int waiting, int max, bool room) =>
        Assert.Equal(room, AgentWorker.HasRoom(running, waiting, max));

    [Fact]
    public async Task ADisabledJobOrAJobOfASwitchedOffAgentQueuesNothingButMovesOn()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var off = await h.AgentAsync(_ct, AgentSamples.Settings(name: "off", enabled: false));
        var on = await h.AgentAsync(_ct);
        var past = DateTimeOffset.UtcNow.AddMinutes(-1);
        var offAgentJob = (await h.Jobs.CreateAsync(off.Id, AgentSamples.Job(cron: null, every: 30), past, "test", past, _ct))!;
        await h.Jobs.CreateAsync(on.Id, AgentSamples.Job(cron: null, every: 30, enabled: false), past, "test", past, _ct);

        Assert.Equal(0, await h.Worker().QueueDueJobsAsync(_ct));

        Assert.Empty(await h.Tasks.ListAsync(new AgentTaskQuery(), _ct));
        Assert.True((await h.Jobs.GetAsync(offAgentJob.Id, _ct))!.NextRunUtc > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task AJobThatCannotQueueMovesOnInsteadOfBlocking()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var past = DateTimeOffset.UtcNow.AddMinutes(-1);
        var job = (await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(cron: null, every: 30, workspace: "Gone"), past, "test", past, _ct))!;

        Assert.Equal(0, await h.Worker().QueueDueJobsAsync(_ct));

        var after = (await h.Jobs.GetAsync(job.Id, _ct))!;
        Assert.NotNull(after.LastRunUtc);
        Assert.True(after.NextRunUtc > DateTimeOffset.UtcNow);
    }
}
