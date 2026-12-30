using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The trail of the Agents page, the newest run on top. Where the owner stood is read once when the page opens and does not move while it is open; work
/// that comes in meanwhile waits behind a button. Work that is under way draws itself (<see cref="AgentTrailLive"/>), so a step of it never draws the whole trail again.
/// </summary>
public partial class AgentTrail : LiveComponentBase
{
    private const int PageSize = 60;
    private const int OpenLimit = 20;
    private const int SearchLimit = 60;
    private const string EndId = "trail-end";
    private const string ListId = "trail-list";
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);
    private static readonly ToolGroup[] LegendOrder = [ToolGroup.Memory, ToolGroup.Code, ToolGroup.Files, ToolGroup.Packages, ToolGroup.Commands, ToolGroup.Agents, ToolGroup.Connectors];

    private readonly Dictionary<long, AgentRunFacts> _facts = [];
    private readonly AgentTrailArrivals _arrivals = new();
    private readonly Dictionary<long, LineItem> _lines = [];
    private readonly Dictionary<string, string> _clients = new(StringComparer.Ordinal);
    private AgentTrailStretch? _stretch;
    private IReadOnlyList<AgentTrailRun> _earlier = [];
    private IReadOnlyList<AgentTrailRun>? _found;
    private IReadOnlyList<AgentTask> _open = [];
    private IReadOnlyList<AgentPoint> _points = [];
    private AgentTrailRun? _extra;
    private AgentChatTurn? _turn;
    private DateTimeOffset? _lastEnd;
    private DotNetObjectReference<AgentTrail>? _self;
    private (long? Run, string Filter)? _at;
    private string? _error;
    private IReadOnlyList<AgentTrailItem> _above = [];
    private long _watched;
    private long _seen;
    private string? _reveal;
    private long? _stay;
    private int _pointCount;
    private int _take = PageSize;
    private int _load;
    private int _search;
    private bool _moreEarlier;
    private bool _moved;
    private bool _mapPlaced;
    private bool _putBack;
    private bool _walking;
    private bool _busy;
    private bool _due;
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

    [Parameter]
    public IReadOnlyList<AgentTask> FailedToday { get; set; } = [];

    /// <summary>The task that is open for reading.</summary>
    [Parameter]
    public long? Run { get; set; }

    /// <summary>Only this agent's runs.</summary>
    [Parameter]
    public long? Who { get; set; }

    /// <summary>Only the runs that failed today, wherever the owner stands.</summary>
    [Parameter]
    public bool Failed { get; set; }

    /// <summary>What the owner searches for; looks through all work that is kept.</summary>
    [Parameter]
    public string Query { get; set; } = string.Empty;

    /// <summary>The owner wants the whole trail again: the page empties its search field.</summary>
    [Parameter]
    public EventCallback OnClear { get; set; }

    [Inject]
    private AgentTrailService Trail { get; set; } = default!;

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private LineService Line { get; set; } = default!;

    [Inject]
    private HomeFactsService Names { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentTrail> Logger { get; set; } = default!;

    private bool Searching => Query.Trim().Length >= AgentChatView.MinQuery;

    private bool Filtering => Searching || Failed || Who is not null;

    /// <summary>Nothing ever ended here.</summary>
    private bool Empty => _stretch is { Runs.Count: 0 } && _lastEnd is null;

    /// <summary>The runs since the owner's place that are on the page, in the order they ended.</summary>
    private IReadOnlyList<AgentTrailRun> Fresh => [.. (_stretch?.Runs ?? []).Where(run => _arrivals.Shows(run.Task.Id))];

    /// <summary>How much work came in while the owner reads, and waits for their click.</summary>
    private int New => _arrivals.Waiting(_stretch?.Runs ?? [], _open);

    private bool AtEnd => _stretch is not null && Fresh.Count <= _take;

    private bool CanPutBack => _stretch is { FromUtc: not null } stretch && (_moved || stretch.Moved);

    private IReadOnlyList<(AgentJob Job, string Agent)> Next => AgentTrailView.NextJobs(Jobs, Rows);

    private IReadOnlyList<AgentTrailRun> All => [.. _earlier, .. _stretch?.Runs ?? []];

    private IReadOnlyList<AgentTrailRun> Shown
    {
        get
        {
            if (Filtering)
            {
                return [.. (_found ?? All).Where(run => Who is not { } agent || run.Task.AgentId == agent)];
            }

            var runs = _earlier.Concat(Fresh.TakeLast(_take));
            // A link to a run from before all this: it stands below the sign, where it belongs.
            return _extra is { } extra && extra.Task.Id == Run ? [.. runs.Append(extra).DistinctBy(run => run.No).OrderBy(run => run.No)] : [.. runs];
        }
    }

    private IEnumerable<(long Agent, string Name, int Runs)> Walkers =>
        All.GroupBy(run => run.Task.AgentId).OrderByDescending(group => group.Count()).ThenBy(group => group.Key).Select(group => (group.Key, group.First().Task.AgentName, group.Count()));

    // Only the colours that are there to see: an agent of a connected app shows none of Waymark's own.
    private IEnumerable<ToolGroup> Families
    {
        get
        {
            var css = All.Select(run => _facts.GetValueOrDefault(run.Task.Id)?.Cairn).OfType<CairnDrawing>().SelectMany(cairn => cairn.Layers).Select(layer => layer.Css).ToHashSet(StringComparer.Ordinal);
            return LegendOrder.Where(group => css.Contains(ToolGroups.Css(group)));
        }
    }

    private string PlaceTitle => _stretch is { FromUtc: null } ? "The last day" : "You were here";

    private string PlaceText
    {
        get
        {
            var skipped = _stretch is { } stretch ? stretch.Count.Runs - stretch.Runs.Count : 0;
            if (_stretch is { FromUtc: null, Runs.Count: > 0 } && skipped == 0)
            {
                return "Everything above ended in it.";
            }

            var where = _stretch is { FromUtc: { } at } ? $"{DisplayFormat.DayAndClock(at)}. " : string.Empty;
            return skipped > 0
                ? $"{where}{AgentWords.Count(skipped, "run")} since then came before the newest {AgentTrailService.MaxRuns}, which end here."
                : _stretch is { Runs.Count: 0 } ? $"{where}Nothing ended since." : $"{where}Everything above ended since then.";
        }
    }

    protected override void OnInitialized()
    {
        RefreshOn<AgentTaskChanged>(change =>
        {
            // Progress of work that is already on the page is drawn by its own entry.
            if (change.Status == AgentTaskStatus.Running && _open.Any(task => task.Id == change.TaskId && task.Status == AgentTaskStatus.Running))
            {
                _unchanged = true;
                return Task.CompletedTask;
            }

            return SoonAsync();
        });
        RefreshOn<AgentPointsChanged>(LoadPointsAsync);
        RefreshOn<AgentsChanged>(SoonAsync);
    }

    protected override async Task OnParametersSetAsync()
    {
        _unchanged = false;
        if (_stretch is null && _load == 0)
        {
            await LoadAsync();
        }

        var filter = Searching ? $"q:{Query.Trim()}" : Failed ? "failed:" + string.Join(',', FailedToday.Select(task => task.Id)) : string.Empty;
        var before = _at;
        if (before is { } at && at.Run == Run && at.Filter == filter)
        {
            return;
        }

        _at = (Run, filter);
        if (before?.Filter != filter)
        {
            await FindAsync();
        }

        if (before?.Run != Run)
        {
            await ReadAsync();
        }
    }

    protected override bool ShouldRender()
    {
        var draw = !_unchanged;
        _unchanged = false;
        return draw;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try
        {
            if (!_mapPlaced && _stretch is not null)
            {
                _mapPlaced = true;
                await Js.InvokeVoidAsync("wmTrail.toNow", Cancel);
            }

            if (_reveal is { } part)
            {
                _reveal = null;
                await Js.InvokeVoidAsync("waymark.reveal", Cancel, part);
            }

            // Down to the sign means every run above it is seen. After that only what came in since is new, and the oldest of it is watched for.
            var last = !Filtering && AtEnd && !_putBack && _stretch is { } stretch ? _arrivals.CompleteTo(stretch.Runs) : 0;
            last = last > _seen ? last : 0;
            if (last != _watched)
            {
                _watched = last;
                _self ??= DotNetObjectReference.Create(this);
                var unseen = _seen == 0 ? null : _above.LastOrDefault(item => item.Runs.Any(run => run.No > _seen));
                await Js.InvokeVoidAsync("wmTrail.watchEnd", Cancel, last == 0 ? null : unseen is null ? EndId : AgentSections.RunId(unseen.Run.Task.Id), _self, last);
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The trail could not be scrolled or watched");
        }
    }

    /// <summary>From the browser: the sign has been on screen, with everything up to this run above it.</summary>
    [JSInvokable]
    public async Task EndSeenAsync(long no)
    {
        if (_putBack)
        {
            return;
        }

        try
        {
            _seen = Math.Max(_seen, no);
            _moved |= await Trail.MoveForwardAsync(no, Cancel);
            StateHasChanged();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The place on the trail could not be saved");
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _self?.Dispose();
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

    private void HideEarlier()
    {
        _earlier = [];
        _moreEarlier = true;
    }

    // The sign stands between them, so quiet checks on both sides of it fold on their own side.
    private (IReadOnlyList<AgentTrailItem> Above, IReadOnlyList<AgentTrailItem> Below) Sort(IReadOnlyList<AgentTrailRun> shown)
    {
        var first = _stretch is { Runs: [var oldest, ..] } ? oldest.No : (_stretch?.From ?? 0) + 1;
        _above = AgentTrailView.Items([.. shown.Where(run => run.No >= first)], Run, true);
        return (_above, AgentTrailView.Items([.. shown.Where(run => run.No < first)], Run, true));
    }

    private IReadOnlyList<AgentTrailStop> Stops(IReadOnlyList<AgentTrailRun> shown, DateTimeOffset now)
    {
        (long, DateTimeOffset)? from = _stretch is { FromUtc: { } at } stretch ? (stretch.From, at) : null;
        return AgentTrailView.Map(All, _facts, from, [.. _open.Where(task => task.Status == AgentTaskStatus.Running)], Next, Filtering ? shown.Select(run => run.Task.Id).ToHashSet() : null, now);
    }

    private string Headline(int shown) => Filtering
        ? AgentTrailView.FilteredHeadline(shown, Who is { } agent ? AgentOf(agent)?.Name ?? "That agent" : null, Failed, Searching ? Query : null)
        : AgentTrailView.Headline(_stretch!.Count, _stretch.FromUtc is null, _lastEnd);

    private AgentDefinition? AgentOf(long id) => Rows.FirstOrDefault(row => row.Agent.Id == id)?.Agent;

    private string? AppOf(long id) => AgentOf(id)?.ConnectorId is { } connector ? Apps.GetValueOrDefault(connector) : null;

    private string? HeldOf(AgentTask task) => Rows.FirstOrDefault(row => row.Agent.Id == task.AgentId) is { } row ? row.Waiting ?? (row.Agent.Settings.Enabled ? null : "The agent is switched off.") : null;

    private int LeftBy(long taskId) => _points.Count(point => point.TaskId == taskId);

    private void Toggle(long taskId)
    {
        var close = Run == taskId;
        _stay = close ? null : taskId;
        Navigation.NavigateTo(AgentSections.TrailHref(close ? null : taskId, Who, Failed));
    }

    private async Task ClearAsync()
    {
        await OnClear.InvokeAsync();
        Navigation.NavigateTo(AgentSections.Trail);
    }

    private Task AgainAsync(long taskId) =>
        ActAsync(async () =>
        {
            if (await Admin.GetTaskAsync(taskId, Cancel) is { } task)
            {
                await GiveWorkDialog.OpenAsync(Dialogs, Admin, Snackbar, Navigation, Cancel, task.AgentId, task.Workspace, task.Prompt);
            }
        });

    // The new work comes in on top, and the page goes there.
    private void TakeIn()
    {
        _arrivals.TakeIn(_stretch?.Runs ?? [], _open);
        _reveal = ListId;
    }

    private Task PutBackAsync() =>
        ActAsync(async () =>
        {
            if (await Trail.PutBackAsync(Cancel))
            {
                // Until the page is opened again: the sign is still on screen and would move it at once.
                _putBack = true;
                _moved = false;
            }
        });

    private async Task ActAsync(Func<Task> work)
    {
        _busy = true;
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An action on the trail failed");
            Snackbar.Add("That did not work. The Live page has the details.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private static string FamilyWord(ToolGroup group) => group switch
    {
        ToolGroup.Agents => "handed on",
        ToolGroup.Connectors => "its app",
        _ => ToolGroups.Title(group).ToLowerInvariant(),
    };
}
