using System.Globalization;
using Microsoft.AspNetCore.Components;
using Waymark.Core.Events;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>The figures behind Home, for today, the last 7 days or the last 30 days. Reloads when a call is recorded, at most every few seconds.</summary>
public partial class Stats : LiveComponentBase
{
    private const double ChartWidth = 720;
    private const double ChartHeight = 120;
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

    [Inject]
    private StatsService Service { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<Stats> Logger { get; set; } = default!;

    private double BarStep => _stats is { Bars.Count: > 0 } stats ? ChartWidth / stats.Bars.Count : ChartWidth;

    private long MaxBarTokens => Math.Max(1, _stats?.Bars.Max(bar => bar.Usage.Tokens) ?? 1);

    private long MaxToolTokens => Math.Max(1, _stats?.ByTool.Max(tool => tool.Usage.Tokens) ?? 1);

    private string PeriodText => _period switch
    {
        StatsPeriod.Week => "per day, the last 7 days",
        StatsPeriod.Month => "per day, the last 30 days",
        _ => "per hour, today",
    };

    private string ChartLabel => _stats is { } stats
        ? $"Tokens sent {PeriodText}: {DisplayFormat.Count(stats.Usage.Tokens)} in all, the most in one bar {DisplayFormat.Count(MaxBarTokens)}."
        : "Tokens sent";

    protected override async Task OnInitializedAsync()
    {
        RefreshOn<ToolCallRecorded>(OnCallRecordedAsync);
        await LoadAsync();
    }

    private double BarHeight(long tokens) => tokens <= 0 ? 0 : Math.Max(2, ChartHeight * tokens / MaxBarTokens);

    private static string Num(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    // The first, middle and last bars' labels, under the chart's left edge, middle and right edge.
    private IReadOnlyList<string> AxisLabels => _stats is { Bars.Count: > 0 } stats
        ? [stats.Bars[0].Label, stats.Bars[stats.Bars.Count / 2].Label, stats.Bars[^1].Label]
        : [];
    private async Task OnPeriodChangedAsync(StatsPeriod period)
    {
        _period = period;
        _stats = null;
        await LoadAsync();
    }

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
