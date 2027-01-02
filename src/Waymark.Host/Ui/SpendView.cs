using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Host.Agents.Pricing;

namespace Waymark.Host.Ui;

/// <summary>What some of the runs cost together.</summary>
/// <param name="Runs">How many pieces of work there were; one that was interrupted and started again is one.</param>
/// <param name="PricedRuns">Those with a price, which the averages are about.</param>
/// <param name="UnpricedRuns">Those nobody could price, or not wholly.</param>
/// <param name="UsefulRuns">Those that did or found something.</param>
/// <param name="Quiet">The checks that found nothing new.</param>
/// <param name="Unpriced">The tokens that are not in the cost.</param>
public sealed record SpendSum(
    AgentCostParts Parts, AgentUsage Usage, bool Estimated, int Runs, int PricedRuns, int UnpricedRuns, int UsefulRuns, int QuietRuns, long Quiet, long Unpriced)
{
    public long Nanos => Parts.Total;

    public AgentCost Cost => new(Nanos, Estimated, UnpricedRuns > 0);

    /// <summary>What one run cost on average; null when none has a price.</summary>
    public AgentCost? PerRun => PricedRuns == 0 ? null : new AgentCost(Nanos / PricedRuns, Estimated);

    /// <summary>What a run that did something cost, the checks and failures on the way to it included; null when none did.</summary>
    public AgentCost? PerUseful => UsefulRuns == 0 || PricedRuns == 0 ? null : new AgentCost(Nanos / UsefulRuns, Estimated);
}

/// <summary>One line of "where it went": an agent, the deleted agents, or a model.</summary>
/// <param name="Slot">Which colour it has in the bar, from 1; the last one is for everything behind it.</param>
/// <param name="Model">The model most of it ran on.</param>
public sealed record SpendRow(string Name, string? Href, SpendSum Sum, string Share, int Slot, double Start, double Width, string Model);

/// <summary>One day of the chart.</summary>
/// <param name="Label">Under the bar; empty for most days when there are many.</param>
/// <param name="Value">Over the bar: only the dearest day has one.</param>
public sealed record SpendDay(DateOnly Day, string Title, double Left, double Top, double Width, double Height, bool Estimated, string Label, string? Value);

/// <summary>The days of a range as bars, with the lines behind them.</summary>
public sealed record SpendChart(IReadOnlyList<SpendDay> Days, IReadOnlyList<(double At, string Text)> Lines, bool AnyEstimated);

/// <summary>One kind of token that was paid for.</summary>
/// <param name="Rate">What a million of them cost.</param>
public sealed record SpendKind(string Name, long Tokens, string Rate, long Nanos);

/// <summary>What the Team page tells of one agent's cost.</summary>
/// <param name="PerToken">What a token that counts against the limit usually costs, with what is read again from the cache; null when that is not known.</param>
public sealed record SpendOfAgent(AgentCost Today, AgentCost Month, AgentCost? PerRun, AgentCost? PerUseful, double? PerToken)
{
    public static SpendOfAgent None { get; } = new(new AgentCost(0), new AgentCost(0), null, null, null);
}

/// <summary>What the pages say about the cost of agents. Pure, so it is tested on its own.</summary>
public static class SpendView
{
    public const string StatsAnchor = "agents-cost";
    public const int ChartWidth = 960;
    public const int ChartHeight = 190;

    /// <summary>The colours of the bar; what comes after them shares the last.</summary>
    public const int Slots = 5;

    private const double Ground = 160;
    private const double Highest = 24;
    private const double ChartLeft = 46;

    /// <summary>More days than this, and only some are named.</summary>
    private const int NamedDays = 8;

