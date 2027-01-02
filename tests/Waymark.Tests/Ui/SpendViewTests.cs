using Waymark.Core.Agents;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>What the pages say about the cost of agents: the sums, where it went, the chart, one run, one agent and the prices behind it all.</summary>
public sealed class SpendViewTests
{
    private const long Cent = 10_000_000;
    private static readonly DateOnly Today = new(2027, 1, 2);
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly ModelPrice Haiku = new("claude-haiku-5-5", new ModelRates(0.10m, 0.50m, 0.125m, 0.01m), 100_000, new ModelRates(0.50m, 2.50m, 0.625m, 0.05m));
    private static readonly AgentUsage Work = new(1_000, 400, 30_000, 400);

    private static DateOnly DayOf(DateTimeOffset moment) => DateOnly.FromDateTime(moment.UtcDateTime);

    private static AgentCostEntry Entry(
        long task = 1, long nanos = Cent, DateTimeOffset? at = null, long agent = 1, string name = "reviewer", bool gone = false, string model = "claude-haiku-5-5",
        AgentCostState state = AgentCostState.Live, AgentCostResult result = AgentCostResult.Useful, AgentUsage? usage = null) =>
        new(task, at ?? Now, agent, name, gone, "anthropic", model, state, result, usage ?? new AgentUsage(1_000, 0, 0, 0), state == AgentCostState.None ? AgentCostParts.Zero : new AgentCostParts(nanos, 0, 0, 0), 1);

    private static ModelPriceList Prices(string? source = "Anthropic's price list", DateTimeOffset? read = null, string? problem = null) => new("anthropic", [Haiku], [], read, source, problem, []);

    [Fact]
    public void ASumCountsPiecesOfWorkAndSaysWhatIsMissing()
    {
        var sum = SpendView.Sum(
        [
            Entry(1, 10 * Cent),
            Entry(1, 5 * Cent, Now.AddHours(1), state: AgentCostState.Estimate),
            Entry(2, 2 * Cent, result: AgentCostResult.Quiet),
            Entry(3, state: AgentCostState.None, result: AgentCostResult.Failed, usage: new AgentUsage(500, 0, 0, 0)),
        ]);

        Assert.Equal(new AgentCost(17 * Cent, Estimated: true, Unpriced: true), sum.Cost);
        Assert.Equal((3, 2, 1, 1, 1, 2 * Cent, 500L), (sum.Runs, sum.PricedRuns, sum.UnpricedRuns, sum.UsefulRuns, sum.QuietRuns, sum.Quiet, sum.Unpriced));
        Assert.Equal(17 * Cent / 2, sum.PerRun!.Nanos);
        Assert.Equal(17 * Cent, sum.PerUseful!.Nanos);
        Assert.Equal("and 1 run without a price", SpendView.UnpricedText(sum));
        Assert.Equal("about $0.020 on 1 quiet check", SpendView.QuietText(sum));
    }

    [Fact]
    public void NothingCostsNothing()
    {
        var sum = SpendView.Sum([]);

        Assert.Equal(new AgentCost(0), sum.Cost);
        Assert.Null(sum.PerRun);
        Assert.Null(sum.PerUseful);
        Assert.Null(SpendView.UnpricedText(sum));
        Assert.Null(SpendView.QuietText(sum));
        Assert.Null(SpendView.PerToken(sum));
        Assert.Empty(SpendView.ByAgent([]));
        Assert.Empty(SpendView.Kinds([]));
    }

    [Fact]
    public void TogetherIsUnknownOnlyWhenAllAre()
    {
        Assert.Null(SpendView.Together([null, null]));
        Assert.Equal(new AgentCost(12, Estimated: true), SpendView.Together([null, new AgentCost(5), new AgentCost(7, Estimated: true)]));
    }

