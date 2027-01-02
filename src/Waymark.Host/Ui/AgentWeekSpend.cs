using Waymark.Core.Agents;
using Waymark.Host.Agents.Pricing;

namespace Waymark.Host.Ui;

/// <summary>
/// What an agent used and paid on its last seven days, to say what its limit costs and what another model would have cost for the same work. For an agent
/// that has not worked lately it is the same of the whole team.
/// </summary>
/// <param name="Entries">What those days cost.</param>
/// <param name="OfTeam">The entries are those of every agent, because it has none of its own.</param>
/// <param name="Before">What the day or two before cost: a limit's days are those of UTC and can begin there.</param>
public sealed record AgentWeekSpend(IReadOnlyList<AgentCostEntry> Entries, ModelPriceList Prices, bool OfTeam, IReadOnlyList<AgentCostEntry>? Before = null)
{
    public SpendSum Sum { get; } = SpendView.Sum(Entries);

    /// <summary>The tokens every comparison is about: those that were paid for, or all of them when nobody could price any.</summary>
    public AgentUsage Usage => Sum.PricedRuns > 0 ? Sum.Usage : Entries.Aggregate(AgentUsage.Zero, (sum, entry) => sum.Add(entry.Usage));

    /// <summary>The model most of it ran on, in its one spelling.</summary>
    public string? RanOn { get; } = Entries.GroupBy(entry => ModelIds.Canonical(entry.Model)).OrderByDescending(group => group.Sum(entry => entry.Usage.Total)).FirstOrDefault()?.Key;

    /// <summary>Reads it for one agent, or for the whole team when that agent has done nothing lately or is not there yet.</summary>
    public static async Task<AgentWeekSpend> LoadAsync(AgentSpending spending, long? agentId, string provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spending);
        var today = spending.Today;
        var first = today.AddDays(1 - AgentSpending.UsualDays);
        var prices = await spending.PricesAsync(provider, ct);
        if (agentId is { } id)
        {
            var own = await spending.ListAsync(first.AddDays(-2), today, id, ct);
            var week = own.Where(entry => spending.DayOf(entry.StartedUtc) >= first).ToList();
            if (week.Count > 0)
            {
                return new AgentWeekSpend(week, prices, false, [.. own.Where(entry => spending.DayOf(entry.StartedUtc) < first)]);
            }
        }

        return new AgentWeekSpend(await spending.ListAsync(first, today, null, ct), prices, true);
    }

    /// <summary>It ran on this model, so what it paid is known and not worked out.</summary>
    public bool IsOn(string? model) => !OfTeam && RanOn is { } ran && ran == ModelIds.Canonical(model);

    /// <summary>What the same tokens cost on a model: what was paid, on the one it ran on. Null when that cannot be said.</summary>
    public AgentCost? On(string? model) =>
        IsOn(model) && Sum.PricedRuns > 0 ? Sum.Cost
        : SpendView.At(Prices.Find(model), Usage) is { } nanos ? new AgentCost(nanos, Estimated: true) : null;

    /// <summary>"about $2.94": what a limit usually costs on a model when it is used up.</summary>
    public string? LimitText(string? model, long tokens) =>
        Usage.Counted > 0 && On(model) is { Nanos: > 0 } cost ? SpendView.LimitText((double)cost.Nanos / Usage.Counted, tokens) : null;

    /// <summary>"16 times as much" beside the model it runs on; empty for that one and where nothing was paid.</summary>
    public string TimesText(string? model) => OfTeam || IsOn(model) || Sum.Nanos == 0 || On(model) is not { } other ? string.Empty : SpendView.TimesText(other.Nanos, Sum.Nanos);

    /// <summary>Said when the model in the field costs at least twice what the one it ran on does; null otherwise.</summary>
    public string? DearerText(string? model, string name)
    {
        if (OfTeam || IsOn(model) || Sum.Nanos == 0 || On(model) is not { } other || other.Nanos < Sum.Nanos * 2L)
        {
            return null;
        }

        return $"{name} costs {SpendView.TimesText(other.Nanos, Sum.Nanos)} for the same work: its last 7 days would have cost {MoneyText.Of(other)} instead of {MoneyText.Amount(Sum.Nanos)}.";
    }

    /// <summary>Said of a model that asks more for a long request; null for every other.</summary>
    public string? LongText(string? model) =>
        Prices.Find(model) is { LongAbove: { } above, LongRates: { } rates }
            ? $"A request with more than {AgentsView.Tokens(above)} tokens is billed at {MoneyText.Rate(rates.Input)} in and {MoneyText.Rate(rates.Output)} out."
            : null;

    /// <summary>What each UTC day cost: the days of a limit.</summary>
    public IReadOnlyDictionary<DateOnly, AgentCost> ByUtcDay() => OfTeam
        ? new Dictionary<DateOnly, AgentCost>()
        : (Before ?? []).Concat(Entries).GroupBy(entry => DateOnly.FromDateTime(entry.StartedUtc.UtcDateTime)).ToDictionary(group => group.Key, group => SpendView.Sum(group).Cost);
}
