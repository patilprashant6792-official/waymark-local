using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Settings;
using Waymark.Host.Agents.Pricing;
using Waymark.Tests.Notifications;

namespace Waymark.Tests.Agents.Pricing;

/// <summary>Prices stay current, survive a restart and an outage, and a page that is read wrongly never changes them.</summary>
public sealed class ModelPriceCatalogTests
{
    private static readonly DateTimeOffset Start = new(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly Clock _clock = new(Start);

    private ModelPriceCatalog Catalog(AgentHarness h, params IModelPriceSource[] sources) => new(sources, h.Config, _clock, NullLogger<ModelPriceCatalog>.Instance);

    private static ModelPrice Price(string model, decimal input = 1m) => FakePrices.Price(model, input);

    private async Task<long> VersionAsync(AgentHarness h) => (await h.Config.GetAsync(SettingScope.Global, ModelPriceCatalog.SettingOf("fake"), _ct))?.Version ?? 0;

    [Fact]
    public async Task BeforeAnythingIsReadNothingHasAPrice()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        var prices = await Catalog(h).GetAsync("fake", _ct);

        Assert.Null(prices.Find("fake-model"));
        Assert.Null(prices.ReadUtc);
        // A provider nobody lists: there is nobody to ask, and that is no problem to tell.
        Assert.Null((await Catalog(h).RefreshAsync("fake", true, _ct)).Problem);
        Assert.False(Catalog(h).HasSource("fake"));
    }

    [Fact]
    public async Task FreshPricesAreNotAskedForAgainUnlessItIsTime()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var source = FakePrices.Of(Price("a"));
        var catalog = Catalog(h, source);

        var read = await catalog.RefreshAsync("fake", false, _ct);
        await catalog.RefreshAsync("fake", false, _ct);

