using Waymark.Core.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

/// <summary>How dollars and stretches of days are written, and how a price is read from its fields.</summary>
public sealed class MoneyAndRangeTests
{
    private static readonly DateOnly Today = new(2027, 1, 2);

    private static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(0, "$0.00")]
    [InlineData(1, "under $0.001")]
    [InlineData(999_999, "under $0.001")]
    [InlineData(1_000_000, "$0.001")]
    [InlineData(35_400_000, "$0.035")]
    [InlineData(99_499_999, "$0.099")]
    [InlineData(99_500_000, "$0.10")]
    [InlineData(12_346_000_000, "$12.35")]
    [InlineData(1_234_000_000_000, "$1,234.00")]
    public void AmountsShowWhatMatters(long nanos, string expected) => Assert.Equal(expected, MoneyText.Amount(nanos));

    [Theory]
    [InlineData(0, false, true, "no price")]
    [InlineData(0, false, false, "$0.00")]
    [InlineData(180_000_000, true, false, "about $0.18")]
    [InlineData(180_000_000, false, true, "$0.18")]
    [InlineData(5, true, false, "under $0.001")]
    public void AnEstimateAndAMissingPriceAreSaid(long nanos, bool estimated, bool unpriced, string expected) => Assert.Equal(expected, MoneyText.Of(new AgentCost(nanos, estimated, unpriced)));

    [Theory]
    [InlineData(0, "$0.00")]
    [InlineData(1, "under $0.0001")]
    [InlineData(17_300_000, "$0.0173")]
    public void ABreakdownShowsPartsOfACent(long nanos, string expected) => Assert.Equal(expected, MoneyText.Fine(nanos));

    [Theory]
    [InlineData("5", "$5")]
    [InlineData("0.1", "$0.10")]
    [InlineData("0.125", "$0.125")]
    [InlineData("1234", "$1,234")]
    public void ARateKeepsItsPlaces(string dollars, string expected) => Assert.Equal(expected, MoneyText.Rate(decimal.Parse(dollars, System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData(47, 100, "47%")]
    [InlineData(1, 1_000, "<1%")]
    [InlineData(0, 10, "0%")]
    [InlineData(0, 0, "")]
    public void AShareNeverRoundsToNothing(long part, long whole, string expected) => Assert.Equal(expected, MoneyText.Share(part, whole));

    [Theory]
    [InlineData(SpendPeriod.ThisMonth, "2027-01-01", "2027-01-02", 2, "1 to 2 January")]
    [InlineData(SpendPeriod.LastSevenDays, "2026-12-27", "2027-01-02", 7, "27 December to 2 January")]
    [InlineData(SpendPeriod.LastThirtyDays, "2026-12-04", "2027-01-02", 30, "4 December to 2 January")]
    [InlineData(SpendPeriod.LastMonth, "2026-12-01", "2026-12-31", 31, "1 to 31 December 2026")]
    public void APeriodIsDaysOfTheCalendar(SpendPeriod period, string from, string to, int days, string text)
    {
        var range = SpendRange.Of(period, Today);

        Assert.Equal((Day(from), Day(to), days, text), (range.From, range.To, range.Days, range.DatesText(Today)));
        Assert.Equal(5, Enum.GetValues<SpendPeriod>().Select(SpendRange.Label).Distinct().Count());
    }

    [Theory]
    [InlineData("2026-12-20", "2026-12-10", "2026-12-10", "2026-12-20")]
    [InlineData("2026-12-20", "2027-03-01", "2026-12-20", "2027-01-02")]
    [InlineData("2027-02-05", "2027-02-09", "2027-01-02", "2027-01-02")]
    [InlineData("2020-01-01", "2027-01-02", "2026-01-02", "2027-01-02")]
    public void TwoDatesBecomeARangeThatExists(string one, string other, string from, string to)
    {
        var range = SpendRange.Between(Day(one), Day(other), Today);

        Assert.Equal((Day(from), Day(to)), (range.From, range.To));
        Assert.InRange(range.Days, 1, SpendRange.MostDays);
    }

    [Fact]
    public void DatesAreSaidWithTheYearWhenItMatters()
    {
        Assert.Equal("2 January", SpendRange.Between(Today, Today, Today).DatesText(Today));
        Assert.Equal("4 December 2025 to 2 January 2026", SpendRange.Between(Day("2025-12-04"), Day("2026-01-02"), Today).DatesText(Today));
    }

    [Fact]
    public void AtMidnightAPeriodMovesOnAndDatesStay()
    {
        var tomorrow = Today.AddDays(1);
        var dates = SpendRange.Between(Day("2026-12-10"), Day("2026-12-20"), Today);

        Assert.Equal(tomorrow, SpendRange.Of(SpendPeriod.ThisMonth, Today).On(tomorrow).To);
        Assert.Same(dates, dates.On(tomorrow));
    }

    [Fact]
    public void TheStatsPageOpensOnTheSameDays() => Assert.Equal("stats?from=2027-01-01&to=2027-01-02#agents-cost", SpendRange.Of(SpendPeriod.ThisMonth, Today).StatsHref);

    [Fact]
    public void AnOwnPriceNeedsInAndOutAndTheCacheIsLikeIn()
    {
        Assert.Equal(new ModelRates(0.25m, 1m, 0.25m, 0.25m), OwnPrice.Read(" $0.25 ", "1", "", " ").Rates);
        Assert.Equal(new ModelRates(0.25m, 1m, 0.3m, 0.02m), OwnPrice.Read("0.25", "1", "0.3", "0.02").Rates);
    }

    [Theory]
    [InlineData("", "1", "", "", "In and out")]
    [InlineData("1", "free", "", "", "In and out")]
    [InlineData("-1", "1", "", "", "In and out")]
    [InlineData("10001", "1", "", "", "In and out")]
    [InlineData("1,5", "1", "", "", "In and out")]
    [InlineData("1", "1", "x", "", "the cache")]
    [InlineData("1", "1", "", "x", "the cache")]
    public void AnOwnPriceThatIsNoNumberIsRefused(string input, string output, string write, string read, string problem)
    {
        var (rates, said) = OwnPrice.Read(input, output, write, read);

        Assert.Null(rates);
        Assert.Contains(problem, said, StringComparison.Ordinal);
    }
}
