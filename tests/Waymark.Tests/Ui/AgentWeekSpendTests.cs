using Waymark.Core.Agents;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;
using Waymark.Tests.Notifications;

namespace Waymark.Tests.Ui;

/// <summary>What an agent's last seven days say about its limit and about another model.</summary>
public sealed class AgentWeekSpendTests
{
    private const string Haiku = "claude-haiku-5-5";
    private const string Opus = "claude-opus-5-6";
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly AgentUsage Million = new(1_000_000, 0, 0, 0);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static readonly ModelPriceList Prices = ModelPriceList.Empty("fake") with
    {
        Listed = [new ModelPrice(Haiku, new ModelRates(0.10m, 0.50m, 0.125m, 0.01m), 100_000, new ModelRates(0.50m, 2.50m, 0.625m, 0.05m)), new ModelPrice(Opus, new ModelRates(4m, 20m, 5m, 0.20m))],
    };

    private static AgentCostEntry Entry(DateTimeOffset? at = null, AgentCostState state = AgentCostState.Live) =>
        new(1, at ?? Now, 1, "reviewer", false, "fake", Haiku, state, AgentCostResult.Useful, Million, state == AgentCostState.None ? AgentCostParts.Zero : new AgentCostParts(100_000_000, 0, 0, 0), 1);

    private static AgentWeekSpend Week(bool team = false, params AgentCostEntry[] entries) => new(entries, Prices, team);

    [Fact]
    public void TheModelItRunsOnShowsWhatWasPaidAndAnotherWhatItWouldCost()
    {
        var week = Week(false, Entry());

        Assert.True(week.IsOn(Haiku + "-20260901"));
        Assert.Equal(new AgentCost(100_000_000), week.On(Haiku));
        Assert.Equal(new AgentCost(4_000_000_000, Estimated: true), week.On(Opus));
        Assert.Null(week.On("my-gateway-model"));
        Assert.Equal(("", "40 times as much", ""), (week.TimesText(Haiku), week.TimesText(Opus), week.TimesText("my-gateway-model")));
        Assert.Equal("Opus 5.6 costs 40 times as much for the same work: its last 7 days would have cost about $4.00 instead of $0.10.", week.DearerText(Opus, "Opus 5.6"));
        Assert.Null(week.DearerText(Haiku, "Haiku 5.5"));
    }

    [Fact]
    public void TheLimitIsSaidForTheModelInTheField()
    {
        var week = Week(false, Entry());

        Assert.Equal("about $0.20", week.LimitText(Haiku, 2_000_000));
        Assert.Equal("about $8.00", week.LimitText(Opus, 2_000_000));
        Assert.Null(week.LimitText("my-gateway-model", 2_000_000));
        Assert.Null(week.LimitText(Haiku, 0));
        Assert.Null(Week().LimitText(Haiku, 2_000_000));
        Assert.Equal("A request with more than 100k tokens is billed at $0.50 in and $2.50 out.", week.LongText(Haiku));
        Assert.Null(week.LongText(Opus));
    }

    [Fact]
    public void TokensNobodyPricedDoNotBendTheComparison()
    {
        var week = Week(false, Entry(), Entry(Now.AddHours(-1), AgentCostState.None));

        Assert.Equal("40 times as much", week.TimesText(Opus));
        Assert.Equal("about $0.20", week.LimitText(Haiku, 2_000_000));
        // With none of them priced, all of them are worked out.
        Assert.Equal(new AgentCost(100_000_000, Estimated: true), Week(false, Entry(state: AgentCostState.None)).On(Haiku));
    }

    [Fact]
    public void WhatTheWholeTeamPaidIsNotComparedWithOneAgent()
    {
        var week = Week(true, Entry());

        Assert.False(week.IsOn(Haiku));
        Assert.Equal(string.Empty, week.TimesText(Opus));
        Assert.Null(week.DearerText(Opus, "Opus 5.6"));
        Assert.Empty(week.ByUtcDay());
        Assert.Equal("about $0.20", week.LimitText(Haiku, 2_000_000));
    }

    [Fact]
    public void ADayOfTheLimitIsAUtcDay()
    {
        var week = new AgentWeekSpend([Entry()], Prices, false, [Entry(Now.AddDays(-7)), Entry(Now.AddDays(-7).AddHours(1))]);

        Assert.Equal(new AgentCost(200_000_000), week.ByUtcDay()[new DateOnly(2026, 12, 26)]);
        Assert.Equal(new AgentCost(100_000_000), week.ByUtcDay()[new DateOnly(2027, 1, 2)]);
    }

    [Fact]
    public async Task AnAgentWithoutWorkTakesTheWeekOfTheTeam()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var spending = h.Spending(new Clock(Now, TimeZoneInfo.Utc));
        async Task RanAsync(long task, long agent, DateTimeOffset at) =>
            await spending.RecordAsync(AgentSamples.Task(task) with { AgentId = agent, StartedUtc = at }, "fake", "fake-model", [Million], _ct);
        await RanAsync(1, 1, Now);
        await RanAsync(2, 1, Now.AddDays(-7));
        await RanAsync(3, 2, Now.AddDays(-20));

        var own = await AgentWeekSpend.LoadAsync(spending, 1, "fake", _ct);
        var idle = await AgentWeekSpend.LoadAsync(spending, 2, "fake", _ct);
        var fresh = await AgentWeekSpend.LoadAsync(spending, null, "fake", _ct);

        Assert.Equal((false, 1L, 2L), (own.OfTeam, Assert.Single(own.Entries).TaskId, Assert.Single(own.Before!).TaskId));
        Assert.Equal((true, 1L), (idle.OfTeam, Assert.Single(idle.Entries).TaskId));
        Assert.True(fresh.OfTeam);
    }

    [Fact]
    public void ARequestForAnAgentSaysWhatItsDayCanCost()
    {
        var settings = AgentSamples.Settings(model: Haiku, limits: AgentRules.DefaultLimits with { DailyTokenBudget = 2_000_000 });
        var team = Week(true, Entry());

        Assert.Equal("about $0.20 for 2M tokens, going by what your other agents do", AgentRequestView.CostText(new AgentPlan(settings), team, 1_000_000));
        Assert.Equal("about $0.10 for 1M tokens that all temporary agents share, going by what your other agents do", AgentRequestView.CostText(new AgentPlan(settings, 60), team, 1_000_000));
        Assert.Null(AgentRequestView.CostText(new AgentPlan(settings), null, 1_000_000));
        Assert.Null(AgentRequestView.CostText(new AgentPlan(settings with { Model = "my-gateway-model" }), team, 1_000_000));
    }
}
