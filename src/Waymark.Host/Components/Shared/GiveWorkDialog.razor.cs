using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>What the dialog queued, and whether the owner wants to watch it.</summary>
public sealed record GiveWorkResult(AgentTask Task, bool Watch, string Message);

/// <summary>
/// Gives one agent work: which agent (the ones that are on), the task (with the last few the owner gave it), and the workspace (the ones it may
/// use that are on). The queue checks everything again; its refusal is shown here and the dialog stays open.
/// </summary>
public partial class GiveWorkDialog
{
    private const int BudgetShownFrom = 1;
    private const string TaskField = "give-work-task";

    private AgentDefinition? _agent;
    private string _prompt = string.Empty;
    private string _workspace = string.Empty;
    private IReadOnlyList<string> _recent = [];
    private IReadOnlyList<Waymark.Core.Workspaces.Workspace> _open = [];
    private long _tokensToday;
    private bool _busy;
    private string? _error;

    [CascadingParameter]
    private IMudDialogInstance Dialog { get; set; } = default!;

    /// <summary>The agents that are on; the dialog offers only these.</summary>
    [Parameter, EditorRequired]
    public IReadOnlyList<AgentDefinition> Agents { get; set; } = [];

    /// <summary>Today's tokens per agent, for the budget left.</summary>
    [Parameter]
    public IReadOnlyDictionary<long, long> TokensToday { get; set; } = new Dictionary<long, long>();

    [Parameter]
    public long? AgentId { get; set; }

    [Parameter]
    public string? Workspace { get; set; }

    [Parameter]
    public string? Prompt { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ILogger<GiveWorkDialog> Logger { get; set; } = default!;

    private bool CanQueue => _agent is not null && !_busy && AgentRules.PromptError(_prompt) is null && (OffersAny || _workspace.Length > 0);

    /// <summary>Opens the dialog over the current page; the queued task, or null when the owner closed it.</summary>
    public static async Task<GiveWorkResult?> ShowAsync(
        IDialogService dialogs,
        IReadOnlyList<AgentDefinition> agents,
        IReadOnlyDictionary<long, long> tokensToday,
        long? agentId = null,
        string? workspace = null,
        string? prompt = null)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        var parameters = new DialogParameters<GiveWorkDialog>
        {
            { x => x.Agents, agents },
            { x => x.TokensToday, tokensToday },
            { x => x.AgentId, agentId },
            { x => x.Workspace, workspace },
            { x => x.Prompt, prompt },
        };
        var options = new DialogOptions { CloseOnEscapeKey = true, MaxWidth = MaxWidth.Small, FullWidth = true };
        var dialog = await dialogs.ShowAsync<GiveWorkDialog>("Give work", parameters, options);
        var result = await dialog.Result;
        return result is { Canceled: false, Data: GiveWorkResult queued } ? queued : null;
    }

    /// <summary>
    /// Opens the dialog with every agent that is on, then says what happened: "Task #24 queued for release-scribe" in a snackbar, or opens the
    /// task on the trail when the owner chose to watch it. It stands at the end of the trail at once, with Cancel, for a change of mind.
    /// </summary>
    public static async Task<GiveWorkResult?> OpenAsync(
        IDialogService dialogs,
        AgentAdminService admin,
        ISnackbar snackbar,
        NavigationManager navigation,
        CancellationToken ct,
        long? agentId = null,
        string? workspace = null,
        string? prompt = null)
    {
        ArgumentNullException.ThrowIfNull(admin);
        ArgumentNullException.ThrowIfNull(snackbar);
        ArgumentNullException.ThrowIfNull(navigation);
        var rows = await admin.OverviewAsync(ct);
        var agents = rows.Select(row => row.Agent).Where(agent => agent.Settings.Enabled && agent.BuiltIn is not { Retired: true }).OrderBy(agent => agent.Name, StringComparer.Ordinal).ToList();
        var queued = await ShowAsync(dialogs, agents, rows.ToDictionary(row => row.Agent.Id, row => row.Summary.TokensToday), agentId, workspace, prompt);
        if (queued is null)
        {
            return null;
        }

        if (queued.Watch)
        {
            navigation.NavigateTo(AgentSections.TrailHref(queued.Task.Id));
        }
        else
        {
            snackbar.Add(queued.Message, Severity.Success);
        }

        return queued;
    }

