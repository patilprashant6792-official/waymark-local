using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Waymark.Core.Agents;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>The days the owner looks at on the Stats page, and the link they came from.</summary>
public sealed class SpendChoice
{
    public SpendRange? Range { get; set; }

    public (string? From, string? To)? Asked { get; set; }
}

/// <summary>The cost of the agents on the Stats page. A link from the wall names the days; then the page goes straight to this part.</summary>
public partial class SpendStats : LiveComponentBase
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    private SpendRange _range = new(SpendPeriod.ThisMonth, default, default);
    private IReadOnlyList<AgentCostEntry>? _entries;
    private Dictionary<string, ModelPriceList> _prices = [];
    private (string? From, string? To)? _asked;
    private string? _error;
    private bool _due;
    private bool _reveal;
    private int _load;

    /// <summary>The first day, as the address names it (2027-01-31); null for this month.</summary>
    [Parameter]
    public string? From { get; set; }

    /// <summary>The last day, likewise.</summary>
    [Parameter]
    public string? To { get; set; }

    /// <summary>What the owner chose here, kept by the page: it takes this part away for a moment whenever its own period changes.</summary>
    [Parameter, EditorRequired]
    public SpendChoice Choice { get; set; } = default!;

    [Inject]
    private AgentSpending Spending { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ILogger<SpendStats> Logger { get; set; } = default!;

    protected override void OnInitialized()
    {
        RefreshOn<AgentTaskChanged>(change => change.Status == AgentTaskStatus.Queued ? Task.CompletedTask : SoonAsync());
        RefreshOn<ModelPricesChanged>(SoonAsync);
        RefreshOn<AgentsChanged>(SoonAsync);
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_asked == (From, To))
        {
            return;
        }

        _asked = (From, To);
        if (Choice.Range is { } chosen && Choice.Asked == _asked)
        {
            _range = chosen;
            await LoadAsync();
            return;
        }

        var today = Spending.Today;
        var days = (SpendRangePicker.Day(From), SpendRangePicker.Day(To));
        _reveal = days is not (null, null);
        _range = days is ({ } from, { } to) ? SpendRange.Between(from, to, today)
            : days is ({ } start, null) ? SpendRange.Between(start, today, today) : SpendRange.Of(SpendPeriod.ThisMonth, today);
        // The days of a month or a week that ends today are named like that again, so the period goes on with the day.
        _range = new[] { SpendPeriod.ThisMonth, SpendPeriod.LastSevenDays, SpendPeriod.LastThirtyDays, SpendPeriod.LastMonth }
            .Select(period => SpendRange.Of(period, today)).FirstOrDefault(known => known.From == _range.From && known.To == _range.To) ?? _range;
        (Choice.Asked, Choice.Range) = (_asked, _range);
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_reveal || _entries is null)
        {
            return;
        }

        _reveal = false;
        try
        {
            await Js.InvokeVoidAsync("waymark.reveal", Cancel, SpendView.StatsAnchor);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The cost of the agents could not be scrolled to");
        }
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>The models whose price only the owner can say: those without one, and those the owner gave one.</summary>
    private IReadOnlyList<AgentModelKey> Unlisted(IReadOnlyList<AgentCostEntry> entries) =>
        [.. entries.Select(entry => new AgentModelKey(entry.Provider, entry.Model)).Distinct()
            .Where(key => _prices.GetValueOrDefault(key.Provider) is not { } prices || prices.IsOwn(key.Model) || (prices.ReadUtc is not null && prices.Find(key.Model) is null))];

    private Task RangeAsync(SpendRange range)
    {
        _range = range;
        Choice.Range = range;
        _entries = null;
        return LoadAsync();
    }

    private async Task SoonAsync()
    {
        if (_due)
        {
            return;
        }

        _due = true;
        try
        {
            await Task.Delay(Pause, Cancel);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _due = false;
        }

        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var load = ++_load;
        try
        {
            var range = _range.On(Spending.Today);
            var entries = await Spending.ListAsync(range.From, range.To, null, Cancel);
            var prices = new Dictionary<string, ModelPriceList>(StringComparer.OrdinalIgnoreCase);
            foreach (var provider in entries.Select(entry => entry.Provider).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                prices[provider] = await Spending.PricesAsync(provider, Cancel);
            }

            if (load == _load)
            {
                (_range, _entries, _prices, _error) = (range, entries, prices, null);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What the agents cost could not be read for the Stats page");
            _error = "What they cost could not be read. Pick another period, or reload the page, to try again.";
        }
    }
}