    public static SpendSum Sum(IEnumerable<AgentCostEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var parts = AgentCostParts.Zero;
        var usage = AgentUsage.Zero;
        var estimated = false;
        var (quiet, unpriced) = (0L, 0L);
        HashSet<long> runs = [], priced = [], without = [], useful = [], checks = [];
        foreach (var entry in entries)
        {
            runs.Add(entry.TaskId);
            if (entry.Result == AgentCostResult.Useful)
            {
                useful.Add(entry.TaskId);
            }

            if (entry.Result == AgentCostResult.Quiet)
            {
                checks.Add(entry.TaskId);
                quiet += entry.Cost.Total;
            }

            if (entry.State == AgentCostState.None)
            {
                without.Add(entry.TaskId);
                unpriced += entry.Usage.Total;
                continue;
            }

            priced.Add(entry.TaskId);
            estimated |= entry.State == AgentCostState.Estimate;
            parts = parts.Add(entry.Cost);
            usage = usage.Add(entry.Usage);
        }

        return new SpendSum(parts, usage, estimated, runs.Count, priced.Count, without.Count, useful.Count, checks.Count, quiet, unpriced);
    }

    /// <summary>Who cost what, the dearest first. Agents that are gone stand together: their names say nothing any more, and there can be many.</summary>
    public static IReadOnlyList<SpendRow> ByAgent(IReadOnlyList<AgentCostEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return Rows(entries.GroupBy(entry => entry.AgentGone ? 0 : entry.AgentId).Select(group =>
        {
            var last = group.Last();
            var gone = group.Select(entry => entry.AgentId).Distinct().Count();
            return (group.Key == 0 ? gone == 1 ? $"{last.AgentName}, deleted" : string.Create(CultureInfo.InvariantCulture, $"{gone} deleted agents") : last.AgentName,
                group.Key == 0 ? null : AgentSections.Work.Href(last.AgentId), group.AsEnumerable());
        }));
    }

    public static IReadOnlyList<SpendRow> ByModel(IReadOnlyList<AgentCostEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return Rows(entries.GroupBy(entry => ModelIds.Canonical(entry.Model)).Select(group => (ModelName(group.Key), (string?)null, group.AsEnumerable())));
    }

    private static IReadOnlyList<SpendRow> Rows(IEnumerable<(string Name, string? Href, IEnumerable<AgentCostEntry> Entries)> groups)
    {
        var all = groups.Select(group => (group.Name, group.Href, Entries: group.Entries.ToList())).Select(group => (group.Name, group.Href, group.Entries, Sum: Sum(group.Entries)))
            .OrderByDescending(group => group.Sum.Nanos).ThenBy(group => group.Name, StringComparer.Ordinal).ToList();
        var whole = all.Sum(group => group.Sum.Nanos);
        var rows = new List<SpendRow>(all.Count);
        var start = 0d;
        foreach (var (name, href, entries, sum) in all)
        {
            var width = whole == 0 ? 0 : 100d * sum.Nanos / whole;
            var model = entries.GroupBy(entry => entry.Model).OrderByDescending(group => group.Sum(entry => entry.Usage.Total)).First().Key;
            rows.Add(new SpendRow(name, href, sum, sum is { Nanos: 0, UnpricedRuns: > 0 } ? string.Empty : MoneyText.Share(sum.Nanos, whole), Math.Min(rows.Count + 1, Slots), start, width, ModelName(model)));
            start += width;
        }

        return rows;
    }

    /// <summary>"Haiku 5.5" for claude-haiku-5-5-20260901; any other model keeps its id.</summary>
    public static string ModelName(string model)
    {
        var parts = ModelIds.Canonical(model).Split('-');
        return parts is ["claude", { Length: > 1 } family, .. { Length: 1 or 2 } version] && version.All(part => part.Length > 0 && part.All(char.IsAsciiDigit))
            ? $"{char.ToUpperInvariant(family[0])}{family[1..]} {string.Join('.', version)}"
            : model;
    }

    /// <summary>Costs added up; null when none of them is known. One estimate makes the sum an estimate.</summary>
    public static AgentCost? Together(IEnumerable<AgentCost?> costs)
    {
        ArgumentNullException.ThrowIfNull(costs);
        var known = costs.OfType<AgentCost>().ToList();
        return known.Count == 0 ? null : new AgentCost(known.Sum(cost => cost.Nanos), known.Any(cost => cost.Estimated), known.Any(cost => cost.Unpriced));
    }

    /// <summary>"and 14 runs without a price": what is missing from the total.</summary>
    public static string? UnpricedText(SpendSum sum)
    {
        ArgumentNullException.ThrowIfNull(sum);
        return sum.UnpricedRuns == 0 ? null : $"and {AgentWords.Count(sum.UnpricedRuns, "run")} without a price";
    }

