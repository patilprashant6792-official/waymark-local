using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Tests.Agents;

/// <summary>What was spent stays spent: over a restart of Waymark, and when the agent that spent it is deleted.</summary>
public sealed class AgentSpendingTests
{
    private static readonly DateTimeOffset Morning = new(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Today = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private async Task<AgentTask> StartAsync(AgentHarness h, DateTimeOffset at, long tokens)
    {
        var task = (await h.Tasks.ClaimNextAsync([], at, _ct))!;
        await h.Tasks.UpdateProgressAsync(task.Id, new AgentUsage(tokens, 0, 5, 0), 2, 3, _ct);
        return task;
    }

    private Task EndAsync(AgentHarness h, long taskId, DateTimeOffset at, long tokens) =>
        h.Tasks.CompleteAsync(taskId, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "Done.", null, new AgentUsage(tokens, 0, 0, 0), 1, 0, "fake-model", AgentEndReason.Done), at, _ct);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothPartsOfARestartedTaskCount(bool crashed)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Go.", null, AgentTaskSources.Manual), Morning, _ct);
        var task = await StartAsync(h, Morning, 500_000);

        Assert.True(crashed ? await h.Tasks.RecoverInterruptedAsync(3, Morning, _ct) == 1 : await h.Tasks.RequeueAsync(task.Id, _ct));
        Assert.Equal(500_000, await h.Tasks.TokensSinceAsync(agent.Id, Today, _ct));
        Assert.Equal(500_000, (await h.Tasks.SummarizeAsync(Today, _ct)).Single().TokensToday);

        await StartAsync(h, Morning.AddMinutes(1), 10);
        await EndAsync(h, task.Id, Morning.AddMinutes(2), 15);

        Assert.Equal(500_015, await h.Tasks.TokensSinceAsync(agent.Id, Today, _ct));
        var ended = (await h.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(new AgentUsage(500_015, 0, 5, 0), ended.Usage);
        Assert.Equal(ended.Usage, (await h.Trail.ListByTasksAsync([task.Id], _ct)).Single().Task.Usage);
    }

    [Fact]
    public async Task EveryPartCountsForTheDayItStarted()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Go.", null, AgentTaskSources.Manual), Morning, _ct);
        var task = await StartAsync(h, Morning.AddDays(-1), 300);
        await h.Tasks.RequeueAsync(task.Id, _ct);
        await StartAsync(h, Morning, 20);
        // Twice at the same moment, as after a clock that was set back.
        await h.Tasks.RequeueAsync(task.Id, _ct);
        await StartAsync(h, Morning, 3);
        await h.Tasks.RequeueAsync(task.Id, _ct);

        Assert.Equal(23, await h.Tasks.TokensSinceAsync(agent.Id, Today, _ct));
        Assert.Equal(323, await h.Tasks.TokensSinceAsync(agent.Id, Today.AddDays(-1), _ct));
    }

    [Fact]
    public async Task WhatWasSpentIsListedDayByDay()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var other = await h.AgentAsync(_ct, AgentSamples.Settings(name: "other"));
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Go.", null, AgentTaskSources.Manual), Morning, _ct);
        foreach (var (at, tokens) in new[] { (Morning.AddDays(-9), 1L), (Morning.AddDays(-2), 300L), (Morning, 20L), (Morning.AddHours(1), 3L) })
        {
            var task = await StartAsync(h, at, tokens);
            await h.Tasks.RequeueAsync(task.Id, _ct);
        }

        var days = await h.Tasks.TokensByDayAsync(agent.Id, Today.AddDays(-6), _ct);

        Assert.Equal([new AgentDayTokens(new DateOnly(2026, 12, 28), 300), new AgentDayTokens(new DateOnly(2026, 12, 30), 23)], days);
        Assert.Empty(await h.Tasks.TokensByDayAsync(other.Id, Today.AddDays(-6), _ct));
    }

    [Fact]
    public async Task TheLastDaysEndWithTodayAndQuietDaysAreThere()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Go.", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        await StartAsync(h, DateTimeOffset.UtcNow, 40);

        var days = await h.Admin().TokensByDayAsync(agent.Id, 7, _ct);

        Assert.Equal(7, days.Count);
        Assert.Equal(40, days.Sum(day => day.Tokens));
        Assert.True(days[^1].Day >= days[0].Day.AddDays(6));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => h.Admin().TokensByDayAsync(agent.Id, 0, _ct));
    }

    [Fact]
    public async Task ATaskThatWaitsAgainHoldsItsAgentBackOnceTheBudgetIsSpent()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings(limits: AgentRules.DefaultLimits with { DailyTokenBudget = 100 }));
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Go.", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var task = await StartAsync(h, DateTimeOffset.UtcNow, 100);
        await h.Tasks.RequeueAsync(task.Id, _ct);

        Assert.Equal([agent.Id], await h.Worker().ExcludedAgentsAsync(_ct));
    }

    [Fact]
    public async Task TheDaysTotalDoesNotShrinkWithADeletedAgent()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var temporary = await h.AgentAsync(_ct, AgentSamples.Settings(name: "tmp-scan"));
        await h.Db.ExecuteAsync($"UPDATE agents SET idle_minutes = 60, made_by = 'claude' WHERE id = {temporary.Id}", _ct);
        var permanent = await h.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer"));
        var now = DateTimeOffset.UtcNow;
        foreach (var (agent, tokens) in new[] { (temporary, 40L), (permanent, 7L) })
        {
            await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Go.", null, AgentTaskSources.Manual), now, _ct);
            var task = await StartAsync(h, now, tokens);
            await h.Tasks.RequeueAsync(task.Id, _ct);
            await StartAsync(h, now.AddMilliseconds(1), 0);
            await EndAsync(h, task.Id, now, tokens);
        }

        var admin = h.Admin();
        async Task<long> TotalAsync() => AgentsView.Pulse(await admin.OverviewAsync(_ct), [], 0, await admin.SpentByDeletedAsync(_ct)).TokensToday;
        Assert.Equal(94, await TotalAsync());
        await h.Agents.DeleteAsync(temporary.Id, _ct);
        await h.Agents.DeleteAsync(permanent.Id, _ct);

        Assert.Equal(94, await TotalAsync());
        // Only temporary agents spend from the budget they share.
        Assert.Equal(80, await h.Agents.TemporaryTokensAsync(AgentWorker.StartOfDay(now), _ct));
        Assert.Equal(0, await h.Agents.DeletedTokensAsync(AgentWorker.StartOfDay(now).AddDays(1), _ct));
    }
}
