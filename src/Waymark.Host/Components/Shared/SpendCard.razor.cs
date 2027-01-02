using Microsoft.AspNetCore.Components;
using Waymark.Core.Agents;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>The cost of the agents beside the wall. It grows while they work: a reply of a model is a cost, and every one is announced.</summary>
public partial class SpendCard : LiveComponentBase
{
    private const int Shown = 5;

    /// <summary>Several agents announce several replies a second: one load a moment later shows all of them.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    private static readonly IReadOnlyList<WmOption<bool>> ByOptions = [new(false, "By agent"), new(true, "By model")];

    private SpendRange _range = new(SpendPeriod.ThisMonth, default, default);
    private IReadOnlyList<SpendRow> _agents = [];
    private IReadOnlyList<SpendRow> _models = [];
    private SpendSum? _sum;
    private string? _error;
    private bool _byModel;
    private bool _due;
    private bool _open = true;
    private int _load;

    [Inject]
    private AgentSpending Spending { get; set; } = default!;

    [Inject]
    private ILogger<SpendCard> Logger { get; set; } = default!;

    protected override async Task OnInitializedAsync()
    {
        _range = SpendRange.Of(SpendPeriod.ThisMonth, Spending.Today);
        RefreshOn<AgentTaskChanged>(change => change.Status == AgentTaskStatus.Queued ? Task.CompletedTask : SoonAsync());
        RefreshOn<ModelPricesChanged>(SoonAsync);
        RefreshOn<AgentsChanged>(SoonAsync);
        await LoadAsync();
    }

    private static string Title(SpendRow row) =>
        $"{row.Name}: {AgentWords.Count(row.Sum.Runs, "run")}{(row.Sum.PerRun is { } each ? $", {MoneyText.Of(each)} a run" : string.Empty)}";

    private Task RangeAsync(SpendRange range)
    {
        _range = range;
        _sum = null;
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
        // Only the newest load may draw: an older answer never replaces a newer one.
        var load = ++_load;
        try
        {
            // A page that stays open over midnight, or into another month, goes on with the days it names.
            var range = _range.On(Spending.Today);
            var entries = await Spending.ListAsync(range.From, range.To, null, Cancel);
            if (load == _load)
            {
                (_range, _sum, _agents, _models, _error) = (range, SpendView.Sum(entries), SpendView.ByAgent(entries), SpendView.ByModel(entries), null);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What the agents cost could not be read for the wall");
            _error = "What they cost could not be read. The Live page has the details.";
        }
    }
}
