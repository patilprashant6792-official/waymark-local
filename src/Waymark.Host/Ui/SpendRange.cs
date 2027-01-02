using System.Globalization;

namespace Waymark.Host.Ui;

/// <summary>The stretches of time the owner can ask the cost of.</summary>
public enum SpendPeriod
{
    ThisMonth,
    LastSevenDays,
    LastThirtyDays,
    LastMonth,

    /// <summary>From one date to another.</summary>
    Dates
}

/// <summary>Days of the owner's calendar, both included.</summary>
public sealed record SpendRange(SpendPeriod Period, DateOnly From, DateOnly To)
{
    /// <summary>More days than this cannot be told apart in a chart.</summary>
    public const int MostDays = 366;

    public int Days => To.DayNumber - From.DayNumber + 1;

    public static SpendRange Of(SpendPeriod period, DateOnly today)
    {
        var month = new DateOnly(today.Year, today.Month, 1);
        return period switch
        {
            SpendPeriod.LastSevenDays => new(period, today.AddDays(-6), today),
            SpendPeriod.LastThirtyDays => new(period, today.AddDays(-29), today),
            SpendPeriod.LastMonth => new(period, month.AddMonths(-1), month.AddDays(-1)),
            _ => new(SpendPeriod.ThisMonth, month, today),
        };
    }

    /// <summary>Two dates in either order; days to come are cut off, and so is what is more than a year back from the last of them.</summary>
    public static SpendRange Between(DateOnly one, DateOnly other, DateOnly today)
    {
        var (from, to) = one <= other ? (one, other) : (other, one);
        to = to > today ? today : to;
        from = from > to ? to : from;
        return new(SpendPeriod.Dates, from < to.AddDays(1 - MostDays) ? to.AddDays(1 - MostDays) : from, to);
    }

    /// <summary>The same period on another day: "this month" grows with the day, two dates stay.</summary>
    public SpendRange On(DateOnly today) => Period == SpendPeriod.Dates ? this : Of(Period, today);

    public static string Label(SpendPeriod period) => period switch
    {
        SpendPeriod.ThisMonth => "This month",
        SpendPeriod.LastSevenDays => "Last 7 days",
        SpendPeriod.LastThirtyDays => "Last 30 days",
        SpendPeriod.LastMonth => "Last month",
        _ => "From and to",
    };

    /// <summary>"2 January", "1 to 2 January", "4 December to 2 January", with the year when it is not this one.</summary>
    public string DatesText(DateOnly today)
    {
        var year = To.Year == today.Year ? string.Empty : " " + To.Year.ToString(CultureInfo.InvariantCulture);
        return From == To ? Day(To, "d MMMM") + year
            : From.Year == To.Year && From.Month == To.Month ? $"{Day(From, "%d")} to {Day(To, "d MMMM")}{year}"
            : $"{Day(From, From.Year == To.Year || To.Year == today.Year ? "d MMMM" : "d MMMM yyyy")} to {Day(To, "d MMMM")}{year}";
    }

    /// <summary>The address of the Stats page that shows these days.</summary>
    public string StatsHref => string.Create(CultureInfo.InvariantCulture, $"stats?from={From:yyyy-MM-dd}&to={To:yyyy-MM-dd}#{SpendView.StatsAnchor}");

    private static string Day(DateOnly day, string format) => day.ToString(format, CultureInfo.InvariantCulture);
}