    /// <summary>"$0.21 on 120 quiet checks"; null when they cost nothing worth telling.</summary>
    public static string? QuietText(SpendSum sum)
    {
        ArgumentNullException.ThrowIfNull(sum);
        return sum.Quiet <= 0 ? null : $"{MoneyText.Of(new AgentCost(sum.Quiet, sum.Estimated))} on {AgentWords.Count(sum.QuietRuns, "quiet check")}";
    }

    /// <summary>What was paid for, the dearest kind of token first; kinds that were not used are left out.</summary>
    public static IReadOnlyList<SpendKind> Kinds(IReadOnlyList<AgentCostEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var all = entries.Aggregate(AgentUsage.Zero, (total, entry) => total.Add(entry.Usage));
        var sum = Sum(entries);
        var (priced, cost) = (sum.Usage, sum.Parts);
        return
        [
            .. new[]
            {
                Kind("Read again from the cache", all.CacheReadTokens, priced.CacheReadTokens, cost.CacheRead),
                Kind("Stored in the cache", all.CacheWriteTokens, priced.CacheWriteTokens, cost.CacheWrite),
                Kind("What was written", all.OutputTokens, priced.OutputTokens, cost.Output),
                Kind("New input", all.InputTokens, priced.InputTokens, cost.Input),
            }.Where(kind => kind.Tokens > 0).OrderByDescending(kind => kind.Nanos).ThenByDescending(kind => kind.Tokens),
        ];

        // What was paid, by the tokens it was paid for: one price for a run on one model, the average of several.
        static SpendKind Kind(string name, long tokens, long priced, long nanos) =>
            new(name, tokens, priced == 0 ? MoneyText.NoPrice : MoneyText.Rate(Math.Round((decimal)nanos / priced / 1_000, 4)), nanos);
    }

    /// <summary>Under the breakdown of one piece of work: its model, how its price was found, what counts against the limit, and what an interruption cost.</summary>
    public static string TaskNote(IReadOnlyList<AgentCostEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var sum = Sum(entries);
        var models = string.Join(" and ", entries.Select(entry => ModelName(entry.Model)).Distinct(StringComparer.Ordinal));
        var priced = sum is { UnpricedRuns: > 0, Nanos: 0 } ? "whose price is in no list"
            : sum.UnpricedRuns > 0 ? "partly without a price"
            : sum.Estimated ? "priced afterwards from its tokens" : "priced when it ran";
        var counted = entries.Sum(entry => entry.Usage.Counted);
        var text = $"{models}, {priced}. {AgentsView.Tokens(counted)} tokens count against its daily limit; what it read from the cache does not.";
        var last = entries.Count == 0 ? default : entries.Max(entry => entry.StartedUtc);
        var cut = entries.Where(entry => entry.StartedUtc != last).ToList();
        return cut.Count == 0 ? text : $"{text} {MoneyText.Of(Sum(cut).Cost)} of it went to {AgentWords.Count(cut.Select(entry => entry.StartedUtc).Distinct().Count(), "start")} that Waymark's stop cut off.";
    }

