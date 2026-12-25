using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Workspaces;
using Waymark.Host.Agents;
using Waymark.Host.Agents.BuiltIn;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// An agent's settings on one page: who it is, what it may do, when it works and how far it goes. Save shows once something changed. What Waymark
/// keeps for a built-in agent carries a lock. Jobs save on their own, as they are not part of the agent's settings.
/// </summary>
public partial class AgentSettingsPanel : LiveComponentBase
{
    private const string AnyWorkspace = "";

    private AgentDefinition? _from;
    private AgentForm? _form;
    private AgentForm? _saved;
    private IReadOnlyList<AgentDefinition> _others = [];
    private IReadOnlyList<string> _workspaces = [];
    private IReadOnlyList<Workspace> _waymarkWorkspaces = [];
    private IReadOnlyList<AgentWake> _wakes = [];
    private AgentJobForm? _jobForm;
    private IReadOnlyList<string> _jobErrors = [];
    private IReadOnlyList<string> _errors = [];
    private AgentForm? _refused;
    private string? _loadError;
    private string? _revealed;
    private AgentNameStatus _nameStatus = AgentNameStatus.Free;
    private int _nameCheck;
    private long? _prefilledFrom;
    private bool _busy;

    [Parameter, EditorRequired]
    public AgentDefinition Agent { get; set; } = default!;

    /// <summary>Every agent, for the ones it may hand work to and those that hand work to it.</summary>
    [Parameter]
    public IReadOnlyList<AgentDefinition> All { get; set; } = [];

    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    /// <summary>A finished task to make a job from.</summary>
    [Parameter]
    public long? FromTask { get; set; }

