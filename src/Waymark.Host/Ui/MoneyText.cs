using System.Globalization;
using Waymark.Core.Agents;

namespace Waymark.Host.Ui;

/// <summary>Writes dollars the same way on every page. $0.00 is said only of what cost nothing, never of a cost that is small or not known.</summary>
public static class MoneyText
{
    public const string NoPrice = "no price";

    private const long NanosPerDollar = 1_000_000_000;

    /// <summary>"$12.35", "$0.18", "$0.035", "under $0.001": small amounts get the third place, or nearly every run would cost the same.</summary>
    public static string Amount(long nanos) => nanos switch
    {
        <= 0 => "$0.00",
        < NanosPerDollar / 1_000 => "under $0.001",
        < 99_500_000 => "$" + Dollars(nanos).ToString("0.000", CultureInfo.InvariantCulture),
        _ => "$" + Dollars(nanos).ToString("N2", CultureInfo.InvariantCulture),
    };

    /// <summary>With "about" before what was estimated, and "no price" when nobody knows any of it.</summary>
    public static string Of(AgentCost cost)
    {
        ArgumentNullException.ThrowIfNull(cost);
        return cost switch
        {
            { Nanos: 0, Unpriced: true } => NoPrice,
            { Nanos: >= NanosPerDollar / 1_000, Estimated: true } => "about " + Amount(cost.Nanos),
            _ => Amount(cost.Nanos),
        };
    }

    /// <summary>"$0.0173": one line of a breakdown, where the parts of a cent matter.</summary>
    public static string Fine(long nanos) => nanos switch
    {
        <= 0 => "$0.00",
        < NanosPerDollar / 10_000 => "under $0.0001",
        _ => "$" + Dollars(nanos).ToString("#,0.0000", CultureInfo.InvariantCulture),
    };

    /// <summary>The price of a million tokens: "$5", "$0.10", "$0.125".</summary>
    public static string Rate(decimal dollars) => "$" + dollars.ToString(dollars == decimal.Truncate(dollars) ? "#,0" : "#,0.00##", CultureInfo.InvariantCulture);

    /// <summary>"47%", "&lt;1%"; empty when there is no whole.</summary>
    public static string Share(long part, long whole)
    {
        if (part <= 0 || whole <= 0)
        {
            return whole <= 0 ? string.Empty : "0%";
        }

        var percent = 100d * part / whole;
        return percent < 1 ? "<1%" : percent.ToString("0", CultureInfo.InvariantCulture) + "%";
    }

    private static decimal Dollars(long nanos) => (decimal)nanos / NanosPerDollar;
}
