using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// Creates or changes one agent: name, model, instructions, tools (a preset or a pick), workspaces, approvals, limits, the agents it may call, and
/// (once saved) its jobs. The form keeps what the owner typed; <see cref="AgentAdminService.SaveAsync"/> and <see cref="AgentAdminService.SaveJobAsync"/>
/// check every rule and list every problem at once.
/// </summary>
public partial class AgentEdit : LiveComponentBase
{
    private const string CustomPreset = "custom";
    private const string AnyWorkspace = "";

    /// <summary>A starting point for the first use case: a background curator of flows and notes.</summary>
    public const string MemoryExample =
        "You keep Waymark's memory of the code accurate and fine-grained: its flows (feature maps) and notes.\n\n" +
        "Each task:\n" +
        "1. Read the workspace guide, then memory_recall(action='repairs') and fix what it lists first.\n" +
        "2. Find what changed with code_changes_since, for the period the task names (otherwise the last 24 hours).\n" +
        "3. For each changed area, find its flows with memory_recall(action='list', query=<method or feature>). Read only the steps that changed with code_method, and update a flow (memory_save with expectedVersion) when its path changed.\n" +
        "4. A feature you traced that has no flow yet: save it as a new flow named after its trigger, in kebab-case.\n" +
        "5. Add a note only for what the code does not say (why, gotcha, decision). Search first, and edit a matching note instead of adding a duplicate.\n" +
        "6. Never guess: every step you save must exist in the code now.\n\n" +
        "End with the flows and notes you saved (names and ids) and what you left for the next run.";

    private const int PreviewRuns = 3;

    private AgentForm? _form;
    private string _originalName = string.Empty;
    private IReadOnlyList<string> _workspaces = [];
    private IReadOnlyList<string> _agentWorkspaces = [];
    private IReadOnlyList<AgentDefinition> _otherAgents = [];
    private IReadOnlyList<AgentJob> _jobs = [];
    private AgentJobForm? _jobForm;
    private IReadOnlyList<string> _jobErrors = [];
    private IReadOnlyList<string> _errors = [];
    private bool _notFound;
    private bool _busy;
    private BuiltInAgentInfo? _builtIn;

    /// <summary>A built-in agent: what its manifest owns is shown but not editable.</summary>
    private bool IsBuiltIn => _builtIn is not null;