    [Parameter]
    public EventCallback OnDuplicate { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private BuiltInAgentCatalogProvider Catalog { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ILogger<AgentSettingsPanel> Logger { get; set; } = default!;

    private bool IsBuiltIn => Agent.IsBuiltIn;

    /// <summary>Whether its name, purpose and instructions are decided elsewhere: by Waymark, or by its connector for the agent an app was connected with.</summary>
    private bool Kept => Agent.IsBuiltIn || Agent.IsConnectorMain;

    /// <summary>Whether its kind and hand-offs are decided elsewhere: also for an agent the owner added to an app.</summary>
    private bool Fixed => Agent.IsBuiltIn || Agent.IsConnector;

    private bool Changed => _form is not null && _saved is not null && !_form.SameAs(_saved);

    /// <summary>What the last save found wrong, while the fields are still as they were then.</summary>
    private IReadOnlyList<string> Errors => _refused is not null && _form?.SameAs(_refused) == true ? _errors : [];

    private IReadOnlyList<WmOption<string>> ProviderOptions =>
        [.. Admin.Providers.Select(provider => new WmOption<string>(provider.Id, provider.DisplayName))];

    private static IReadOnlyList<WmOption<AgentApprovalMode>> ApprovalOptions { get; } =
    [
        new(AgentApprovalMode.Auto, "Run at once"),
        new(AgentApprovalMode.Ask, "Ask me first"),
    ];

    private static IReadOnlyList<WmOption<AgentKind>> KindOptions { get; } =
    [
        new(AgentKind.Task, "Single tasks"),
        new(AgentKind.Conversation, "Conversations"),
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

            if (Agent.IsConnector)
            {
                return [new WmOption<string>(AnyWorkspace, "None: it works in its app")];
            }

            var names = Agent.Settings.Workspaces.Count > 0 ? Agent.Settings.Workspaces : _workspaces;
            return [new WmOption<string>(AnyWorkspace, "Any (the agent picks)"), .. names.Select(name => new WmOption<string>(name, name))];
        }
    }

    protected override async Task OnInitializedAsync()
    {
        RefreshOn<Waymark.Core.Events.WorkspaceChanged>(LoadWorkspacesAsync);
        await LoadWorkspacesAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        _others = [.. All.Where(other => other.Id != Agent.Id && other.BuiltIn is not { Retired: true }).OrderBy(other => other.Name, StringComparer.Ordinal)];
        var triggers = Agent.BuiltIn is { Retired: false } info && Catalog.Current.Find(info.Id) is { } manifest ? manifest.Triggers ?? [] : [];
        _wakes = AgentsView.Wakes(Agent, Jobs, triggers, All);

        // Saved elsewhere (another tab, an update of Waymark). Only a newer agent counts: right after a save here the page still holds the older one.
        if (_from is null || Agent.UpdatedUtc > _from.UpdatedUtc)
        {
            Take(Agent);
        }

        await PrefillJobAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // A link to one part of the settings: the part exists only once the form is drawn, later than the router looks for it.
        var uri = Navigation.Uri;
        if (_form is null || uri == _revealed)
        {
            return;
        }

        _revealed = uri;
        var part = uri.IndexOf('#', StringComparison.Ordinal);
        if (part < 0 || !uri.Contains("/" + AgentSections.Settings.Slug, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await Js.InvokeVoidAsync("waymark.reveal", Cancel, uri[(part + 1)..]);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The linked part of the settings could not be brought into view");
        }
    }

    /// <summary>The agent as it is saved now: shown at once, except in the fields the owner is changing here.</summary>
    private void Take(AgentDefinition agent)
    {
        var now = FormOf(agent);
        if (_form is { } form && _saved is { } was && !form.SameAs(was))
        {
            form.Rebase(was, now);
        }
        else
        {
            _form = FormOf(agent);
            _nameStatus = AgentNameStatus.Free;
        }

        _saved = now;
        _from = agent;
    }

    private AgentForm FormOf(AgentDefinition agent)
    {
        var form = AgentForm.From(agent.Settings);

        // An agent deleted since has no chip to untick; drop it here so saving is not blocked by it.
        form.Delegates.IntersectWith(_others.Select(other => other.Id));
        return form;
    }

    private async Task LoadWorkspacesAsync()
    {
        try
        {
            var open = await Admin.WorkspacesAsync(Cancel);
            _workspaces = [.. open.Select(workspace => workspace.Name)];
            _waymarkWorkspaces = [.. open.Where(BuiltInAgents.WorksIn)];
            _loadError = null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The workspaces for agent {AgentId} could not be loaded", Agent.Id);
            _loadError = "The workspaces could not be loaded.";
        }
    }

    /// <summary>"Make it a job": once per task, a new job with that task's text and workspace.</summary>
    private async Task PrefillJobAsync()
    {
        if (FromTask is not { } taskId)
        {
            // Left behind: the same task opens the editor again when the owner comes back with it.
            _prefilledFrom = null;
            return;
        }

        if (_prefilledFrom == taskId)
        {
            return;
        }

        _prefilledFrom = taskId;
        try
        {
            if (await Admin.GetTaskAsync(taskId, Cancel) is { } task && task.AgentId == Agent.Id)
            {
                _jobErrors = [];
                _jobForm = new AgentJobForm
                {
                    Name = Jobs.Count == 0 ? "daily-pass" : string.Empty,
                    Prompt = task.Prompt,
                    Workspace = task.Workspace ?? AnyWorkspace,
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
            var status = await Admin.NameStatusAsync(name, Agent.Id, Cancel);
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

    private void Undo()
    {
        var last = _from ?? Agent;
        _form = FormOf(last);
        _saved = FormOf(last);
        _errors = [];
        _nameStatus = AgentNameStatus.Free;
    }

    // What Save found wrong stays until the owner changes something: then it may no longer be true.
    private void Refuse(IReadOnlyList<string> errors)
    {
        _errors = errors;
        _refused = _form?.Copy();
    }

    private async Task SaveAsync()
    {
        if (_form is not { } form)
        {
            return;
        }

        // The switch at the top saves at once and is not part of the form: keep what it says now.
        form.Enabled = Agent.Settings.Enabled;
        var (settings, formErrors) = form.ToSettings();
        if (settings is null)
        {
            Refuse(formErrors);
            return;
        }

        _busy = true;
        _errors = [];
        try
        {
            var result = await Admin.SaveAsync(Agent.Id, settings, Cancel, _from?.UpdatedUtc);
            if (result is not { Agent: { } saved })
            {
                if (result.Stale && await Admin.GetAsync(Agent.Id, Cancel) is { } latest)
                {
                    Take(latest);
                }

                Refuse(result.Errors);
                return;
            }

            _form = FormOf(saved);
            _saved = FormOf(saved);
            _from = saved;
            Snackbar.Add($"Saved {saved.Name}.", Severity.Success);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Agent {AgentId} could not be saved", Agent.Id);
            Refuse(["That did not work. The Live page has the details."]);
        }
        finally
        {
            _busy = false;
        }
    }

    private void NewJob()
    {
        _jobErrors = [];
        _jobForm = new AgentJobForm { Name = Jobs.Count == 0 ? "daily-pass" : string.Empty };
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
            var result = await Admin.SaveJobAsync(Agent.Id, jobForm.Id, settings, Cancel);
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

    // Every job change is announced, and the page reloads the jobs then; nothing is loaded here.
    private async Task JobActionAsync(Func<Task> work)
    {
        _busy = true;
        _jobErrors = [];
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
            Logger.LogError(ex, "A job action failed for agent {AgentId}", Agent.Id);
            _jobErrors = ["That did not work. The Live page has the details."];
        }
        finally
        {
            _busy = false;
        }
    }
}