    [Fact]
    public void TheDearestAgentComesFirstAndDeletedOnesStandTogether()
    {
        var rows = SpendView.ByAgent(
        [
            Entry(1, 30 * Cent, agent: 1, name: "a"), Entry(2, 60 * Cent, agent: 2, name: "b"),
            Entry(3, 5 * Cent, agent: 8, name: "tmp-x", gone: true), Entry(4, 5 * Cent, agent: 9, name: "tmp-y", gone: true), Entry(5, agent: 3, name: "c", state: AgentCostState.None),
        ]);

        Assert.Equal(["b", "a", "2 deleted agents", "c"], rows.Select(row => row.Name));
        Assert.Equal(["60%", "30%", "10%", ""], rows.Select(row => row.Share));
        Assert.Equal([0d, 60, 90, 100], rows.Select(row => Math.Round(row.Start, 6)));
        Assert.Equal([1, 2, 3, 4], rows.Select(row => row.Slot));
        Assert.Equal(AgentSections.Work.Href(2), rows[0].Href);
        Assert.Null(rows[2].Href);
        Assert.Equal("tmp-x, deleted", Assert.Single(SpendView.ByAgent([Entry(3, agent: 8, name: "tmp-x", gone: true)])).Name);
    }

    [Fact]
    public void TheBarHasAsManyColoursAsItCan() =>
        Assert.Equal([1, 2, 3, 4, 5, 5, 5], SpendView.ByAgent([.. Enumerable.Range(1, 7).Select(id => Entry(id, agent: id, name: $"a{id}"))]).Select(row => row.Slot));

    [Fact]
    public void AModelIsOneWhateverItsDate()
    {
        var rows = SpendView.ByModel([Entry(1, 3 * Cent), Entry(2, Cent, model: "claude-haiku-5-5-20260901"), Entry(3, Cent, model: "my-gateway-model")]);

        Assert.Equal([("Haiku 5.5", 4 * Cent), ("my-gateway-model", Cent)], rows.Select(row => (row.Name, row.Sum.Nanos)));
        Assert.Equal("Opus 4", SpendView.ModelName("claude-opus-4-0"));
    }

    [Fact]
    public void TheBreakdownNamesWhatWasPaidForTheDearestFirst()
    {
        var cost = new ModelRates(1m, 5m, 1.25m, 0.10m).CostOf(Work);
        var kinds = SpendView.Kinds([Entry(usage: Work) with { Cost = cost }]);

        Assert.Equal(
            [("Read again from the cache", 30_000L, "$0.10", 3_000_000L), ("What was written", 400, "$5", 2_000_000), ("New input", 1_000, "$1", 1_000_000), ("Stored in the cache", 400, "$1.25", 500_000)],
            kinds.Select(kind => (kind.Name, kind.Tokens, kind.Rate, kind.Nanos)));
        Assert.Equal(("New input", 1_000L, "no price", 0L), Assert.Single(SpendView.Kinds([Entry(state: AgentCostState.None)])) is var none ? (none.Name, none.Tokens, none.Rate, none.Nanos) : default);
    }

