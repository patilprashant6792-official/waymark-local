using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Agents.BuiltIn;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// Base camp, the page of the agents, with three sides. The wall: what they ask the owner and report (<see cref="AgentWall"/>). The team: who they
/// are and what each is doing (<see cref="AgentTeam"/>). The trail: what every agent did since the owner was here (<see cref="AgentTrail"/>). The address
/// says which side, which run is open and what is filtered, so links and the back button work. Work is given here, on an agent's own page, or by a link
/// with ?give=&lt;agent id&gt;. Calls that wait for the owner are decided in the bell; this page only says that one waits.
/// </summary>
public partial class Agents : LiveComponentBase
{
    private const int MaxQuery = 100;
    private const string SearchId = "agents-search";
    private const int HitLimit = 20;
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(250);

    private IReadOnlyList<WmOption<AgentsSide>> ViewOptions =>
    [
        Side != AgentsSide.Wall && _newOnWall > 0
            ? new(AgentsSide.Wall, "Wall", CssClass: "has-news", Title: $"What your agents ask and report: {_newOnWall} new")
            : new(AgentsSide.Wall, "Wall", Title: "What your agents ask and report"),
        new(AgentsSide.Team, "Team", Title: "Who they are"),
        new(AgentsSide.Trail, "Trail", Title: "Everything they did, run by run"),
    ];

    private readonly Dictionary<long, CairnDrawing?> _drawn = [];
    private IReadOnlyList<AgentOverviewRow> _rows = [];
    private IReadOnlyList<AgentTask> _failed = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private IReadOnlyList<AgentJob> _jobs = [];
    private IReadOnlyDictionary<long, AgentNow> _now = new Dictionary<long, AgentNow>();
    private IReadOnlyDictionary<long, IReadOnlyList<CairnDrawing?>> _cairns = new Dictionary<long, IReadOnlyList<CairnDrawing?>>();
    private IReadOnlyDictionary<long, string> _apps = new Dictionary<long, string>();
    private IReadOnlyDictionary<long, string> _slugs = new Dictionary<long, string>();
    private IReadOnlyList<string> _waymarkWorkspaces = [];
    private IReadOnlyList<AgentWorkHit>? _hits;
    private string _query = string.Empty;
    // What the trail shows: the query once the owner stopped typing.
    private string _searched = string.Empty;
    private int _search;
    private int _load;
    private long _spentByDeleted;
    private bool _hasKey = true;
    private bool _busy;
    private bool _loaded;
    private bool _due;
    private bool _unchanged;
    private bool? _shownTeam;
    private string? _error;
    private BuiltInTeamView? _team;
    private (long Agent, string? Workspace)? _give;
    private IReadOnlyDictionary<long, int> _waiting = new Dictionary<long, int>();
    private IReadOnlyDictionary<long, WallPost> _lastPosts = new Dictionary<long, WallPost>();
    private int _newOnWall;
    private AgentModelChoices _models = new(string.Empty, [], null);
    private (long Spent, long Limit) _shared;
    private readonly Dictionary<string, string> _makers = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<long, SpendOfAgent> _spend = new Dictionary<long, SpendOfAgent>();

    /// <summary>"trail" or "team"; the wall for anything else (<see cref="AgentSections.SideOf"/>).</summary>
    [SupplyParameterFromQuery(Name = "view")]
    public string? View { get; set; }

    /// <summary>The run that is open on the trail.</summary>
    [SupplyParameterFromQuery(Name = "run")]
    public long? Run { get; set; }

    /// <summary>The agent whose reports or runs are shown.</summary>
    [SupplyParameterFromQuery(Name = "who")]
    public long? Who { get; set; }

    /// <summary>True for the runs that failed today.</summary>
    [SupplyParameterFromQuery(Name = "failed")]
    public bool? Failed { get; set; }

    /// <summary>Which of the team are shown: needs, working, idle or off; everyone without it.</summary>
    [SupplyParameterFromQuery(Name = "show")]
    public string? Show { get; set; }

    /// <summary>An agent to give work to, from a link (Ctrl K, a workspace): opens the dialog once, then leaves the address.</summary>
    [SupplyParameterFromQuery(Name = "give")]
    public long? Give { get; set; }

