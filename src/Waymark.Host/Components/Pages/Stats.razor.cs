using System.Globalization;
using Microsoft.AspNetCore.Components;
using Waymark.Core.Events;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// The figures behind Home, for today, the last 7 days or the last 30 days: the secrets Waymark hid first, then what the agents cost, which has days of its
/// own (<see cref="SpendStats"/>), then the use. Plain figures and tables. Reloads when a call is recorded, at most every few seconds.
/// </summary>
public partial class Stats : LiveComponentBase
{
    /// <summary>Ledger rows shown before the owner asks for all of them.</summary>
    private const int LedgerPreview = 10;
    private static readonly TimeSpan ReloadAtMostEvery = TimeSpan.FromSeconds(5);

    private static readonly IReadOnlyList<WmOption<StatsPeriod>> PeriodOptions =
    [
        new(StatsPeriod.Today, "Today"),
        new(StatsPeriod.Week, "7 days"),
        new(StatsPeriod.Month, "30 days"),
    ];

    private StatsPeriod _period = StatsPeriod.Today;
    private StatsSnapshot? _stats;
    private string? _error;
    private DateTimeOffset _loadedAt;
    private int _loading;
    private int _again;
    private bool _allLedger;
    private readonly SpendChoice _cost = new();

    /// <summary>The days the cost is shown for, when a link names them.</summary>
    [SupplyParameterFromQuery(Name = "from")]
    public string? From { get; set; }

    [SupplyParameterFromQuery(Name = "to")]
    public string? To { get; set; }
    [Inject]
    private StatsService Service { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<Stats> Logger { get; set; } = default!;

    private string PeriodName => _period switch
    {
        StatsPeriod.Week => "the last 7 days",
        StatsPeriod.Month => "the last 30 days",
        _ => "today",
    };

    private string HeroLine
    {
        get
        {
            if (_stats is not { } stats || stats.SecretsHidden == 0)
            {
                return $"No result carried a secret {PeriodName}. Every result is checked against the detection rules, the secret values found on this computer and your vault before it leaves.";
            }

            var workspaces = stats.Workspaces.Count(w => w.Hidden > 0);
            var where = workspaces > 0 ? $" from {workspaces} {Plural(workspaces, "workspace", "workspaces")}" : "";
            return $"Caught in {DisplayFormat.Count(stats.Reach.Calls)} {Plural(stats.Reach.Calls, "result", "results")}{where} {PeriodName}, each replaced with a marker before it left this computer.";
        }
    }

    // "1 in 53": how often a result had a secret, among every call of the period. Old ledger rows count as reach but not as calls,
    // so the ratio is shown only when it is at least 1 in 2.
    private string ReachShare => _stats is { Reach.Calls: > 0, Usage.Calls: > 0 } stats && stats.Usage.Calls >= 2L * stats.Reach.Calls
        ? $"1 in {DisplayFormat.Count((long)Math.Round((double)stats.Usage.Calls / stats.Reach.Calls))}"
        : "";

    private IReadOnlyList<LedgerRow> VisibleLedger => _stats is not { } stats
        ? []
        : _allLedger ? stats.Ledger : stats.Ledger.Take(LedgerPreview).ToList();

    private long TokensPerCall => _stats is { Usage.Calls: > 0 } stats ? stats.Usage.Tokens / stats.Usage.Calls : 0;

    // Calls a rule refused, across the workspaces listed (calls that named no workspace are not counted here).
    private long Refused => _stats?.Workspaces.Sum(w => (long)w.Refused) ?? 0;

    private string BusiestTitle => _period == StatsPeriod.Today ? "Busiest hour" : "Busiest day";

    // The hour or day that sent the most tokens; none when nothing was sent.
    private UsageBar? Busiest => _stats?.Bars.Where(bar => bar.Usage.Tokens > 0).MaxBy(bar => bar.Usage.Tokens);

    protected override async Task OnInitializedAsync()
    {
        RefreshOn<ToolCallRecorded>(OnCallRecordedAsync);
        await LoadAsync();
    }

    private string BusiestText(UsageBar bar) => _period == StatsPeriod.Today ? $"{bar.Label}:00" : bar.Label;

    private string WhenText(DateTimeOffset atUtc) =>
        _period == StatsPeriod.Today ? DisplayFormat.Clock(atUtc) : DisplayFormat.DayAndClock(atUtc);

    // A tool's share of every token sent in the period; ByTool holds only the top tools, so the shares need not add up to 100%.
    private string Share(long tokens)
    {
        if (_stats is not { Usage.Tokens: > 0 } stats || tokens <= 0)
        {
            return "-";
        }

        var percent = 100d * tokens / stats.Usage.Tokens;
        return percent < 1 ? "<1%" : percent.ToString("0", CultureInfo.InvariantCulture) + "%";
    }

    private static string Plural(long count, string one, string many) => count == 1 ? one : many;

    private async Task OnPeriodChangedAsync(StatsPeriod period)
    {
        _period = period;
        _stats = null;
        _allLedger = false;
        await LoadAsync();
    }

    private void ToggleLedger() => _allLedger = !_allLedger;

    private Task OnCallRecordedAsync(ToolCallRecorded recorded) =>
        Time.GetUtcNow() - _loadedAt < ReloadAtMostEvery ? Task.CompletedTask : LoadAsync();

    private async Task LoadAsync()
    {
        if (Interlocked.Exchange(ref _loading, 1) == 1)
        {
            Volatile.Write(ref _again, 1);
            return;
        }

        try
        {
            do
            {
                Volatile.Write(ref _again, 0);
                var period = _period;
                var stats = await Service.LoadAsync(period, Cancel);
                if (period == _period)
                {
                    _stats = stats;
                    _error = null;
                    _loadedAt = Time.GetUtcNow();
                }
            }
            while (Volatile.Read(ref _again) == 1);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The Stats page could not load its figures");
            _error = "The figures could not be loaded. Pick another period, or reload the page, to try again.";
        }
        finally
        {
            Volatile.Write(ref _loading, 0);
        }
    }
}
