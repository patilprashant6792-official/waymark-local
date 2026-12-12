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
/// The Agents page: every agent with its state, jobs and today's tokens, a panel to queue work for one, the calls waiting for the owner's approval,
/// every job with its next run, and the queue with the latest runs and who asked for each. It follows the queue live through the agent events.
/// </summary>
public partial class Agents : LiveComponentBase
{
    private const int TaskLimit = 50;
    private const int ShortChars = 90;
    private const string AllTasks = "all";
    private const string ActiveTasks = "active";
    private const string FailedTasks = "failed";
    private const string AnyWorkspace = "";

    private IReadOnlyList<AgentOverviewRow> _rows = [];
    private IReadOnlyList<AgentTask> _tasks = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private bool _hasKey = true;
    private string _filter = AllTasks;
    private AgentDefinition? _runFor;
    private string _runPrompt = string.Empty;
    private string _runWorkspace = AnyWorkspace;
    private bool _busy;
    private string? _error;
    private IReadOnlyList<AgentJob> _jobs = [];
    private BuiltInTeamView? _team;

    private IReadOnlyList<AgentJob> JobsOf(long agentId) => [.. _jobs.Where(job => job.AgentId == agentId)];

    private string AgentName(long agentId) => _rows.FirstOrDefault(row => row.Agent.Id == agentId)?.Agent.Name ?? "?";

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
    private NavigationManager Nav { get; set; } = default!;

    private static IReadOnlyList<WmOption<string>> FilterOptions { get; } =
    [
        new(AllTasks, "All"),
        new(ActiveTasks, "Queued and running"),
        new(FailedTasks, "Failed"),
    ];

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        RefreshOn<AgentsChanged>(LoadAsync);
        RefreshOn<AgentTaskChanged>(LoadAsync);
        RefreshOn<AgentProviderChanged>(LoadAsync);
        RefreshOn<AgentApprovalsChanged>(() =>
        {
            _approvals = Admin.PendingApprovals;
            return Task.CompletedTask;
        });
    }

    private async Task LoadAsync()
    {
        try
        {
            _rows = await Admin.OverviewAsync(Cancel);
            _jobs = await Admin.ListJobsAsync(null, Cancel);
            _tasks = await LoadTasksAsync();
            _approvals = Admin.PendingApprovals;
            _team = await Team.GetAsync(Cancel);
            _hasKey = (await Admin.ProvidersAsync(Cancel)).Any(view => view.Key.Saved);
            if (_runFor is { } open)
            {
                _runFor = _rows.FirstOrDefault(row => row.Agent.Id == open.Id)?.Agent;
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The agents could not be loaded");
            _error = "The agents could not be loaded.";
        }
    }

    private async Task<IReadOnlyList<AgentTask>> LoadTasksAsync()
    {
        if (_filter != ActiveTasks)
        {
            return await Admin.ListTasksAsync(new AgentTaskQuery(Status: _filter == FailedTasks ? AgentTaskStatus.Failed : null, Limit: TaskLimit), Cancel);
        }

        var running = await Admin.ListTasksAsync(new AgentTaskQuery(Status: AgentTaskStatus.Running, Limit: TaskLimit), Cancel);
        var queued = await Admin.ListTasksAsync(new AgentTaskQuery(Status: AgentTaskStatus.Queued, Limit: TaskLimit), Cancel);
        return [.. running.Concat(queued).OrderByDescending(task => task.Id)];
    }

    private async Task SetFilterAsync(string filter)
    {
        _filter = filter;
        await LoadAsync();
    }

    private IReadOnlyList<WmOption<string>> RunWorkspaceOptions(AgentDefinition agent) =>
    [
        new(AnyWorkspace, agent.Settings.Workspaces.Count == 0 ? "Any (the agent picks)" : "Any of its workspaces"),
        .. agent.Settings.Workspaces.Select(name => new WmOption<string>(name, name)),
    ];

    private void OpenRun(AgentDefinition agent)
    {
        _runFor = agent;
        // A one-off run often repeats the agent's regular work: start from its first job's task.
        _runPrompt = JobsOf(agent.Id).FirstOrDefault()?.Settings.Prompt ?? string.Empty;
        _runWorkspace = agent.Settings.Workspaces.Count == 1 ? agent.Settings.Workspaces[0] : AnyWorkspace;
        _error = null;
    }

    private void CloseRun()
    {
        _runFor = null;
        _runPrompt = string.Empty;
    }

    private async Task QueueAsync()
    {
        if (_runFor is not { } agent)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var outcome = await Admin.RunNowAsync(agent.Id, _runPrompt, _runWorkspace == AnyWorkspace ? null : _runWorkspace, Cancel);
            if (outcome.Accepted || outcome.Result == EnqueueResult.Duplicate)
            {
                Snackbar.Add(outcome.Message, outcome.Accepted ? Severity.Success : Severity.Info);
                CloseRun();
            }
            else
            {
                _error = outcome.Message;
            }
        });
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
                if (_runFor?.Id == agent.Id)
                {
                    CloseRun();
                }
            }
        });
    }

    private Task CancelTaskAsync(AgentTask task) =>
        RunAsync(async () =>
        {
            var cancelled = await Admin.CancelTaskAsync(task.Id, Cancel);
            Snackbar.Add(cancelled ? $"Task #{task.Id} is cancelled." : $"Task #{task.Id} had already ended.", cancelled ? Severity.Success : Severity.Info);
        });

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
            Nav.NavigateTo($"agents/{copy.Id}");
        }
    }

    private Task DecideAsync(PendingAgentApproval pending, bool approve) =>
        RunAsync(async () =>
        {
            if (!await Admin.DecideAsync(pending.Id, approve, Cancel))
            {
                Snackbar.Add("That call no longer waits: it was decided, timed out, or its task ended.", Severity.Info);
            }

            _approvals = Admin.PendingApprovals;
        });

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= ShortChars ? line : line[..ShortChars] + "…";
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