    /// <summary>One bar for each day, also for those without work, so the time between two bars is always the same.</summary>
    /// <param name="dayOf">The owner's day of a moment.</param>
    public static SpendChart Chart(IReadOnlyList<AgentCostEntry> entries, SpendRange range, DateOnly today, Func<DateTimeOffset, DateOnly> dayOf)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(range);
        ArgumentNullException.ThrowIfNull(dayOf);
        var byDay = entries.Where(entry => entry.State != AgentCostState.None).GroupBy(entry => dayOf(entry.StartedUtc))
            .ToDictionary(group => group.Key, group => (Nanos: group.Sum(entry => entry.Cost.Total), Estimated: group.Any(entry => entry.State == AgentCostState.Estimate)));
        var most = byDay.Count == 0 ? 0 : byDay.Values.Max(day => day.Nanos);
        var (top, step) = Scale(most);
        var place = (ChartWidth - ChartLeft) / range.Days;
        var width = Math.Min(44, Math.Max(1.5, place * 0.72));
        var every = range.Days <= NamedDays ? 1 : (int)Math.Ceiling(range.Days / (double)NamedDays);
        var named = false;
        var days = new List<SpendDay>(range.Days);
        for (var index = 0; index < range.Days; index++)
        {
            var day = range.From.AddDays(index);
            var (nanos, estimated) = byDay.GetValueOrDefault(day);
            var height = nanos == 0 ? 0 : Math.Max(1.5, (Ground - Highest) * nanos / top);
            var isTop = !named && nanos > 0 && nanos == most;
            named |= isTop;
            var last = range.Days - 1 - index;
            days.Add(new SpendDay(
                day,
                $"{day.ToString("d MMM", CultureInfo.InvariantCulture)}: {MoneyText.Of(new AgentCost(nanos, estimated))}",
                Math.Round(ChartLeft + (index * place) + ((place - width) / 2), 1),
                Math.Round(Ground - height, 1),
                Math.Round(width, 1),
                Math.Round(height, 1),
                estimated,
                last % every != 0 ? string.Empty : day == today ? "Today" : day.ToString("d MMM", CultureInfo.InvariantCulture),
                isTop ? MoneyText.Amount(nanos) : null));
        }

        var lines = new List<(double, string)>();
        for (var at = 0L; at <= top && step > 0; at += step)
        {
            lines.Add((Math.Round(Ground - ((Ground - Highest) * at / top), 1), at == 0 ? "$0" : MoneyText.Rate((decimal)at / 1_000_000_000)));
        }

