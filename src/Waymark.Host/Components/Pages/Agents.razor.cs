using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Agents.BuiltIn;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// The Agents page: how the agents are doing at a glance, the calls waiting for the owner, the Waymark team and the owner's own agents (one line
/// each: what wakes it, what it spent, its state, Run), and the activity with handed-on work nested under the task that handed it on. Work is
/// given through the give-work dialog, also when another page links here with ?give=&lt;agent id&gt;. It follows the queue live.
/// </summary>
public partial class Agents : LiveComponentBase
{
    private const int TaskLimit = 50;
    private const string AllTasks = "all";
    private const string OpenTasks = "open";
    private const string FailedTasks = "failed";
    private const string ScheduledTasks = "schedule";

    private IReadOnlyList<AgentOverviewRow> _rows = [];
    private IReadOnlyList<AgentTask> _tasks = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private IReadOnlyList<AgentJob> _jobs = [];
    private bool _hasKey = true;
    private IReadOnlyList<string> _waymarkWorkspaces = [];
    private string _filter = AllTasks;
    private long? _beforeId;
    private bool _busy;
    private bool _loaded;
    private string? _error;
    private BuiltInTeamView? _team;
    private long? _handledGive;

    /// <summary>An agent to give work to, from a link (Ctrl K, a workspace): opens the dialog once, then leaves the address.</summary>
    [SupplyParameterFromQuery(Name = "give")]
    public long? Give { get; set; }

    /// <summary>The workspace the dialog starts with, from a workspace's page.</summary>
    [SupplyParameterFromQuery(Name = "workspace")]
    public string? GiveWorkspace { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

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
    private BuiltInAgentCatalogProvider Catalog { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    private static IReadOnlyList<WmOption<string>> FilterOptions { get; } =
    [
        new(AllTasks, "All"),
        new(OpenTasks, "Open", Title: "Queued and running"),
        new(FailedTasks, "Failed"),
        new(ScheduledTasks, "Scheduled", Title: "Queued by a job"),
    ];

    private AgentsPulse Pulse => AgentsView.Pulse(_rows, _jobs, _approvals.Count);

    private string EmptyText => _filter switch
    {
        OpenTasks => "Nothing is queued or running.",
        FailedTasks => "No task failed.",
        ScheduledTasks => "No job has queued a task yet.",
        _ => "Tasks you give, jobs queue and agents hand on show here.",
    };

    private int CallsOf(long agentId) => _approvals.Count(pending => pending.Request.AgentId == agentId);

    private IReadOnlyList<AgentWake> WakesOf(AgentDefinition agent)
    {
        var triggers = agent.BuiltIn is { Retired: false } info && Catalog.Current.Find(info.Id) is { } manifest ? manifest.Triggers ?? [] : [];
        return AgentsView.Wakes(agent, _jobs, triggers, [.. _rows.Select(row => row.Agent)]);
    }

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        RefreshOn<AgentsChanged>(LoadAsync);
        RefreshOn<AgentTaskChanged>(LoadAsync);
        RefreshOn<AgentProviderChanged>(LoadAsync);
        RefreshOn<Waymark.Core.Events.WorkspaceChanged>(LoadAsync);
        RefreshOn<AgentApprovalsChanged>(() =>
        {
            _approvals = Admin.PendingApprovals;
            return Task.CompletedTask;
        });
    }

    protected override void OnParametersSet()
    {
        // Leaving ?give= behind lets the same link open the dialog again later.
        if (Give is null)
        {
            _handledGive = null;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // The dialog needs the page to be on screen, so a link's ?give= is answered after the first render that has the agents.
        if (_loaded && Give is { } agentId && _handledGive != agentId)
        {
            _handledGive = agentId;
            var workspace = GiveWorkspace;
            Nav.NavigateTo("agents", replace: true);
            await GiveWorkAsync(agentId, workspace);
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            _rows = await Admin.OverviewAsync(Cancel);
            _jobs = await Admin.ListJobsAsync(null, Cancel);
            _tasks = await Admin.ListTasksAsync(QueryOf(_filter, _beforeId), Cancel);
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

    private static AgentTaskQuery QueryOf(string filter, long? beforeId) => filter switch
    {
        OpenTasks => new AgentTaskQuery(BeforeId: beforeId, Limit: TaskLimit, OpenOnly: true),
        FailedTasks => new AgentTaskQuery(Status: AgentTaskStatus.Failed, BeforeId: beforeId, Limit: TaskLimit),
        ScheduledTasks => new AgentTaskQuery(BeforeId: beforeId, Limit: TaskLimit, Source: AgentTaskSources.Schedule),
        _ => new AgentTaskQuery(BeforeId: beforeId, Limit: TaskLimit),
    };

    private async Task SetFilterAsync(string filter)
    {
        _filter = filter;
        _beforeId = null;
        await LoadAsync();
    }

    private async Task EarlierAsync()
    {
        if (_tasks.Count > 0)
        {
            _beforeId = _tasks.Min(task => task.Id);
            await LoadAsync();
        }
    }

    private async Task NewestAsync()
    {
        _beforeId = null;
        await LoadAsync();
    }

    private Task GiveWorkAsync(long? agentId, string? workspace) =>
        RunAsync(async () => await GiveWorkDialog.OpenAsync(Dialogs, Admin, Snackbar, Nav, Cancel, agentId, workspace));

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
            "Its running task is stopped, and the agent is deleted with its queued tasks and their transcripts. Notes and flows it wrote stay, and its tool calls stay in the audit trail.",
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

    private async Task CancelTaskAsync(AgentTask task)
    {
        var below = _tasks.Count(other => other.ParentTaskId == task.Id && other.IsOpen);
        if (below > 0 && !await ConfirmDialogs.AskAsync(
                Dialogs,
                $"Cancel task #{task.Id}?",
                "The work it handed to other agents is cancelled with it: no one would read their answers.",
                "Cancel the task",
                destructive: true))
        {
            return;
        }

        await RunAsync(async () =>
        {
            var outcome = await Admin.CancelTaskAsync(task.Id, Cancel);
            Snackbar.Add(AgentsView.CancelText(task.Id, outcome), outcome.Cancelled ? Severity.Success : Severity.Info);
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
            Nav.NavigateTo(AgentSections.Overview.Href(copy.Id));
        }
    }

    private Task DecideAsync((PendingAgentApproval Pending, bool Approve) decision) =>
        RunAsync(async () =>
        {
            if (!await Admin.DecideAsync(decision.Pending.Id, decision.Approve, Cancel))
            {
                Snackbar.Add("That call no longer waits: it was decided, timed out, or its task ended.", Severity.Info);
            }

            _approvals = Admin.PendingApprovals;
        });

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
