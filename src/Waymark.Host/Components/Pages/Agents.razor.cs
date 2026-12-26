using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Agents.BuiltIn;
using Waymark.Host.Components.Shared;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// The Agents page: every agent as a card (those Waymark keeps, then the owner's own) and a search over the agents and what they were asked and
/// answered. Work is given on an agent's own page, or through the give-work dialog when another page links here with ?give=&lt;agent id&gt;.
/// It follows the queue live. Calls that wait for the owner are decided in the bell; a card only says that one waits.
/// </summary>
public partial class Agents : LiveComponentBase
{
    private const int MaxQuery = 100;
    private const string SearchId = "agents-search";
    private const int HitLimit = 20;
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(250);

    private IReadOnlyList<AgentOverviewRow> _rows = [];
    private IReadOnlyList<AgentTask> _failed = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private IReadOnlyList<AgentJob> _jobs = [];
    private IReadOnlyDictionary<long, AgentNow> _now = new Dictionary<long, AgentNow>();
    private IReadOnlyDictionary<long, string> _apps = new Dictionary<long, string>();
    private IReadOnlyDictionary<long, string> _slugs = new Dictionary<long, string>();
    private IReadOnlyList<string> _waymarkWorkspaces = [];
    private IReadOnlyList<AgentWorkHit>? _hits;
    private string _query = string.Empty;
    private int _search;
    private bool _showFailed;
    private bool _hasKey = true;
    private bool _busy;
    private bool _loaded;
    private string? _error;
    private BuiltInTeamView? _team;
    private (long Agent, string? Workspace)? _give;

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
    private NavigationManager Nav { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    private AgentsPulse Pulse => AgentsView.Pulse(_rows, _jobs, _approvals.Count);

    private bool Searching => _query.Trim().Length > 0;

    private IReadOnlyList<AgentOverviewRow> Shown => AgentChatView.Matching(_rows, _query);

    private AgentCardLine LineOf(AgentOverviewRow row) =>
        AgentChatView.Card(row, _now.GetValueOrDefault(row.Agent.Id), _approvals.Count(pending => pending.Request.AgentId == row.Agent.Id), Time.GetUtcNow());

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        RefreshOn<AgentsChanged>(LoadAsync);
        RefreshOn<ConnectorsChanged>(LoadAsync);
        RefreshOn<AgentTaskChanged>(LoadAsync);
        RefreshOn<AgentProviderChanged>(LoadAsync);
        RefreshOn<Waymark.Core.Events.WorkspaceChanged>(LoadAsync);
        RefreshOn<AgentApprovalsChanged>(() =>
        {
            _approvals = Admin.PendingApprovals;
            return Task.CompletedTask;
        });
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
                Nav.NavigateTo("agents", replace: true);
            }
        }
        else if (_give is var (agentId, workspace))
        {
            _give = null;
            await RunAsync(async () => await GiveWorkDialog.OpenAsync(Dialogs, Admin, Snackbar, Nav, Cancel, agentId, workspace));
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            _apps = await Connect.NamesAsync(Cancel);
            _slugs = await Connect.SlugsAsync(Cancel);
            _rows = await Admin.OverviewAsync(Cancel);
            _jobs = await Admin.ListJobsAsync(null, Cancel);
            _now = (await Admin.ListNowAsync(Cancel)).GroupBy(now => now.AgentId).ToDictionary(group => group.Key, group => group.Last());
            _failed = await Admin.ListFailedTodayAsync(Cancel);
            _approvals = Admin.PendingApprovals;
            _team = await Team.GetAsync(Cancel);
            _hasKey = (await Admin.ProvidersAsync(Cancel)).Any(view => view.Key.Saved);
            _waymarkWorkspaces = [.. (await Admin.WorkspacesAsync(Cancel)).Where(BuiltInAgents.WorksIn).Select(workspace => workspace.Name)];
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

    private async Task SearchAsync(ChangeEventArgs change)
    {
        _query = change.Value?.ToString() ?? string.Empty;
        _showFailed = false;
        var search = ++_search;
        if (_query.Trim().Length < AgentChatView.MinQuery)
        {
            // One letter filters the cards; it would match nearly every task.
            _hits = null;
            return;
        }

        try
        {
            await Task.Delay(TypingPause, Cancel);
            if (search != _search)
            {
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

    private async Task DeleteAsync(AgentDefinition agent)
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Delete the agent {agent.Name}?",
            "Its running task is stopped, and the agent is deleted with its jobs, its queued tasks and their transcripts. Notes and flows it wrote stay, and its tool calls stay in the audit trail.",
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
