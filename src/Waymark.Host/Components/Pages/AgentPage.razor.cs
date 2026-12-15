using System.Globalization;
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
/// One agent, in tabs: Overview (how it is doing, how it gets and gives work, its latest runs), Instructions (who it is and how it works),
/// Tools (tools, workspaces, approvals, limits), Automation (its chain, the agents it may call, the events it wakes on and its jobs) and Runs.
/// What Waymark keeps for a built-in agent is shown read-only. The editing tabs share one form, saved with Save from any of them.
/// </summary>
public partial class AgentPage : LiveComponentBase
{
    private const string AnyWorkspace = "";
    private const int RunLimit = 50;
    private const int LatestCount = 5;

    private AgentDefinition? _agent;
    private AgentOverviewRow? _row;
    private AgentForm? _form;
    private long? _formFor;
    private IReadOnlyList<AgentDefinition> _all = [];
    private IReadOnlyList<AgentDefinition> _others = [];
    private IReadOnlyList<string> _workspaces = [];
    private IReadOnlyList<Waymark.Core.Workspaces.Workspace> _waymarkWorkspaces = [];
    private IReadOnlyList<AgentJob> _jobs = [];
    private IReadOnlyList<AgentWake> _wakes = [];
    private IReadOnlyList<BuiltInTrigger> _triggers = [];
    private IReadOnlyList<AgentTask> _latest = [];
    private IReadOnlyList<AgentTask> _runs = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private long? _runsBefore;
    private AgentJobForm? _jobForm;
    private IReadOnlyList<string> _jobErrors = [];
    private IReadOnlyList<string> _errors = [];
    private AgentNameStatus _nameStatus = AgentNameStatus.Free;
    private int _nameCheck;
    private long? _prefilledFrom;
    private bool _notFound;
    private bool _busy;

    [Parameter]
    public long Id { get; set; }

    /// <summary>The tab: instructions, tools, automation or runs; the Overview when missing or unknown.</summary>
    [Parameter]
    public string? Section { get; set; }