    /// <summary>The workspace the dialog starts with, from a workspace's page.</summary>
    [SupplyParameterFromQuery(Name = "workspace")]
    public string? GiveWorkspace { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;
    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<Agents> Logger { get; set; } = default!;

    [Inject]
    private BuiltInTeamService Team { get; set; } = default!;

    [Inject]
    private AgentTrailService TrailWork { get; set; } = default!;

    [Inject]
    private IWallStore Wall { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private AgentModelCatalog Models { get; set; } = default!;

    [Inject]
    private AgentTemporaryBudget Temporary { get; set; } = default!;

    [Inject]
    private AgentSpending Spending { get; set; } = default!;

    [Inject]
    private HomeFactsService Facts { get; set; } = default!;

    private AgentsPulse Pulse => AgentsView.Pulse(_rows, _jobs, _approvals.Count, _spentByDeleted);

    private AgentsSide Side => AgentSections.SideOf(View, Run is not null || Failed is not null || Who is not null);

    private bool OnTeam => Side == AgentsSide.Team;

    private string SearchText => Side switch
    {
        AgentsSide.Wall => "Search the wall",
        AgentsSide.Trail => "Search their work",
        _ => "Search agents and their work",
    };
    private bool Searching => _query.Trim().Length > 0;

    private IReadOnlyList<AgentOverviewRow> Shown => AgentChatView.Matching(_rows, _query);

    /// <summary>Every agent with what the team shows of it.</summary>
    private IReadOnlyList<AgentTeamMember> Members
    {
        get
        {
            var now = Time.GetUtcNow();
            return
            [
                .. _rows.Select(row =>
                {
                    var agent = row.Agent;
                    var app = agent.ConnectorId is { } connector ? _apps.GetValueOrDefault(connector) : null;
                    var slug = agent.ConnectorId is { } id ? _slugs.GetValueOrDefault(id) : null;
                    var model = string.Equals(agent.Settings.Provider, _models.Provider, StringComparison.OrdinalIgnoreCase) ? _models.Find(agent.Settings.Model) : null;
                    return AgentTeamView.Member(
                        row,
                        new AgentTeamFacts(
                            _approvals.Count(pending => pending.Request.AgentId == agent.Id), _waiting.GetValueOrDefault(agent.Id), _now.GetValueOrDefault(agent.Id),
                            _failed.FirstOrDefault(task => task.AgentId == agent.Id), model, app, slug),
                        now);
                }),
            ];
        }
    }

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        await LoadWallAsync();
        RefreshOn<WallChanged>(LoadWallAsync);
        RefreshOn<AgentsChanged>(LoadAsync);
        RefreshOn<ConnectorsChanged>(LoadAsync);
        RefreshOn<AgentTaskChanged>(change =>
        {
            // Every step of a running task says so. Only the cards show what it does now; the trail draws running work by itself, the wall none.
            if (change.Status == AgentTaskStatus.Running && !OnTeam && _rows.Any(row => row.Agent.Id == change.AgentId && row.Summary.Running > 0))
            {
                _unchanged = true;
                return Task.CompletedTask;
            }

            return SoonAsync();
        });
        RefreshOn<AgentProviderChanged>(LoadAsync);
        RefreshOn<ModelPricesChanged>(() => OnTeam ? LoadAsync() : Task.CompletedTask);
        RefreshOn<Waymark.Core.Events.WorkspaceChanged>(LoadAsync);
        RefreshOn<AgentApprovalsChanged>(() =>
        {
            _approvals = Admin.PendingApprovals;
            return Task.CompletedTask;
        });
    }

    protected override async Task OnParametersSetAsync()
    {
        _unchanged = false;
        if (_loaded && OnTeam && _shownTeam != true)
        {
            // The cards show more than the trail needs, so it is read when they come into view.
            await LoadAsync();
            await LoadWallAsync();
        }

        else if (_loaded && OnTeam && Show is not null)
        {
            // The header says that someone works: who it is may have changed since the page was read.
            await LoadAsync();
        }
        _shownTeam = OnTeam;
    }

    protected override bool ShouldRender()
    {
        var draw = !_unchanged;
        _unchanged = false;
        return draw;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_loaded)
        {
            return;
        }

        if (Give is { } wanted)
        {
            // First the address is left behind, so the same link works again later. The dialog waits for that: moving to another address closes
            // every open dialog.
            if (_give is null)
            {
                _give = (wanted, GiveWorkspace);
                Nav.NavigateTo(AgentSections.SideHref(Side), replace: true);
            }
        }
        else if (_give is var (agentId, workspace))
        {
            _give = null;
            await RunAsync(async () => await GiveWorkDialog.OpenAsync(Dialogs, Admin, Snackbar, Nav, Cancel, agentId, workspace));
            await InvokeAsync(StateHasChanged);
        }
    }