    [Parameter]
    public long? Id { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private ILogger<AgentEdit> Logger { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    private IReadOnlyList<WmOption<string>> ProviderOptions =>
        [.. Admin.Providers.Select(provider => new WmOption<string>(provider.Id, provider.DisplayName))];

    private IReadOnlyList<string> Models => _form is null ? [] : Admin.ModelsFor(_form.Provider);

    private static IReadOnlyList<WmOption<string>> PresetOptions { get; } =
    [
        .. AgentToolProfiles.All.Select(profile => new WmOption<string>(profile.Id, profile.Title, Title: profile.Description)),
        new(CustomPreset, "Custom", Title: "Pick the tools one by one"),
    ];

    private string Preset => _form is null ? CustomPreset : AgentToolProfiles.Match(_form.Tools, Admin.Tools) ?? CustomPreset;

    private string PresetDescription =>
        AgentToolProfiles.All.FirstOrDefault(profile => profile.Id == Preset)?.Description ?? "Your own pick of tools.";

    private IReadOnlyList<(ToolGroup Group, IReadOnlyList<ToolDescriptor> Tools)> Families => AgentsView.Families(Admin.Tools);

    private static IReadOnlyList<WmOption<AgentApprovalMode>> ApprovalOptions { get; } =
    [
        new(AgentApprovalMode.Auto, "Run at once"),
        new(AgentApprovalMode.Ask, "Ask me first"),
    ];

    /// <summary>A job may name one of the agent's saved workspaces, or none (the agent uses its own).</summary>
    private IReadOnlyList<WmOption<string>> JobWorkspaceOptions
    {
        get
        {
            IEnumerable<string> names = _agentWorkspaces.Count > 0 ? _agentWorkspaces : _workspaces;
            return [new WmOption<string>(AnyWorkspace, "Any (the agent picks)"), .. names.Select(name => new WmOption<string>(name, name))];
        }
    }

    private static IReadOnlyList<WmOption<string>> JobKindOptions { get; } =
    [
        new(AgentJobForm.CronKind, "Cron", Title: "A cron expression in a time zone"),
        new(AgentJobForm.EveryKind, "Every N minutes", Title: "The same gap every time"),
    ];

    // A job that ran moves its next run; the list follows without a reload.
    protected override void OnInitialized() => RefreshOn<AgentsChanged>(LoadJobsAsync);
    protected override async Task OnParametersSetAsync()
    {
        _errors = [];
        _notFound = false;
        _builtIn = null;
        try
        {
            _workspaces = [.. (await Admin.WorkspacesAsync(Cancel)).Select(workspace => workspace.Name)];
            _otherAgents = [.. (await Admin.OverviewAsync(Cancel)).Select(row => row.Agent).Where(agent => agent.Id != Id).OrderBy(agent => agent.Name, StringComparer.Ordinal)];
            await LoadJobsAsync();
            if (Id is { } id)
            {
                var agent = await Admin.GetAsync(id, Cancel);
                if (agent is null)
                {
                    _notFound = true;
                    _form = null;
                    return;
                }

                _originalName = agent.Name;
                _builtIn = agent.BuiltIn;
                _form = AgentForm.From(agent.Settings);
                _agentWorkspaces = agent.Settings.Workspaces;

                // An agent deleted since has no chip to untick; drop it here so saving is not blocked by it.
                _form.Delegates.IntersectWith(_otherAgents.Select(other => other.Id));
            }
            else
            {
                _form = AgentForm.From(Admin.NewSettings());
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The agent could not be loaded");
            _errors = ["The agent could not be loaded."];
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

    private void ApplyPreset(string preset)
    {
        if (_form is null || preset == CustomPreset)
        {
            return;
        }

        _form.Tools.Clear();
        _form.Tools.UnionWith(AgentToolProfiles.Resolve(preset, Admin.Tools));
    }

    private void ToggleTool(string name)
    {
        if (_form is not null && !_form.Tools.Remove(name))
        {
            _form.Tools.Add(name);
        }
    }

    private void ToggleWorkspace(string name)
    {
        if (_form is not null && !_form.Workspaces.Remove(name))
        {
            _form.Workspaces.Add(name);
        }
    }

    private void UseMemoryExample()
    {
        if (_form is null)
        {
            return;
        }

        _form.Instructions = MemoryExample;
        if (_form.Name.Length == 0)
        {
            _form.Name = "memory-curator";
            _form.Description = "Keeps flows and notes in step with the code.";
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

        _busy = true;
        try
        {
            var result = await Admin.SaveAsync(Id, settings, Cancel);
            if (!result.Saved)
            {
                _errors = result.Errors;
                return;
            }

            Snackbar.Add($"Saved {result.Agent!.Name}.", Severity.Success);
            Navigation.NavigateTo("agents");
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The agent could not be saved");
            _errors = ["The agent could not be saved. The Live page has the details."];
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>Saves the owner's own copy of this agent and opens it, so what Waymark keeps here can be changed there.</summary>
    private async Task DuplicateAsync()
    {
        if (Id is not { } id)
        {
            return;
        }

        _busy = true;
        try
        {
            var result = await Admin.DuplicateAsync(id, Cancel);
            if (!result.Saved)
            {
                _errors = result.Errors;
                return;
            }

            Snackbar.Add($"Saved {result.Agent!.Name}, switched off: change what you need, then switch it on.", Severity.Success);
            Navigation.NavigateTo($"agents/{result.Agent.Id}");
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The agent could not be duplicated");
            _errors = ["The agent could not be duplicated. The Live page has the details."];
        }
        finally
        {
            _busy = false;
        }
    }

    private void ToggleDelegate(long agentId)
    {
        if (_form is not null && !_form.Delegates.Remove(agentId))
        {
            _form.Delegates.Add(agentId);
        }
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

    private void UseCronPreset(string cron)
    {
        if (_jobForm is not null)
        {
            _jobForm.Kind = AgentJobForm.CronKind;
            _jobForm.Cron = cron;
        }
    }

    private void UseLocalZone()
    {
        if (_jobForm is not null)
        {
            _jobForm.TimeZone = AgentJobRules.DefaultTimeZone;
        }
    }

    /// <summary>The next runs of the job being edited, or why there are none, as the owner types.</summary>
    private (IReadOnlyList<string> Runs, IReadOnlyList<string> Errors) JobPreview
    {
        get
        {
            if (_jobForm is null || _form is null)
            {
                return ([], []);
            }

            var (settings, formErrors) = _jobForm.ToSettings();
            if (settings is null)
            {
                return ([], formErrors);
            }

            // Only the schedule is previewed: the task text and the workspace are checked on save.
            var schedule = settings with { Prompt = "preview", Workspace = null, Enabled = true, Name = "preview" };
            var errors = AgentJobRules.Normalize(schedule, [], Time.GetUtcNow(), out var clean);
            return errors.Count > 0
                ? ([], errors)
                : ([.. AgentJobRules.Upcoming(clean, Time.GetUtcNow(), PreviewRuns).Select(run => AgentsView.InZone(run, clean.Cron is null ? "UTC" : clean.TimeZone))], []);
        }
    }

    private async Task SaveJobAsync()
    {
        if (_jobForm is null || Id is not { } agentId)
        {
            return;
        }

        var (settings, formErrors) = _jobForm.ToSettings();
        if (settings is null)
        {
            _jobErrors = formErrors;
            return;
        }

        await JobActionAsync(async () =>
        {
            var result = await Admin.SaveJobAsync(agentId, _jobForm.Id, settings, Cancel);
            if (!result.Saved)
            {
                _jobErrors = result.Errors;
                return;
            }

            Snackbar.Add($"Saved the job {result.Job!.Settings.Name}.", Severity.Success);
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

    private async Task LoadJobsAsync()
    {
        _jobs = Id is { } id ? await Admin.ListJobsAsync(id, Cancel) : [];
    }

    private async Task JobActionAsync(Func<Task> work)
    {
        _busy = true;
        try
        {
            await work();
            await LoadJobsAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A job action failed");
            _jobErrors = ["That did not work. The Live page has the details."];
        }
        finally
        {
            _busy = false;
        }
    }
}
