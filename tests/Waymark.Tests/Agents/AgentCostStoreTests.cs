using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>What the runs cost, in SQLite: added up by start, model and price, told how the run ended, and kept when the run and its agent are gone.</summary>
public sealed class AgentCostStoreTests
{
    private static readonly DateTimeOffset T1 = new(2027, 1, 2, 8, 0, 0, TimeSpan.Zero);
    private static readonly AgentUsage Some = new(100, 20, 300, 5);
    private static readonly AgentCostParts Paid = new(1_000, 2_000, 30, 400);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Setup(TestDatabase Db, AgentStore Agents, AgentTaskStore Tasks, AgentCostStore Costs, AgentDefinition Agent) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private async Task<Setup> CreateAsync()
    {
        var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var agent = (await agents.CreateAsync(AgentSamples.Settings(), "owner", T1, _ct))!;
        return new Setup(db, agents, new AgentTaskStore(db.Connections, db.Writes), new AgentCostStore(db.Connections, db.Writes), agent);
    }

    private async Task<AgentTask> RunningAsync(Setup s, DateTimeOffset? at = null)
    {
        await s.Tasks.EnqueueAsync(new NewAgentTask(s.Agent.Id, "Go.", null, AgentTaskSources.Schedule), at ?? T1, _ct);
        return (await s.Tasks.ClaimNextAsync([], at ?? T1, _ct))!;
    }

    private Task PayAsync(Setup s, AgentTask task, AgentCostState state = AgentCostState.Live, string model = "fake-model") =>
        s.Costs.AddAsync(new NewAgentCost(task.Id, task.StartedUtc!.Value, s.Agent.Id, s.Agent.Name, "fake", model, state, Some, state == AgentCostState.None ? AgentCostParts.Zero : Paid, 1), T1, _ct);