    // Steps come several a second while agents work: one load a moment later shows them all.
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
            await Task.Delay(TypingPause, Cancel);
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
            var apps = await Connect.NamesAsync(Cancel);
            var slugs = await Connect.SlugsAsync(Cancel);
            var rows = await Admin.OverviewAsync(Cancel);
            var spentByDeleted = await Admin.SpentByDeletedAsync(Cancel);
            var jobs = await Admin.ListJobsAsync(null, Cancel);
            var now = OnTeam ? (await Admin.ListNowAsync(Cancel)).GroupBy(now => now.AgentId).ToDictionary(group => group.Key, group => group.Last()) : [];
            var cairns = OnTeam ? await CairnsAsync() : _cairns;
            var failed = await Admin.ListFailedTodayAsync(Cancel);
            var team = await Team.GetAsync(Cancel);
            var hasKey = (await Admin.ProvidersAsync(Cancel)).Any(view => view.Key.Saved);
            IReadOnlyList<string> waymarkWorkspaces = [.. (await Admin.WorkspacesAsync(Cancel)).Where(BuiltInAgents.WorksIn).Select(workspace => workspace.Name)];
            if (load != _load)
            {
                return;
            }

            (_apps, _slugs, _rows, _jobs, _now, _cairns, _failed, _team, _hasKey, _waymarkWorkspaces) = (apps, slugs, rows, jobs, now, cairns, failed, team, hasKey, waymarkWorkspaces);
            _spentByDeleted = spentByDeleted;
            _approvals = Admin.PendingApprovals;
            if (OnTeam)
            {
                await LoadTeamAsync();
            }

