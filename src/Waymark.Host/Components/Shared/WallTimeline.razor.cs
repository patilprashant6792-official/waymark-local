using Microsoft.AspNetCore.Components;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The band on top of the wall: done, now and next. It shows the newest runs however long ago the owner was here, because it answers what the team does and
/// not what is unread. Who works draws itself (<see cref="WallWorking"/>), so a step of it draws neither the band nor the wall again.
/// </summary>
public partial class WallTimeline : LiveComponentBase
{
    /// <summary>More than fit on a wide screen; the rest is a swipe to the left, and all of them are on the trail.</summary>
    private const int MaxRuns = 40;

    /// <summary>How many stand under Now and Next. The band is as high as this many, whatever happens.</summary>
    private const int Shown = 2;
    private const int OpenLimit = 20;
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);

    /// <summary>"in 27 min" stays true.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(20);

    private readonly Dictionary<long, AgentRunFacts> _facts = [];
    private IReadOnlyList<AgentTrailRun> _runs = [];
    private IReadOnlyList<AgentTask> _open = [];
    private AgentTrailCount _today = new(0, 0, 0);
    private string? _error;
    private int _load;
    private bool _due;
    private bool _loaded;
    private bool _unchanged;

    /// <summary>Every agent with its state, from the page.</summary>
    [Parameter, EditorRequired]
    public IReadOnlyList<AgentOverviewRow> Rows { get; set; } = [];

    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    [Parameter]
    public IReadOnlyList<PendingAgentApproval> Approvals { get; set; } = [];

    /// <summary>The ids of the connectors by their number, for the marks of their agents.</summary>
    [Parameter]
    public IReadOnlyDictionary<long, string> Apps { get; set; } = new Dictionary<long, string>();

    /// <summary>The reports on the page, by the task they come from.</summary>
    [Parameter]
    public IReadOnlyDictionary<long, long> Posts { get; set; } = new Dictionary<long, long>();

    [Inject]
    private AgentTrailService Trail { get; set; } = default!;

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<WallTimeline> Logger { get; set; } = default!;

    /// <summary>Who waits for the owner first, then who has been at it longest.</summary>
    private IReadOnlyList<AgentTask> Working => [.. _open.Where(task => task.Status == AgentTaskStatus.Running).OrderByDescending(Waits).ThenBy(task => task.StartedUtc).ThenBy(task => task.Id)];

    protected override async Task OnInitializedAsync()
    {
        RefreshOn<AgentTaskChanged>(change =>
        {
            // Progress of work that is on the band already is drawn by its own row.
            if (change.Status == AgentTaskStatus.Running && _open.Any(task => task.Id == change.TaskId && task.Status == AgentTaskStatus.Running))
            {
                _unchanged = true;
                return Task.CompletedTask;
            }

            return SoonAsync();
        });
        _ = CountDownAsync();
        await LoadAsync();
    }

    protected override void OnParametersSet() => _unchanged = false;

    protected override bool ShouldRender()
    {
        var draw = !_unchanged;
        _unchanged = false;
        return draw;
    }

    // Work often ends and starts together: one load a moment later shows all of it.
    private async Task SoonAsync()
    {
        if (_due)
        {
            _unchanged = true;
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

        _unchanged = false;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        // Events can overlap: only the newest load may draw, so an older answer never replaces a newer one.
        var load = ++_load;
        try
        {
            var runs = await Trail.EarlierAsync(long.MaxValue, MaxRuns, Cancel);
            var open = await Admin.ListTasksAsync(new AgentTaskQuery(OpenOnly: true, Limit: OpenLimit), Cancel);
            var today = await Trail.CountTodayAsync(Cancel);
            // A run that ended does not change, so each is read once.
            foreach (var (id, facts) in await Trail.FactsAsync([.. runs.Select(run => run.Task.Id).Where(id => !_facts.ContainsKey(id))], Cancel))
            {
                _facts[id] = facts;
            }

            if (load != _load)
            {
                return;
            }

            (_runs, _open, _today, _error, _loaded) = (runs, open, today, null, true);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What the agents do could not be loaded for the wall");
            _error = "What your agents do could not be loaded. The Live page has the details.";
        }
    }

    private async Task CountDownAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(Tick, Time);
            while (await timer.WaitForNextTickAsync(Cancel))
            {
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The page was closed.
        }
    }

    private bool Waits(AgentTask task) => Approvals.Any(pending => pending.Request.TaskId == task.Id);

    private string? HeldOf(AgentTask task) => Rows.FirstOrDefault(row => row.Agent.Id == task.AgentId) is { } row ? row.Waiting ?? (row.Agent.Settings.Enabled ? null : "The agent is switched off.") : null;

    private string? AppOf(long agent) => Rows.FirstOrDefault(row => row.Agent.Id == agent)?.Agent.ConnectorId is { } connector ? Apps.GetValueOrDefault(connector) : null;
}