    private Task<bool> EndAsync(Setup s, AgentTask task, AgentTaskStatus status = AgentTaskStatus.Succeeded, AgentReport? report = null) =>
        s.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(status, "Done.", null, Some, 1, 0, "fake-model", Report: report), T1, _ct);

    private async Task<AgentCostResult> ResultAsync(Setup s, AgentTask task) => Assert.Single(await s.Costs.ListByTaskAsync(task.Id, _ct)).Result;

    [Fact]
    public async Task RepliesOfOneStartAreAddedUp()
    {
        await using var s = await CreateAsync();
        var task = await RunningAsync(s);

        await PayAsync(s, task);
        await PayAsync(s, task);

        var cost = Assert.Single(await s.Costs.ListByTaskAsync(task.Id, _ct));
        Assert.Equal(new AgentCostEntry(task.Id, T1, s.Agent.Id, s.Agent.Name, false, "fake", "fake-model", AgentCostState.Live, AgentCostResult.Open, Some.Add(Some), Paid.Add(Paid), 2), cost);
        Assert.Equal(new AgentCost(2 * Paid.Total), (await s.Tasks.GetAsync(task.Id, _ct))!.Cost);
    }

    [Fact]
    public async Task ModelsAndWaysOfPricingStayApart()
    {
        await using var s = await CreateAsync();
        var task = await RunningAsync(s);

        await PayAsync(s, task);
        await PayAsync(s, task, model: "other");
        await PayAsync(s, task, AgentCostState.None);
        await PayAsync(s, task, AgentCostState.Estimate);

        Assert.Equal(4, (await s.Costs.ListByTaskAsync(task.Id, _ct)).Count);
        Assert.Equal(new AgentCost(3 * Paid.Total, Estimated: true, Unpriced: true), (await s.Tasks.GetAsync(task.Id, _ct))!.Cost);
    }

    [Fact]
    public async Task ATaskNobodyPaidForHasNoCost()
    {
        await using var s = await CreateAsync();

        Assert.Null((await s.Tasks.GetAsync((await RunningAsync(s)).Id, _ct))!.Cost);
    }

    [Theory]
    [InlineData(AgentTaskStatus.Succeeded, false, AgentCostResult.Useful)]
    [InlineData(AgentTaskStatus.Succeeded, true, AgentCostResult.Quiet)]
    [InlineData(AgentTaskStatus.Failed, false, AgentCostResult.Failed)]
    [InlineData(AgentTaskStatus.Cancelled, false, AgentCostResult.Failed)]
    public async Task HowTheRunEndedStandsWithItsCost(AgentTaskStatus status, bool quiet, AgentCostResult expected)
    {
        await using var s = await CreateAsync();
        var task = await RunningAsync(s);
        await PayAsync(s, task);

        await EndAsync(s, task, status, quiet ? new AgentReport(true, []) : null);

        Assert.Equal(expected, await ResultAsync(s, task));
    }

    [Fact]
    public async Task AnInterruptedStartKeepsItsCostAndEndsWithTheTask()
    {
        await using var s = await CreateAsync();
        var task = await RunningAsync(s);
        await PayAsync(s, task);
        await s.Tasks.RequeueAsync(task.Id, _ct);
        Assert.Equal(AgentCostResult.Open, await ResultAsync(s, task));

        var again = (await s.Tasks.ClaimNextAsync([], T1.AddHours(1), _ct))!;
        await PayAsync(s, again);
        await EndAsync(s, again);

        var costs = await s.Costs.ListByTaskAsync(task.Id, _ct);
        Assert.Equal([T1, T1.AddHours(1)], costs.Select(cost => cost.StartedUtc));
        Assert.All(costs, cost => Assert.Equal(AgentCostResult.Useful, cost.Result));
        Assert.Equal(2 * Paid.Total, (await s.Tasks.GetAsync(task.Id, _ct))!.Cost!.Nanos);
    }

    [Fact]
    public async Task WhatWasPaidStaysWhenTheRunIsRemoved()
    {
        await using var s = await CreateAsync();
        var task = await RunningAsync(s);
        await PayAsync(s, task);
        await EndAsync(s, task);

        Assert.Equal(1, await s.Tasks.PruneAsync(T1.AddDays(1), _ct));

        Assert.Equal(AgentCostResult.Useful, await ResultAsync(s, task));
    }

    [Fact]
    public async Task WhatWasPaidStaysWhenItsAgentIsDeletedWhileItWorks()
    {
        await using var s = await CreateAsync();
        var task = await RunningAsync(s);
        await PayAsync(s, task);

        Assert.True(await s.Agents.DeleteAsync(s.Agent.Id, _ct));

        var cost = Assert.Single(await s.Costs.ListByTaskAsync(task.Id, _ct));
        Assert.Equal((true, "memory-curator", AgentCostResult.Failed), (cost.AgentGone, cost.AgentName, cost.Result));
    }

    [Fact]
    public async Task AStretchOfTimeBeginsWithItsFirstMomentAndEndsBeforeItsLast()
    {
        await using var s = await CreateAsync();
        foreach (var at in new[] { T1, T1.AddHours(1), T1.AddHours(2) })
        {
            var task = await RunningAsync(s, at);
            await PayAsync(s, task);
            await EndAsync(s, task);
        }

        Assert.Equal([T1, T1.AddHours(1)], (await s.Costs.ListAsync(T1, T1.AddHours(2), null, _ct)).Select(cost => cost.StartedUtc));
        Assert.Equal(2, (await s.Costs.ListAsync(T1.AddHours(1), null, s.Agent.Id, _ct)).Count);
        Assert.Empty(await s.Costs.ListAsync(T1, null, s.Agent.Id + 1, _ct));
    }

    [Fact]
    public async Task WhatHadNoPriceIsEstimatedOnceThereIsOne()
    {
        await using var s = await CreateAsync();
        var task = await RunningAsync(s);
        await PayAsync(s, task, AgentCostState.None);
        await EndAsync(s, task);
        var key = Assert.Single(await s.Costs.UnpricedAsync(_ct));
        var rates = new ModelRates(1m, 5m, 1.25m, 0.10m);

        Assert.Equal(1, await s.Costs.EstimateAsync(key, rates, T1, _ct));
        Assert.Equal(0, await s.Costs.EstimateAsync(key, rates, T1, _ct));

        var cost = Assert.Single(await s.Costs.ListByTaskAsync(task.Id, _ct));
        Assert.Equal((AgentCostState.Estimate, AgentCostResult.Useful, 1), (cost.State, cost.Result, cost.Requests));
        Assert.Equal(new AgentCostParts(100_000, 100_000, 30_000, 6_250), cost.Cost);
        Assert.Empty(await s.Costs.UnpricedAsync(_ct));
    }

    [Fact]
    public async Task AnEstimateJoinsTheOneOfTheSameStart()
    {
        await using var s = await CreateAsync();
        var task = await RunningAsync(s);
        var rates = new ModelRates(1m, 5m, 1.25m, 0.10m);
        await PayAsync(s, task, AgentCostState.None);
        await s.Costs.EstimateAsync(new AgentModelKey("fake", "fake-model"), rates, T1, _ct);

        await PayAsync(s, task, AgentCostState.None);
        await s.Costs.EstimateAsync(new AgentModelKey("fake", "fake-model"), rates, T1, _ct);

        var cost = Assert.Single(await s.Costs.ListByTaskAsync(task.Id, _ct));
        Assert.Equal((Some.Add(Some), rates.CostOf(Some).Total * 2, 2), (cost.Usage, cost.Cost.Total, cost.Requests));
    }
}
