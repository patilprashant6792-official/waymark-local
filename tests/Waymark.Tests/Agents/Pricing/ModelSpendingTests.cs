using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Agents.Pricing;
using Waymark.Tests.Notifications;

namespace Waymark.Tests.Agents.Pricing;

/// <summary>Pricing a run when it is made or later, the days of the owner's calendar, and that nothing wrong with a price ends a run.</summary>
public sealed class ModelSpendingTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.FindSystemTimeZoneById(id);

    private static AgentTask TaskAt(DateTimeOffset started, long id = 7) => AgentSamples.Task(id) with { StartedUtc = started };

    [Fact]
    public async Task EachRequestIsPricedByItsOwnLength()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var price = new ModelPrice("fake-model", new ModelRates(1m, 1m, 1m, 1m), 100, new ModelRates(2m, 2m, 2m, 2m));
        var spending = h.Spending(new Clock(Now), FakePrices.Of(price));
        await spending.RefreshPricesAsync("fake", true, _ct);

        await spending.RecordAsync(TaskAt(Now), "fake", "fake-model", [new AgentUsage(100, 0, 0, 0), new AgentUsage(101, 0, 0, 0)], _ct);

        var cost = Assert.Single(await spending.ListByTaskAsync(7, _ct));
        Assert.Equal((100_000L + 202_000, 2, AgentCostState.Live), (cost.Cost.Total, cost.Requests, cost.State));
    }

    [Fact]
    public async Task AReplyThatUsedNothingIsNotKept()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var spending = h.Spending();

        await spending.RecordAsync(TaskAt(Now), "fake", "fake-model", [AgentUsage.Zero], _ct);

        Assert.Empty(await spending.ListByTaskAsync(7, _ct));
    }

    [Fact]
    public async Task WhatCannotBeSavedDoesNotEndTheRun()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var spending = new AgentSpending(
            new BrokenCosts(), new ModelPriceCatalog([], h.Config, TimeProvider.System, NullLogger<ModelPriceCatalog>.Instance), h.Providers, h.Audit, h.Events, h.Options, TimeProvider.System, NullLogger<AgentSpending>.Instance);

        await spending.RecordAsync(TaskAt(Now), "fake", "fake-model", [new AgentUsage(1, 1, 0, 0)], _ct);

        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => spending.RecordAsync(TaskAt(Now), "fake", "fake-model", [new AgentUsage(1, 1, 0, 0)], stopped.Token));
    }

    [Fact]
    public async Task EarlierRunsArePricedWhenThePriceIsReadAndThePagesHearOfIt()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var heard = 0;
        using var listening = h.Events.Subscribe<ModelPricesChanged>(_ => { Interlocked.Increment(ref heard); return ValueTask.CompletedTask; });
        var spending = h.Spending(new Clock(Now), FakePrices.Of(FakePrices.Price()));
        await spending.RecordAsync(TaskAt(Now), "fake", "fake-model", [new AgentUsage(1_000, 0, 0, 0)], _ct);

        await spending.RefreshPricesAsync("fake", true, _ct);
        await spending.RefreshPricesAsync("fake", true, _ct);

        var cost = Assert.Single(await spending.ListByTaskAsync(7, _ct));
        Assert.Equal((AgentCostState.Estimate, 1_000_000L), (cost.State, cost.Cost.Total));
        // The second time nothing was different.
        Assert.Equal(1, heard);
    }

    [Fact]
    public async Task WhenReadingIsSwitchedOffNobodyIsAsked()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct, options: AgentOptions.Defaults() with { ReadPrices = false });
        var source = FakePrices.Of(FakePrices.Price());
        var spending = h.Spending(null, source);

        Assert.Empty((await spending.RefreshPricesAsync("fake", true, _ct)).Listed);

        Assert.Equal((0, false), (source.Asked, spending.ReadsPrices));
    }

    [Fact]
    public async Task AnOwnPriceIsAuditedAndPricesWhatRanAlready()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var spending = h.Spending(new Clock(Now));
        await spending.RecordAsync(TaskAt(Now), "fake", "my-model", [new AgentUsage(1_000, 0, 0, 0)], _ct);

        var list = await spending.SetPriceAsync("fake", "my-model", new ModelRates(3m, 9m, 3m, 3m), _ct);
        await spending.SetPriceAsync("fake", "my-model", null, _ct);

        Assert.True(list.IsOwn("my-model"));
        // Taking the price back does not take back what it priced.
        Assert.Equal(3_000_000, Assert.Single(await spending.ListByTaskAsync(7, _ct)).Cost.Total);
        Assert.Equal([("agent.price.set", "fake/my-model"), ("agent.price.cleared", "fake/my-model")], h.Audit.Entries.Select(entry => (entry.Action, entry.Target!)));
    }

    [Fact]
    public async Task APriceIsSetAlsoWhenItsAuditRowCannotBeWritten()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        h.Audit.FailWith = new InvalidOperationException("disk full");

        Assert.True((await h.Spending().SetPriceAsync("fake", "my-model", new ModelRates(3m, 9m, 3m, 3m), _ct)).IsOwn("my-model"));
    }

    [Fact]
    public async Task DaysAreThoseOfTheOwnersCalendar()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        // 21:00 UTC is already the next day in India.
        var spending = h.Spending(new Clock(new DateTimeOffset(2027, 1, 1, 21, 0, 0, TimeSpan.Zero), Zone("Asia/Kolkata")));
        var midnight = new DateTimeOffset(2027, 1, 1, 18, 30, 0, TimeSpan.Zero);
        await spending.RecordAsync(TaskAt(midnight.AddSeconds(-1), 1), "fake", "m", [new AgentUsage(1, 0, 0, 0)], _ct);
        await spending.RecordAsync(TaskAt(midnight, 2), "fake", "m", [new AgentUsage(1, 0, 0, 0)], _ct);

        var today = new DateOnly(2027, 1, 2);
        Assert.Equal(today, spending.Today);
        Assert.Equal(today, spending.DayOf(midnight));
        Assert.Equal([2L], (await spending.ListAsync(today, today, null, _ct)).Select(cost => cost.TaskId));
        Assert.Equal([1L], (await spending.ListAsync(today.AddDays(-1), today.AddDays(-1), null, _ct)).Select(cost => cost.TaskId));
        Assert.Equal(2, (await spending.ListAsync(today.AddDays(-1), today, null, _ct)).Count);
    }

    [Fact]
    public async Task ADayWithoutAMidnightBeginsAnHourLater()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        // Chile put its clocks forward at midnight on 8 September 2024: 00:00 to 01:00 did not exist.
        var spending = h.Spending(new Clock(new DateTimeOffset(2024, 9, 9, 12, 0, 0, TimeSpan.Zero), Zone("America/Santiago")));
        var begins = new DateTimeOffset(2024, 9, 8, 4, 0, 0, TimeSpan.Zero);
        await spending.RecordAsync(TaskAt(begins.AddSeconds(-1), 1), "fake", "m", [new AgentUsage(1, 0, 0, 0)], _ct);
        await spending.RecordAsync(TaskAt(begins, 2), "fake", "m", [new AgentUsage(1, 0, 0, 0)], _ct);

        Assert.Equal([2L], (await spending.ListAsync(new DateOnly(2024, 9, 8), new DateOnly(2024, 9, 8), null, _ct)).Select(cost => cost.TaskId));
    }

    [Fact]
    public async Task TheTeamPageShowsWhatEachAgentCostToday()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var (paid, idle) = (await h.AgentAsync(_ct), await h.AgentAsync(_ct, AgentSamples.Settings(name: "idle")));
        var spending = h.Spending(null, FakePrices.Of(FakePrices.Price()));
        await spending.RefreshPricesAsync("fake", true, _ct);
        await spending.RecordAsync(await h.ClaimedTaskAsync(paid, _ct), "fake", "fake-model", [new AgentUsage(1_000, 0, 0, 0)], _ct);

        var rows = await h.Admin(spending).OverviewAsync(_ct);

        Assert.Equal(new AgentCost(1_000_000), rows.Single(row => row.Agent.Id == paid.Id).CostToday);
        Assert.Equal(new AgentCost(0), rows.Single(row => row.Agent.Id == idle.Id).CostToday);
        Assert.All(await h.Admin().OverviewAsync(_ct), row => Assert.Null(row.CostToday));
    }

    [Fact]
    public async Task TheServiceReadsThePricesOfEveryProviderThatHasThem()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var source = FakePrices.Of(FakePrices.Price());
        var other = new FakePrices("Nobody's", () => [], provider: "elsewhere");
        var spending = h.Spending(null, source, other);

        await new ModelPriceService(spending, h.Options, TimeProvider.System, NullLogger<ModelPriceService>.Instance).ReadOnceAsync(_ct);

        Assert.Equal((1, 0), (source.Asked, other.Asked));
        Assert.Equal(["fake"], spending.Priced.Select(provider => provider.Id));
    }

    [Fact]
    public async Task AFailureNeverEndsTheService()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var spending = new AgentSpending(
            new BrokenCosts(), new ModelPriceCatalog([FakePrices.Of(FakePrices.Price())], h.Config, TimeProvider.System, NullLogger<ModelPriceCatalog>.Instance), h.Providers, h.Audit, h.Events, h.Options, TimeProvider.System, NullLogger<AgentSpending>.Instance);

        await new ModelPriceService(spending, h.Options, TimeProvider.System, NullLogger<ModelPriceService>.Instance).ReadOnceAsync(_ct);

        Assert.NotNull((await spending.PricesAsync("fake", _ct)).Find("fake-model"));
    }

    [Fact]
    public async Task SwitchedOffTheServiceEndsAtOnce()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct, options: AgentOptions.Defaults() with { ReadPrices = false });
        var source = FakePrices.Of(FakePrices.Price());
        using var service = new ModelPriceService(h.Spending(null, source), h.Options, TimeProvider.System, NullLogger<ModelPriceService>.Instance);

        await service.StartAsync(_ct);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        Assert.Equal(0, source.Asked);
    }

    /// <summary>A cost table that cannot be read or written.</summary>
    private sealed class BrokenCosts : IAgentCostStore
    {
        public Task AddAsync(NewAgentCost cost, DateTimeOffset now, CancellationToken ct) => FailAsync<bool>(ct);

        public Task<IReadOnlyList<AgentCostEntry>> ListAsync(DateTimeOffset since, DateTimeOffset? until, long? agentId, CancellationToken ct) => FailAsync<IReadOnlyList<AgentCostEntry>>(ct);

        public Task<IReadOnlyList<AgentCostEntry>> ListByTaskAsync(long taskId, CancellationToken ct) => FailAsync<IReadOnlyList<AgentCostEntry>>(ct);

        public Task<IReadOnlyList<AgentModelKey>> UnpricedAsync(CancellationToken ct) => FailAsync<IReadOnlyList<AgentModelKey>>(ct);

        public Task<int> EstimateAsync(AgentModelKey model, ModelRates rates, DateTimeOffset now, CancellationToken ct) => FailAsync<int>(ct);

        private static Task<T> FailAsync<T>(CancellationToken ct) => ct.IsCancellationRequested ? Task.FromCanceled<T>(ct) : Task.FromException<T>(new InvalidOperationException("no such table"));
    }
}