        Assert.Equal((1, Start, "Fake's price list"), (source.Asked, read.ReadUtc!.Value, read.Source));
        await catalog.RefreshAsync("fake", true, _ct);
        _clock.Now += ModelPriceCatalog.Fresh;
        await catalog.RefreshAsync("fake", false, _ct);
        Assert.Equal(3, source.Asked);
    }

    [Fact]
    public async Task TheSecondSourceAnswersWhenTheFirstCannot()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var first = new FakePrices("First", () => throw new ModelPriceException("First answered 500."));
        var second = new FakePrices("Second", () => [Price("a")]);

        var read = await Catalog(h, first, second).RefreshAsync("fake", false, _ct);

        Assert.Equal(("Second", null, 1m), (read.Source, read.Problem, read.Find("a")!.Rates.Input));
    }

    [Fact]
    public async Task WhenNobodyAnswersTheLastPricesCountAlsoAfterARestart()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await Catalog(h, FakePrices.Of(Price("a"))).RefreshAsync("fake", false, _ct);
        _clock.Now += TimeSpan.FromDays(3);
        var catalog = Catalog(h, new FakePrices("First", () => throw new ModelPriceException("First answered 500.")), new FakePrices("Second", () => throw new InvalidOperationException("a bug")));

        var tried = await catalog.RefreshAsync("fake", false, _ct);

        Assert.Equal((Start, "First answered 500."), (tried.ReadUtc!.Value, tried.Problem));
        Assert.NotNull(tried.Find("a"));
        // The page that opens next is told the same, and asks again although nobody waited ten minutes.
        Assert.Equal(tried, await catalog.GetAsync("fake", _ct));
    }

    [Fact]
    public async Task AnUnexpectedFaultOfTheFirstSourceStillLeadsToTheSecond()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        var read = await Catalog(h, new FakePrices("First", () => throw new InvalidOperationException("a bug")), new FakePrices("Second", () => [Price("a")])).RefreshAsync("fake", false, _ct);

        Assert.Equal("Second", read.Source);
    }

    [Fact]
    public async Task AChangedPriceIsToldForTwoWeeksAndAModelThatLeavesTheListKeepsItsPrice()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var source = FakePrices.Of(Price("a", 2m), Price("old"));
        var catalog = Catalog(h, source);
        await catalog.RefreshAsync("fake", true, _ct);

        _clock.Now += TimeSpan.FromHours(1);
        source.Answer = () => [Price("a", 3m)];
        var changed = await catalog.RefreshAsync("fake", true, _ct);

        var change = Assert.Single(changed.Changes);
        Assert.Equal(("a", 2m, 3m, Start.AddHours(1)), (change.Model, change.Before.Rates.Input, change.After.Rates.Input, change.SeenUtc));
        Assert.Equal(change, changed.ChangeOf("a"));
        Assert.NotNull(changed.Find("old"));
        Assert.Single((await Catalog(h).GetAsync("fake", _ct)).Changes);
        _clock.Now += ModelPriceCatalog.ChangeShown;
        Assert.Empty((await catalog.RefreshAsync("fake", true, _ct)).Changes);
    }

    [Theory]
    [InlineData(30, false)]
    [InlineData(0.05, false)]
    [InlineData(30, true)]
    public async Task ALeapCountsOnlyOnceASecondSourceSaysTheSame(double leap, bool confirmed)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var price = Price("a", (decimal)leap);
        var first = FakePrices.Of(Price("a"), Price("b"));
        var second = new FakePrices("Second", () => confirmed ? [price] : [Price("a")]);
        var catalog = Catalog(h, first, second);
        await catalog.RefreshAsync("fake", true, _ct);

        first.Answer = () => [price, Price("b", 2m)];
        var read = await catalog.RefreshAsync("fake", true, _ct);

        Assert.Equal(confirmed ? price : Price("a"), read.Find("a"));
        Assert.Equal(2m, read.Find("b")!.Rates.Input);
        Assert.Equal(confirmed, read.Problem is null);
        Assert.Equal(1, second.Asked);
    }

    [Fact]
    public async Task TheSamePricesAreSavedAgainOnlyAfterHalfADay()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var catalog = Catalog(h, FakePrices.Of(Price("a")));
        await catalog.RefreshAsync("fake", true, _ct);
        var first = await VersionAsync(h);

        _clock.Now += TimeSpan.FromHours(1);
        await catalog.RefreshAsync("fake", true, _ct);
        Assert.Equal(first, await VersionAsync(h));

        _clock.Now += TimeSpan.FromHours(12);
        await catalog.RefreshAsync("fake", true, _ct);
        Assert.Equal(first + 1, await VersionAsync(h));
    }

    [Fact]
    public async Task TheOwnersPriceFillsAGapAndStepsBackForAListedOne()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var source = FakePrices.Of(Price("a"));
        var catalog = Catalog(h, source);

        await catalog.SetOwnAsync("fake", "My-Model", new ModelRates(7m, 8m, 7m, 7m), "admin", _ct);
        await catalog.RefreshAsync("fake", true, _ct);

        // Also after a restart.
        var saved = await Catalog(h, source).GetAsync("fake", _ct);
        Assert.Equal(7m, saved.Find("my-model")!.Rates.Input);
        Assert.True(saved.IsOwn("my-model"));
        source.Answer = () => [Price("my-model", 9m)];
        var listed = await catalog.RefreshAsync("fake", true, _ct);
        Assert.Equal((9m, false), (listed.Find("my-model")!.Rates.Input, listed.IsOwn("my-model")));
        Assert.Empty((await catalog.SetOwnAsync("fake", "my-model", null, "admin", _ct)).Own);
    }

    [Theory]
    [InlineData("\"not prices\"")]
    [InlineData("{}")]
    public async Task SavedPricesThatCannotBeReadAreAskedForAgain(string json)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await h.Config.SetAsync(SettingScope.Global, ModelPriceCatalog.SettingOf("fake"), json, "test", _ct);
        var catalog = Catalog(h, FakePrices.Of(Price("a")));

        Assert.Empty((await catalog.GetAsync("fake", _ct)).Listed);
        Assert.NotNull((await catalog.RefreshAsync("fake", false, _ct)).Find("a"));
    }

    [Fact]
    public async Task ThePageThatIsClosedStopsTheQuestion()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        using var closed = new CancellationTokenSource();
        var source = new FakePrices("First", () =>
        {
            closed.Cancel();
            throw new OperationCanceledException(closed.Token);
        });
        var catalog = Catalog(h, source);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.RefreshAsync("fake", true, closed.Token));

        source.Answer = () => [Price("a")];
        Assert.NotNull((await catalog.RefreshAsync("fake", true, _ct)).Find("a"));
    }
}