            _loaded = true;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The agents could not be loaded");
            _error = "The agents could not be loaded.";
            _loaded = true;
        }
    }

    // What only the team shows: the models (from the provider when the list is old), the budget temporary agents share, what each agent cost and who made them.
    private async Task LoadTeamAsync()
    {
        _models = await Models.GetAsync(Admin.Providers.Count > 0 ? Admin.Providers[0].Id : string.Empty, Cancel);
        _shared = await Temporary.TodayAsync(Cancel);
        var today = Spending.Today;
        _spend = (await Spending.ListAsync(SpendView.Since(today), today, null, Cancel)).GroupBy(cost => cost.AgentId)
            .ToDictionary(group => group.Key, group => SpendView.OfAgent([.. group], today, Spending.DayOf));
        foreach (var maker in _rows.Select(row => row.Agent.MadeBy).OfType<string>().Where(maker => AgentRules.NameOf(maker) is null && !_makers.ContainsKey(maker)).Distinct().ToList())
        {
            if (await Facts.ClientNameAsync(maker, Cancel) is var name && name != HomeFactsService.UnknownClient)
            {
                _makers[maker] = name;
            }
        }
    }
    // What the other sides show of the wall: a dot on its tab, and on each card what the agent said last and still asks.
    private async Task LoadWallAsync()
    {
        try
        {
            var now = Time.GetUtcNow();
            _newOnWall = (await Wall.CountsAsync(now, Cancel)).NewEvents;
            if (OnTeam)
            {
                (_waiting, _lastPosts) = (await Wall.WaitingByAgentAsync(now, Cancel), await Wall.LastPostsAsync(Cancel));
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What is on the wall could not be read for the team");
        }
    }

    // The last day of every agent. A run that ended is drawn once.
    private async Task<IReadOnlyDictionary<long, IReadOnlyList<CairnDrawing?>>> CairnsAsync()
    {
        var day = await TrailWork.LastDayAsync(Cancel);
        var runs = day.SelectMany(group => group).Select(run => run.Task.Id).ToList();
        foreach (var (id, facts) in await TrailWork.FactsAsync([.. runs.Where(id => !_drawn.ContainsKey(id))], Cancel))
        {
            _drawn[id] = facts.Cairn;
        }

        return day.ToDictionary(group => group.Key, group => (IReadOnlyList<CairnDrawing?>)[.. group.Select(run => _drawn.GetValueOrDefault(run.Task.Id))]);
    }

    private Task GiveWorkAsync() => RunAsync(async () => await GiveWorkDialog.OpenAsync(Dialogs, Admin, Snackbar, Nav, Cancel));
    private async Task SearchAsync(ChangeEventArgs change)
    {
        _query = change.Value?.ToString() ?? string.Empty;
        var search = ++_search;
        if (_query.Trim().Length < AgentChatView.MinQuery)
        {
            // One letter filters the cards; it would match nearly every task.
            _hits = null;
            _searched = string.Empty;
            return;
        }

        try
        {
            await Task.Delay(TypingPause, Cancel);
            if (search != _search)
            {
                return;
            }

            _searched = _query;
            if (!OnTeam)
            {
                // The wall and the trail look for it themselves.
                _hits = null;
                return;
            }

            var found = await Admin.ListTasksAsync(new AgentTaskQuery(Text: _query, Limit: HitLimit), Cancel);
            if (search == _search)
            {
                _hits = AgentChatView.Hits(found, _query);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The agents' work could not be searched");
            _error = "The search did not work. The Live page has the details.";
        }
    }

    private async Task ClearSearchAsync()
    {
        _search++;
        _query = string.Empty;
        _searched = string.Empty;
        _hits = null;
        try
        {
            // The button leaves the page with the empty result; the owner goes on where they searched.
            await Js.InvokeVoidAsync("waymark.focusById", Cancel, SearchId);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The search field could not be focused");
        }
    }

    private Task SetEnabledAsync(AgentDefinition agent, bool enabled) =>
        RunAsync(async () =>
        {
            if (!await Admin.SetEnabledAsync(agent.Id, enabled, Cancel))
            {
                _error = agent.BuiltIn is { Retired: true } ? $"{agent.Name} was retired by Waymark and stays off. Duplicate it to keep using it." : "That agent no longer exists.";
            }
        });

    private Task ChangeManyAsync((IReadOnlyCollection<long> Ids, AgentManyChange Change) many) =>
        RunAsync(async () =>
        {
            var result = await Admin.ChangeManyAsync(many.Ids, many.Change, Cancel);
            if (result.Errors.Count > 0)
            {
                _error = string.Join(" ", result.Errors);
            }

            if (result.Changed > 0)
            {
                Snackbar.Add($"Changed {AgentWords.Count(result.Changed, "agent")}.", Severity.Success);
            }
        });

    private async Task ShowEveryoneAsync()
    {
        await ClearSearchAsync();
        Nav.NavigateTo(AgentSections.Team, replace: true);
    }

    private async Task DeleteAsync(AgentDefinition agent)
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Delete the agent {agent.Name}?",
            "Its running task is stopped, and the agent is deleted with its jobs, its queued tasks and their transcripts. What it reported and asked stays on the wall, under its name; nobody can answer for it. Notes and flows it wrote stay, and its tool calls stay in the audit trail.",
            "Delete",
            destructive: true);
        if (!confirmed)
        {
            return;
        }

        await RunAsync(async () =>
        {
            if (await Admin.DeleteAsync(agent.Id, Cancel))
            {
                Snackbar.Add($"Deleted {agent.Name}.", Severity.Success);
            }
        });
    }

    private async Task KeepAsync(AgentDefinition agent)
    {
        if (await KeepAgentDialog.ShowAsync(Dialogs, agent) is { } kept)
        {
            Snackbar.Add($"{kept.Name} stays.", Severity.Success);
            await LoadAsync();
        }
    }

    private Task StartTeamAsync() =>
        RunAsync(async () =>
        {
            var started = await Team.StartAsync(Cancel);
            Snackbar.Add(started.Queued > 0 ? $"The team is on: {started.Queued} task{(started.Queued == 1 ? string.Empty : "s")} queued for work already waiting." : "The team is on. They start when there is work for them.", Severity.Success);
        });

    private Task DismissTeamAsync() => RunAsync(() => Team.DismissAsync(Cancel));

    private async Task DuplicateAsync(AgentDefinition agent)
    {
        AgentSaveResult? result = null;
        await RunAsync(async () =>
        {
            result = await Admin.DuplicateAsync(agent.Id, Cancel);
            if (!result.Saved)
            {
                _error = string.Join(" ", result.Errors);
            }
        });

        if (result is { Agent: { } copy })
        {
            Snackbar.Add($"Saved {copy.Name}, switched off: change what you need, then switch it on.", Severity.Success);
            Nav.NavigateTo(AgentSections.Settings.Href(copy.Id));
        }
    }

    private async Task RunAsync(Func<Task> work)
    {
        _busy = true;
        _error = null;
        try
        {
            await work();
            await LoadAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An agent action failed");
            _error = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }
}