    [Fact]
    public void UnderTheBreakdownStandsHowItsPriceWasFound()
    {
        Assert.Equal("Haiku 5.5, priced when it ran. 1.8k tokens count against its daily limit; what it read from the cache does not.", SpendView.TaskNote([Entry(usage: Work)]));
        Assert.Contains("priced afterwards from its tokens", SpendView.TaskNote([Entry(state: AgentCostState.Estimate)]), StringComparison.Ordinal);
        Assert.Contains("whose price is in no list", SpendView.TaskNote([Entry(state: AgentCostState.None)]), StringComparison.Ordinal);
        Assert.Contains("partly without a price", SpendView.TaskNote([Entry(), Entry(model: "x", state: AgentCostState.None)]), StringComparison.Ordinal);
        Assert.EndsWith(" $0.20 of it went to 1 start that Waymark's stop cut off.", SpendView.TaskNote([Entry(nanos: 20 * Cent), Entry(nanos: Cent, at: Now.AddHours(1))]), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryDayHasItsPlaceInTheChartAndOnlyTheDearestItsFigure()
    {
        var chart = SpendView.Chart(
            [Entry(1, 40 * Cent), Entry(2, 10 * Cent, Now.AddDays(-3), state: AgentCostState.Estimate), Entry(3, at: Now.AddDays(-1), state: AgentCostState.None)],
            SpendRange.Of(SpendPeriod.LastSevenDays, Today), Today, DayOf);

        Assert.Equal(7, chart.Days.Count);
        Assert.Equal(("Today", "$0.40", 24d, 136d), (chart.Days[6].Label, chart.Days[6].Value, chart.Days[6].Top, chart.Days[6].Height));
        Assert.Equal(("30 Dec: about $0.10", null, true, 34d), (chart.Days[3].Title, chart.Days[3].Value, chart.Days[3].Estimated, chart.Days[3].Height));
        Assert.Equal(0, chart.Days[5].Height);
        Assert.Equal(["$0", "$0.10", "$0.20", "$0.30", "$0.40"], chart.Lines.Select(line => line.Text));
        Assert.True(chart.AnyEstimated);
        Assert.All(chart.Days, day => Assert.InRange(day.Left + day.Width, 0, SpendView.ChartWidth));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(999)]
    [InlineData(7 * Cent)]
    [InlineData(123_456_789_012)]
    public void NoBarIsHigherThanItsChart(long nanos)
    {
        var chart = SpendView.Chart([Entry(nanos: nanos)], SpendRange.Of(SpendPeriod.LastSevenDays, Today), Today, DayOf);

        Assert.InRange(chart.Days[6].Height, 1.5, 136);
        Assert.InRange(chart.Lines.Count, 2, 11);
    }

    [Fact]
    public void ManyDaysNameOnlySomeAndAnEmptyChartHasNoLines()
    {
        var chart = SpendView.Chart([], SpendRange.Of(SpendPeriod.LastThirtyDays, Today), Today, DayOf);

        Assert.Equal(30, chart.Days.Count);
        Assert.InRange(chart.Days.Count(day => day.Label.Length > 0), 4, 8);
        Assert.Equal("Today", chart.Days[^1].Label);
        Assert.Empty(chart.Lines);
        Assert.All(chart.Days, day => Assert.Null(day.Value));
    }

    [Fact]
    public void AnAgentsAverageComesFromItsLastDaysWhileTheMonthIsYoung()
    {
        var spent = SpendView.OfAgent([Entry(2, 5 * Cent, Now.AddDays(-5), result: AgentCostResult.Quiet), Entry(1, 3 * Cent)], Today, DayOf);

        Assert.Equal((3 * Cent, 3 * Cent, 4 * Cent, 8 * Cent), (spent.Today.Nanos, spent.Month.Nanos, spent.PerRun!.Nanos, spent.PerUseful!.Nanos));
        Assert.Equal(40_000, spent.PerToken!.Value, 6);
        Assert.Same(SpendOfAgent.None, SpendView.OfAgent([], Today, DayOf));
        Assert.Equal(new DateOnly(2026, 12, 27), SpendView.Since(Today));
        Assert.Equal(new DateOnly(2027, 1, 1), SpendView.Since(new DateOnly(2027, 1, 20)));
    }

    [Fact]
    public void ALimitIsSaidInDollarsOnlyWhenThatIsKnown()
    {
        Assert.Equal("about $2.00", SpendView.LimitText(1_000, 2_000_000));
        Assert.Null(SpendView.LimitText(null, 2_000_000));
        Assert.Null(SpendView.LimitText(1_000, 0));
        Assert.NotNull(SpendView.LimitText(1e12, long.MaxValue));
        Assert.Null(SpendView.At(null, Work));
        Assert.Null(SpendView.At(Haiku, AgentUsage.Zero));
        Assert.Equal(100_000, SpendView.At(Haiku, new AgentUsage(1_000, 0, 0, 0)));
    }

    [Theory]
    [InlineData(160, 10, "16 times as much")]
    [InlineData(20, 10, "2 times as much")]
    [InlineData(10, 10, "about the same")]
    [InlineData(5, 10, "50% of it")]
    [InlineData(1, 1_000, "1% of it")]
    [InlineData(5, 0, "")]
    public void AnotherCostIsComparedInWords(long other, long paid, string expected) => Assert.Equal(expected, SpendView.TimesText(other, paid));

    [Fact]
    public void APriceIsShortInTheListAndWholeInItsTitle()
    {
        Assert.Equal("$0.10 · $0.50", SpendView.PriceText(Haiku));
        Assert.Equal("no price", SpendView.PriceText(null));
        Assert.Equal(
            "A million tokens: $0.10 in, $0.50 out, $0.125 stored in the cache, $0.01 read from it. A request with more than 100k tokens: $0.50 in, $2.50 out, $0.625 stored in the cache, $0.05 read from it",
            SpendView.PriceTitle(Haiku));
        Assert.Contains("no list", SpendView.PriceTitle(null), StringComparison.Ordinal);
    }

    [Fact]
    public void HowCurrentThePricesAreIsAlwaysSaid()
    {
        var read = Now.AddMinutes(-12);
        var ago = DisplayFormat.Ago(read, Now);

        Assert.Equal($"Prices live from Anthropic, checked {ago}.", SpendView.PricesText(Prices(read: read), "Anthropic", true, Now));
        Assert.Equal($"Prices from models.dev, checked {ago}.", SpendView.PricesText(Prices("models.dev", read), "Anthropic", true, Now));
        Assert.Equal($"It answered 500. The prices of {ago} count until then.", SpendView.PricesText(Prices(read: read, problem: "It answered 500."), "Anthropic", true, Now));
        Assert.Contains("priced later", SpendView.PricesText(Prices(problem: "It answered 500."), "Anthropic", true, Now), StringComparison.Ordinal);
        Assert.Equal("The prices of Anthropic have not been read yet.", SpendView.PricesText(Prices(), "Anthropic", true, Now));
        Assert.EndsWith($"These are from {ago}.", SpendView.PricesText(Prices(read: read), "Anthropic", false, Now), StringComparison.Ordinal);
        Assert.Contains("set not to read prices", SpendView.PricesText(Prices(), "Anthropic", false, Now), StringComparison.Ordinal);
    }

    [Fact]
    public void AChangeNamesOnlyWhatChanged()
    {
        var dearer = Haiku with { Rates = Haiku.Rates with { Input = 0.20m } };

        Assert.StartsWith("Haiku 5.5: $0.10 to $0.20 for a million in, since ", SpendView.ChangeText(new ModelPriceChange("claude-haiku-5-5", Haiku, dearer, Now)), StringComparison.Ordinal);
        Assert.Contains("another price for long requests", SpendView.ChangeText(new ModelPriceChange("claude-haiku-5-5", Haiku, Haiku with { LongAbove = 200_000 }, Now)), StringComparison.Ordinal);
    }

    [Fact]
    public void ARunSaysItsCostWhereItSaidItsTokens()
    {
        var task = AgentSamples.Task() with { FinishedUtc = DateTimeOffset.UnixEpoch.AddSeconds(12), ToolCalls = 1, Usage = new AgentUsage(1_500, 500, 150_000, 0), Model = "m", Cost = new AgentCost(15_000_000) };
        var unpriced = task with { Cost = new AgentCost(0, Unpriced: true) };

        Assert.Equal("12 s · 1 call · $0.015", AgentChatView.TurnMeta(task, Now));
        Assert.Equal("12 s · 1 call · no price", AgentChatView.TurnMeta(unpriced, Now));
        Assert.Equal("m. 2k tokens. 150k more tokens were read from the cache; they do not count against the budget.", AgentChatView.TurnTitle(task));
        Assert.Equal($"{AgentTrailView.CallsText(task)} · 12 s · $0.015", WallView.Took(task));
        Assert.EndsWith(" · 2k tokens", WallView.Took(task with { Cost = null }), StringComparison.Ordinal);
    }

    [Fact]
    public void TheTrailSaysWhatTheRunsAndTheQuietChecksCost()
    {
        var (cost, quiet) = (new AgentCost(15 * Cent), new AgentCost(Cent));

        Assert.EndsWith(" 16 runs for $0.15: 12 to read and 4 quiet checks for $0.010 that found nothing new.", AgentTrailView.Headline(new AgentTrailCount(16, 4, 3), false, null, cost, quiet), StringComparison.Ordinal);
        Assert.EndsWith(" 3 runs for $0.15.", AgentTrailView.Headline(new AgentTrailCount(3, 0, 1), false, null, cost, new AgentCost(0)), StringComparison.Ordinal);
        Assert.EndsWith(" 3 runs.", AgentTrailView.Headline(new AgentTrailCount(3, 0, 1), false, null, new AgentCost(0, Unpriced: true)), StringComparison.Ordinal);
    }
}