    /// <summary>A finished task to make a job from ("Make it a job" on a task's page): the Automation tab opens a new job with its task and workspace.</summary>
    [SupplyParameterFromQuery(Name = "fromTask")]
    public long? FromTask { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private BuiltInAgentCatalogProvider Catalog { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentPage> Logger { get; set; } = default!;

    private AgentSection Current => AgentSections.Find(Section);

    /// <summary>The tabs that edit the agent; Save shows on these.</summary>
    private bool IsEditing => Current.Slug is "instructions" or "tools" or "automation";

    private bool IsBuiltIn => _agent?.BuiltIn is not null;

    private IReadOnlyList<PendingAgentApproval> AgentCalls => [.. _approvals.Where(pending => pending.Request.AgentId == Id)];

    private int CallsWaiting => AgentCalls.Count;

    private IReadOnlyList<WmOption<string>> ProviderOptions =>
        [.. Admin.Providers.Select(provider => new WmOption<string>(provider.Id, provider.DisplayName))];

    private static IReadOnlyList<WmOption<AgentApprovalMode>> ApprovalOptions { get; } =
    [
        new(AgentApprovalMode.Auto, "Run at once"),
        new(AgentApprovalMode.Ask, "Ask me first"),
    ];

    /// <summary>
    /// A job may name one of the agent's saved workspaces, or none (the agent uses its own). One of Waymark's agents works in one workspace that
    /// lets it in, so its jobs name one of those and have no "Any".
    /// </summary>
    private IReadOnlyList<WmOption<string>> JobWorkspaceOptions
    {
        get
        {
            if (IsBuiltIn)
            {
                return [.. _waymarkWorkspaces.Select(workspace => new WmOption<string>(workspace.Name, workspace.Name))];
            }

            IEnumerable<string> names = _agent is { Settings.Workspaces.Count: > 0 } agent ? agent.Settings.Workspaces : _workspaces;
            return [new WmOption<string>(AnyWorkspace, "Any (the agent picks)"), .. names.Select(name => new WmOption<string>(name, name))];
        }
    }

    protected override void OnInitialized()
    {
        RefreshOn<AgentsChanged>(() => LoadAsync(keepForm: true));
        RefreshOn<AgentTaskChanged>(async change =>
        {
            if (change.AgentId == Id)
            {
                await LoadAsync(keepForm: true);
            }
        });
        RefreshOn<AgentApprovalsChanged>(() =>
        {
            _approvals = Admin.PendingApprovals;
            return Task.CompletedTask;
        });
    }

    protected override async Task OnParametersSetAsync()
    {
        // Moving between tabs keeps what was typed; another agent starts over.
        await LoadAsync(keepForm: _formFor == Id);
        await PrefillJobAsync();
    }

    private async Task LoadAsync(bool keepForm)
    {
        try
        {
            var rows = await Admin.OverviewAsync(Cancel);
            _all = [.. rows.Select(row => row.Agent)];
            _row = rows.FirstOrDefault(row => row.Agent.Id == Id);
            _agent = _row?.Agent ?? await Admin.GetAsync(Id, Cancel);
            _approvals = Admin.PendingApprovals;
            if (_agent is not { } agent)
            {
                _notFound = true;
                _form = null;
                _formFor = null;
                return;
            }

            _notFound = false;
            _others = [.. _all.Where(other => other.Id != Id && other.BuiltIn is not { Retired: true }).OrderBy(other => other.Name, StringComparer.Ordinal)];
            var open = await Admin.WorkspacesAsync(Cancel);
            _workspaces = [.. open.Select(workspace => workspace.Name)];
            _waymarkWorkspaces = [.. open.Where(BuiltInAgents.WorksIn)];
            _jobs = await Admin.ListJobsAsync(Id, Cancel);
            _triggers = agent.BuiltIn is { Retired: false } info && Catalog.Current.Find(info.Id) is { } manifest ? manifest.Triggers ?? [] : [];
            _wakes = AgentsView.Wakes(agent, _jobs, _triggers, _all);
            _latest = await Admin.ListTasksAsync(new AgentTaskQuery(AgentId: Id, Limit: LatestCount), Cancel);
            if (Current.Slug == AgentSections.Runs.Slug)
            {
                _runs = await Admin.ListTasksAsync(new AgentTaskQuery(AgentId: Id, BeforeId: _runsBefore, Limit: RunLimit), Cancel);
            }

            if (!keepForm || _form is null)
            {
                _form = AgentForm.From(agent.Settings);
                _formFor = Id;
                _nameStatus = AgentNameStatus.Free;

                // An agent deleted since has no chip to untick; drop it here so saving is not blocked by it.
                _form.Delegates.IntersectWith(_others.Select(other => other.Id));
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Agent {AgentId} could not be loaded", Id);
            _errors = ["The agent could not be loaded."];
        }
    }

    /// <summary>"Make it a job": once per task, a new job on the Automation tab with that task's text and workspace.</summary>
    private async Task PrefillJobAsync()
    {
        if (FromTask is not { } taskId || _prefilledFrom == taskId || _agent is null || Current.Slug != AgentSections.Automation.Slug)
        {
            return;
        }

        _prefilledFrom = taskId;
        try
        {
            if (await Admin.GetTaskAsync(taskId, Cancel) is { } task && task.AgentId == Id)
            {
                _jobErrors = [];
                _jobForm = new AgentJobForm
                {
                    Name = _jobs.Count == 0 ? "daily-pass" : string.Empty,
                    Kind = AgentJobForm.CronKind,
                    Cron = "0 9 * * 1-5",
                    TimeZone = AgentJobRules.DefaultTimeZone,
                    Prompt = task.Prompt,
                    Workspace = task.Workspace ?? AnyWorkspace,
                    Enabled = true,
                };
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Task {TaskId} could not be read to make a job", taskId);
        }
    }

    private void ChangeProvider(string provider)
    {
        if (_form is null || _form.Provider == provider)
        {
            return;
        }

        _form.Provider = provider;
        _form.Model = Admin.Providers.FirstOrDefault(p => p.Id == provider)?.DefaultModel ?? string.Empty;
    }

    private async Task NameChangedAsync(string name)
    {
        if (_form is null)
        {
            return;
        }

        _form.Name = name;
        var check = ++_nameCheck;
        try
        {
            var status = await Admin.NameStatusAsync(name, Id, Cancel);
            if (check == _nameCheck)
            {
                _nameStatus = status;
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The agent name could not be checked");
        }
    }

    private static void Toggle<T>(HashSet<T> set, T value)
    {
        if (!set.Remove(value))
        {
            set.Add(value);
        }
    }

    private async Task SaveAsync()
    {
        if (_form is null)
        {
            return;
        }

        var (settings, formErrors) = _form.ToSettings();
        if (settings is null)
        {
            _errors = formErrors;
            return;
        }

        await ActAsync(async () =>
        {
            var result = await Admin.SaveAsync(Id, settings, Cancel);
            if (!result.Saved)
            {
                _errors = result.Errors;
                return;
            }

            Snackbar.Add($"Saved {result.Agent!.Name}.", Severity.Success);
            _form = null;
        });
    }

    private Task SetEnabledAsync(bool enabled) =>
        ActAsync(async () =>
        {
            if (!await Admin.SetEnabledAsync(Id, enabled, Cancel))
            {
                _errors = [_agent?.BuiltIn is { Retired: true } ? "It was retired by Waymark and stays off. Duplicate it to keep using it." : "That agent no longer exists."];
            }
            else if (_form is not null)
            {
                // The switch saves at once; the form follows so a later Save does not undo it.
                _form.Enabled = enabled;
            }
        });

    private Task GiveWorkAsync() =>
        ActAsync(async () => await GiveWorkDialog.OpenAsync(Dialogs, Admin, Snackbar, Navigation, Cancel, Id));

    private async Task DuplicateAsync()
    {
        AgentSaveResult? result = null;
        await ActAsync(async () =>
        {
            result = await Admin.DuplicateAsync(Id, Cancel);
            if (!result.Saved)
            {
                _errors = result.Errors;
            }
        });

        if (result is { Agent: { } copy })
        {
            Snackbar.Add($"Saved {copy.Name}, switched off: change what you need, then switch it on.", Severity.Success);
            Navigation.NavigateTo(AgentSections.Overview.Href(copy.Id));
        }
    }

    private async Task DeleteAsync()
    {
        if (_agent is not { } agent)
        {
            return;
        }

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

        var deleted = false;
        await ActAsync(async () => deleted = await Admin.DeleteAsync(Id, Cancel));
        if (deleted)
        {
            Snackbar.Add($"Deleted {agent.Name}.", Severity.Success);
            Navigation.NavigateTo("agents");
        }
    }

    private async Task CancelTaskAsync(AgentTask task)
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Cancel task #{task.Id}?",
            "Work it handed to other agents is cancelled with it.",
            "Cancel the task",
            destructive: true);
        if (!confirmed)
        {
            return;
        }

        await ActAsync(async () =>
        {
            var outcome = await Admin.CancelTaskAsync(task.Id, Cancel);
            Snackbar.Add(AgentsView.CancelText(task.Id, outcome), outcome.Cancelled ? Severity.Success : Severity.Info);
        });
    }

    private Task DecideAsync((PendingAgentApproval Pending, bool Approve) decision) =>
        ActAsync(async () =>
        {
            if (!await Admin.DecideAsync(decision.Pending.Id, decision.Approve, Cancel))
            {
                Snackbar.Add("That call no longer waits: it was decided, timed out, or its task ended.", Severity.Info);
            }
        });

    private async Task EarlierRunsAsync()
    {
        if (_runs.Count > 0)
        {
            _runsBefore = _runs.Min(task => task.Id);
            await LoadAsync(keepForm: true);
        }
    }

    private async Task NewestRunsAsync()
    {
        _runsBefore = null;
        await LoadAsync(keepForm: true);
    }

    private void NewJob()
    {
        _jobErrors = [];
        _jobForm = new AgentJobForm { Name = _jobs.Count == 0 ? "daily-pass" : string.Empty };
    }

    private void EditJob(AgentJob job)
    {
        _jobErrors = [];
        _jobForm = AgentJobForm.From(job);
    }

    private void CloseJob()
    {
        _jobErrors = [];
        _jobForm = null;
    }

    private async Task SaveJobAsync(bool runOnce)
    {
        if (_jobForm is not { } jobForm)
        {
            return;
        }

        var (settings, formErrors) = jobForm.ToSettings();
        if (settings is null)
        {
            _jobErrors = formErrors;
            return;
        }

        await JobActionAsync(async () =>
        {
            var result = await Admin.SaveJobAsync(Id, jobForm.Id, settings, Cancel);
            if (!result.Saved)
            {
                _jobErrors = result.Errors;
                return;
            }

            var job = result.Job!;
            if (runOnce)
            {
                var outcome = await Admin.RunJobNowAsync(job.Id, Cancel);
                Snackbar.Add(outcome.Accepted ? $"Saved the job {job.Settings.Name} and queued it once now." : $"Saved the job {job.Settings.Name}. {outcome.Message}", outcome.Accepted ? Severity.Success : Severity.Warning);
            }
            else
            {
                Snackbar.Add($"Saved the job {job.Settings.Name}.", Severity.Success);
            }

            _jobForm = null;
            _jobErrors = [];
        });
    }

    private Task SetJobEnabledAsync(AgentJob job, bool enabled) =>
        JobActionAsync(() => Admin.SetJobEnabledAsync(job.Id, enabled, Cancel));

    private Task RunJobNowAsync(AgentJob job) =>
        JobActionAsync(async () =>
        {
            var outcome = await Admin.RunJobNowAsync(job.Id, Cancel);
            Snackbar.Add(outcome.Message, outcome.Accepted ? Severity.Success : Severity.Warning);
        });

    private async Task DeleteJobAsync(AgentJob job)
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Delete the job {job.Settings.Name}?",
            "It stops queuing work. Tasks it already queued stay, with their transcripts.",
            "Delete",
            destructive: true);
        if (confirmed)
        {
            await JobActionAsync(async () =>
            {
                if (await Admin.DeleteJobAsync(job.Id, Cancel) && _jobForm?.Id == job.Id)
                {
                    _jobForm = null;
                }
            });
        }
    }

    private async Task JobActionAsync(Func<Task> work)
    {
        _busy = true;
        try
        {
            await work();
            await LoadAsync(keepForm: true);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A job action failed for agent {AgentId}", Id);
            _jobErrors = ["That did not work. The Live page has the details."];
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ActAsync(Func<Task> work)
    {
        _busy = true;
        _errors = [];
        try
        {
            await work();
            await LoadAsync(keepForm: true);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An action on agent {AgentId} failed", Id);
            _errors = ["That did not work. The Live page has the details."];
        }
        finally
        {
            _busy = false;
        }
    }
}