    private string AnyLabel => _agent is { IsConnector: true } ? "None: it works in its app" : _agent is { Settings.Workspaces.Count: > 0 } ? "Any of its workspaces" : "Any, the agent picks";

    /// <summary>A built-in agent works in one named workspace where Waymark agents are on, so it has no "Any".</summary>
    private bool OffersAny => _agent is { IsBuiltIn: false };

    private IEnumerable<string> WorkspaceChoices => _agent is null ? [] : AgentsView.GiveWorkspaces(_agent, _open);

    private string BudgetLeftText
    {
        get
        {
            if (_agent is not { } agent || agent.Settings.Limits.DailyTokenBudget < BudgetShownFrom)
            {
                return string.Empty;
            }

            var left = Math.Max(0, agent.Settings.Limits.DailyTokenBudget - _tokensToday);
            return $" · {AgentsView.Tokens(left)} tokens left today";
        }
    }

    protected override async Task OnInitializedAsync()
    {
        try
        {
            _open = await Admin.WorkspacesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "The workspaces could not be listed for the give-work dialog");
        }

        _prompt = Prompt ?? string.Empty;
        var first = AgentId is { } wanted ? Agents.FirstOrDefault(agent => agent.Id == wanted) : Agents.Count == 1 ? Agents[0] : null;
        if (first is not null)
        {
            await PickAsync(first.Id);
        }

        if (Workspace is { Length: > 0 } named && WorkspaceChoices.FirstOrDefault(name => string.Equals(name, named, StringComparison.OrdinalIgnoreCase)) is { } match)
        {
            _workspace = match;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            await TypedText.FocusAsync(Js, TaskField, Logger);
        }
    }

    private async Task PickAsync(long agentId)
    {
        _agent = Agents.FirstOrDefault(agent => agent.Id == agentId);
        _error = null;
        _tokensToday = TokensToday.GetValueOrDefault(agentId);
        if (_agent is null)
        {
            return;
        }

        // A workspace this agent may not use is not kept from the agent picked before.
        var choices = WorkspaceChoices.ToList();
        if (_workspace.Length > 0 && !choices.Contains(_workspace, StringComparer.OrdinalIgnoreCase))
        {
            _workspace = string.Empty;
        }

        // One place it may work (its own list, or the only workspace open to Waymark's agents): picked for the owner.
        if (_workspace.Length == 0 && choices.Count == 1 && (_agent.IsBuiltIn || _agent.Settings.Workspaces.Count == 1))
        {
            _workspace = choices[0];
        }

        try
        {
            _recent = await Admin.RecentPromptsAsync(agentId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "The recent tasks of agent {AgentId} could not be read", agentId);
            _recent = [];
        }
    }

    private void Cancel() => Dialog.Cancel();

    private async Task QueueAsync(bool watch)
    {
        if (_agent is not { } agent || _busy)
        {
            return;
        }

        _busy = true;
        _error = null;
        try
        {
            if (await TypedText.ReadAsync(Js, TaskField, _prompt, Logger) is not { } typed)
            {
                _error = TypedText.Unreadable;
                return;
            }

            _prompt = typed;
            var outcome = await Admin.RunNowAsync(agent.Id, _prompt, _workspace.Length == 0 ? null : _workspace, CancellationToken.None);
            if (outcome.Task is { } task && (outcome.Accepted || outcome.Result == EnqueueResult.Duplicate))
            {
                Dialog.Close(DialogResult.Ok(new GiveWorkResult(task, watch, outcome.Message)));
                return;
            }

            _error = outcome.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(ex, "A task could not be queued for agent {AgentId}", agent.Id);
            _error = "The task could not be queued. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }
}