        return new SpendChart(days, lines, days.Any(day => day.Estimated));
    }

    // Two to five round steps that end at or above the dearest day.
    private static (long Top, long Step) Scale(long most)
    {
        if (most <= 0)
        {
            return (1, 0);
        }

        var step = (long)Math.Pow(10, Math.Floor(Math.Log10(most)));
        foreach (var part in new[] { step / 5, step / 2, step, step * 2, step * 5 })
        {
            if (part > 0 && most <= part * 4)
            {
                return ((((most - 1) / part) + 1) * part, part);
            }
        }

        return (most, most);
    }

    /// <summary>What one agent cost today and this month, and what a token of its limit usually costs, from its last days.</summary>
    /// <param name="entries">Its costs since the first of the month or a week ago, whichever is earlier.</param>
    public static SpendOfAgent OfAgent(IReadOnlyList<AgentCostEntry> entries, DateOnly today, Func<DateTimeOffset, DateOnly> dayOf)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(dayOf);
        if (entries.Count == 0)
        {
            return SpendOfAgent.None;
        }

        var month = Sum(entries.Where(entry => dayOf(entry.StartedUtc) >= SpendRange.Of(SpendPeriod.ThisMonth, today).From));
        var usual = Sum(UsualOf(entries, today, dayOf));
        // On the first days of a month its own average would be that of a run or two.
        var average = month.PricedRuns >= usual.PricedRuns ? month : usual;
        return new SpendOfAgent(Sum(entries.Where(entry => dayOf(entry.StartedUtc) == today)).Cost, month.Cost, average.PerRun, average.PerUseful, PerToken(usual));
    }

    /// <summary>The first day the Team page needs costs from.</summary>
    public static DateOnly Since(DateOnly today)
    {
        var month = SpendRange.Of(SpendPeriod.ThisMonth, today).From;
        var week = today.AddDays(1 - AgentSpending.UsualDays);
        return month < week ? month : week;
    }

    private static IEnumerable<AgentCostEntry> UsualOf(IReadOnlyList<AgentCostEntry> entries, DateOnly today, Func<DateTimeOffset, DateOnly> dayOf) =>
        entries.Where(entry => dayOf(entry.StartedUtc) > today.AddDays(-AgentSpending.UsualDays));

    /// <summary>What a token that counts against a limit costs, all others that come with it included; null without any.</summary>
    public static double? PerToken(SpendSum sum)
    {
        ArgumentNullException.ThrowIfNull(sum);
        return sum.Usage.Counted > 0 && sum.Nanos > 0 ? (double)sum.Nanos / sum.Usage.Counted : null;
    }

    /// <summary>What an agent would have paid for the same tokens on another model; null when that model has no price, or the agent used none.</summary>
    public static long? At(ModelPrice? price, AgentUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return price is null || usage.Total == 0 ? null : price.Rates.CostOf(usage).Total;
    }

    /// <summary>"about $2.94": what a limit costs when it is used up; null when that cannot be said.</summary>
    public static string? LimitText(double? perToken, long tokens) =>
        perToken is { } each && tokens > 0 ? MoneyText.Of(new AgentCost((long)Math.Min(each * tokens, long.MaxValue / 2), Estimated: true)) : null;

    /// <summary>"16 times as much", "half as much", "about the same": another cost beside what was paid.</summary>
    public static string TimesText(long other, long paid)
    {
        if (paid <= 0)
        {
            return string.Empty;
        }

        var times = (double)other / paid;
        return times switch
        {
            >= 9.5 => string.Create(CultureInfo.InvariantCulture, $"{times:0} times as much"),
            >= 1.15 => string.Create(CultureInfo.InvariantCulture, $"{times:0.#} times as much"),
            > 0.87 => "about the same",
            _ => string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, times * 100):0}% of it"),
        };
    }

    /// <summary>"$0.10 · $0.50", in and out.</summary>
    public static string PriceText(ModelPrice? price) => price is null ? MoneyText.NoPrice : $"{MoneyText.Rate(price.Rates.Input)} · {MoneyText.Rate(price.Rates.Output)}";

    /// <summary>The whole price, for the one who points at it or uses a screen reader.</summary>
    public static string PriceTitle(ModelPrice? price)
    {
        if (price is null)
        {
            return "Its price is in no list Waymark reads";
        }

        var text = $"A million tokens: {Words(price.Rates)}";
        return price is { LongAbove: { } above, LongRates: { } longer } ? $"{text}. A request with more than {AgentsView.Tokens(above)} tokens: {Words(longer)}" : text;

        static string Words(ModelRates rates) =>
            $"{MoneyText.Rate(rates.Input)} in, {MoneyText.Rate(rates.Output)} out, {MoneyText.Rate(rates.CacheWrite)} stored in the cache, {MoneyText.Rate(rates.CacheRead)} read from it";
    }

    /// <summary>How current the prices are.</summary>
    /// <param name="provider">The provider's name.</param>
    /// <param name="reads">False when the owner switched the reading off.</param>
    public static string PricesText(ModelPriceList prices, string provider, bool reads, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(prices);
        var age = prices.ReadUtc is { } read ? DisplayFormat.Ago(read, now) : null;
        return (reads, prices.Problem, age) switch
        {
            (false, _, null) => "Waymark is set not to read prices (Waymark:Agents:ReadPrices).",
            (false, _, { } when) => $"Waymark is set not to read prices (Waymark:Agents:ReadPrices). These are from {when}.",
            (_, null, null) => $"The prices of {provider} have not been read yet.",
            (_, null, { } when) when prices.Source?.Contains(provider, StringComparison.OrdinalIgnoreCase) == true => $"Prices live from {provider}, checked {when}.",
            (_, null, { } when) => $"Prices from {prices.Source}, checked {when}.",
            (_, { } problem, null) => $"{problem} Until prices can be read, costs are kept as tokens and priced later.",
            (_, { } problem, { } when) => $"{problem} The prices of {when} count until then.",
        };
    }

    /// <summary>"Claude Sonnet 5.6, a million in: $2 to $3 since 2 Jan 11:40": the parts of a price that changed.</summary>
    public static string ChangeText(ModelPriceChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (before, after) = (change.Before.Rates, change.After.Rates);
        var parts = new (string Name, decimal Was, decimal Is)[]
        {
            ("in", before.Input, after.Input), ("out", before.Output, after.Output), ("stored in the cache", before.CacheWrite, after.CacheWrite), ("read from the cache", before.CacheRead, after.CacheRead),
        }.Where(part => part.Was != part.Is).Select(part => $"{MoneyText.Rate(part.Was)} to {MoneyText.Rate(part.Is)} for a million {part.Name}").ToList();
        var what = parts.Count == 0 ? "another price for long requests" : string.Join(", ", parts);
        return $"{ModelName(change.Model)}: {what}, since {DisplayFormat.DayAndClock(change.SeenUtc)}. Runs before that keep their cost.";
    }
}
