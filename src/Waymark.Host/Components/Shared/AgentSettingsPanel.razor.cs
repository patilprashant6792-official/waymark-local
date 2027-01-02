using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Workspaces;
using Waymark.Host.Agents;
using Waymark.Host.Agents.BuiltIn;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Components.Ui;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// An agent's settings: one sentence that says what it is set to, and a tab for each part of it. What the owner changes on any tab is one draft, saved or
/// undone together. What Waymark keeps for a built-in agent, or a connector for its agent, reads as text. Jobs save on their own, as they are not part of
/// the agent's settings.
/// </summary>
public partial class AgentSettingsPanel : LiveComponentBase
{
    private const string AnyWorkspace = "";

    private AgentDefinition? _from;
    private AgentForm? _form;
    private AgentForm? _saved;
    private ConnectorPermissions? _may;
    private ConnectorRow? _mayFrom;
    private bool _maySaved;
    private AgentModelChoices? _models;
    private AgentWeekSpend? _spend;
    private (long Agent, string Provider, long Tokens)? _spendOf;
    private IReadOnlyList<string> _workspaces = [];
    private IReadOnlyList<Workspace> _waymarkWorkspaces = [];
    private IReadOnlyList<AgentWake> _wakes = [];
    private IReadOnlyList<string> _errors = [];
    private AgentForm? _refused;
    private string? _loadError;
    private bool _scheduleOpened;
    private bool _moved;
    private bool _busy;

    [Parameter, EditorRequired]
    public AgentDefinition Agent { get; set; } = default!;

    /// <summary>The tab the address names.</summary>
    [Parameter, EditorRequired]
    public AgentSettingsTab Tab { get; set; } = default!;

    /// <summary>The app it works in with every agent of it; null for an agent of no app, and while the app is not connected.</summary>
    [Parameter]
    public ConnectorRow? Connector { get; set; }

    /// <summary>Every agent, for the ones it may hand work to and those that hand work to it.</summary>
    [Parameter]
    public IReadOnlyList<AgentDefinition> All { get; set; } = [];

    /// <summary>The ids of the connected apps, for their icons.</summary>
    [Parameter]
    public IReadOnlyDictionary<long, string> Slugs { get; set; } = new Dictionary<long, string>();

    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    [Parameter]
    public long SpentToday { get; set; }

    /// <summary>What it cost since the owner's midnight.</summary>
    [Parameter]
    public AgentCost? CostToday { get; set; }

    /// <summary>A finished task to make a job from.</summary>
    [Parameter]
    public long? FromTask { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private AgentModelCatalog Models { get; set; } = default!;

    [Inject]
    private AgentSpending Spending { get; set; } = default!;

    [Inject]
    private BuiltInAgentCatalogProvider Catalog { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ILogger<AgentSettingsPanel> Logger { get; set; } = default!;

    /// <summary>Whether its name, purpose and instructions are decided elsewhere: by Waymark, or by its connector for the agent an app was connected with.</summary>
    private bool Kept => Agent.IsBuiltIn || Agent.IsConnectorMain;

    /// <summary>Whether how it answers is decided elsewhere: also for an agent the owner added to an app.</summary>
    private bool Fixed => Agent.IsBuiltIn || Agent.IsConnector;

    private string KeptBy => Agent.IsConnector ? "Comes from its connector" : "Kept by Waymark";

    private ConnectorAgentRow? SavedRow => Connector?.Agents.FirstOrDefault(row => row.Agent.Id == Agent.Id);

    private bool PermissionsChanged => !_maySaved && SavedRow is { } row && _may?.Changes(row) == true;

    private IReadOnlyList<AgentSettingsChange> Changes =>
        _form is { } form && _saved is { } saved ? AgentSettingsView.Changes(form.ChangedFrom(saved), PermissionsChanged) : [];

    /// <summary>What the last save found wrong, while the fields are still as they were then.</summary>
    private IReadOnlyList<string> Errors => _refused is not null && _form?.SameAs(_refused) == true ? _errors : [];

    private IReadOnlyList<AgentSettingsPart> Sentence => _form is not { } form ? [] : AgentSettingsView.Sentence(
        Agent, form, _models?.Find(form.Model)?.Name ?? form.Model, Connector?.Connector.Name,
        SavedRow is { } row && _may is { } may ? ConnectorPermissions.MayText(may.Applied(row)) : null,
        Jobs, id => All.FirstOrDefault(other => other.Id == id)?.Name, [.. _waymarkWorkspaces.Select(workspace => workspace.Name)],
        NumberText.Whole(form.DailyTokenBudget) is > 0 and var limit ? _spend?.LimitText(form.Model, limit) : null);

    private static IReadOnlyList<WmOption<AgentApprovalMode>> ApprovalOptions { get; } =
    [
        new(AgentApprovalMode.Ask, "Ask me first"),
        new(AgentApprovalMode.Auto, "Run at once"),
    ];

    /// <summary>
    /// A job may name one of the agent's saved workspaces, or none (the agent uses its own). One of Waymark's agents works in one workspace that
    /// lets it in, so its jobs name one of those and have no "Any".
    /// </summary>
    private IReadOnlyList<WmOption<string>> JobWorkspaceOptions
    {
        get
        {
            if (Agent.IsBuiltIn)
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
        RefreshOn<ModelPricesChanged>(() =>
        {
            _spendOf = null;
            return LoadSpendAsync();
        });
        await LoadWorkspacesAsync();
        try
        {
            _models = await Models.GetAsync(Agent.Settings.Provider, Cancel);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            // Only the model's name is missing then: its id stands in the sentence.
            Logger.LogWarning(ex, "The saved models could not be read for agent {AgentId}", Agent.Id);
        }
    }

    protected override Task OnParametersSetAsync() => LoadSpendAsync();

    // Read again only when it spent something since, or another provider was picked.
    private async Task LoadSpendAsync()
    {
        var of = (Agent.Id, _form?.Provider ?? Agent.Settings.Provider, SpentToday);
        if (_spendOf == of)
        {
            return;
        }

        _spendOf = of;
        try
        {
            _spend = await AgentWeekSpend.LoadAsync(Spending, Agent.Id, of.Item2, Cancel);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            // Everything can be set without knowing what it costs.
            Logger.LogError(ex, "What agent {AgentId} costs could not be read", Agent.Id);
            _spend = null;
        }
    }

    protected override void OnParametersSet()
    {
        var triggers = Agent.BuiltIn is { Retired: false } info && Catalog.Current.Find(info.Id) is { } manifest ? manifest.Triggers ?? [] : [];
        _wakes = AgentsView.Wakes(Agent, Jobs, triggers, All);
        _scheduleOpened |= Tab == AgentSections.ScheduleTab;

        // Saved elsewhere (another tab of the browser, an update of Waymark). Only a newer agent counts: right after a save here the page still holds the older one.
        if (_from is null || Agent.UpdatedUtc > _from.UpdatedUtc)
        {
            Take(Agent);
        }

        if (!ReferenceEquals(_mayFrom, Connector))
        {
            // What the owner is choosing stays; what was saved, or never touched, follows the app.
            var keep = _may is not null && !_maySaved && _mayFrom?.Agents.FirstOrDefault(row => row.Agent.Id == Agent.Id) is { } before && _may.Changes(before);
            _mayFrom = Connector;
            _maySaved = false;
            if (!keep)
            {
                _may = SavedRow is { } row ? new ConnectorPermissions(row.Agent.Access) : null;
            }
        }
    }

    protected override void OnAfterRender(bool firstRender)
    {
        // An address from before the tabs names a part of the page: it leads to the tab that part became.
        if (_moved || !firstRender)
        {
            return;
        }

        _moved = true;
        var uri = Navigation.Uri;
        var part = uri.IndexOf('#', StringComparison.Ordinal);
        if (part >= 0 && AgentSections.TabOfAnchor(uri[(part + 1)..]) is { } tab && tab.Slug != Tab.Slug)
        {
            Navigation.NavigateTo(FromTask is { } task && tab == AgentSections.ScheduleTab ? AgentSections.JobFromTaskHref(Agent.Id, task) : tab.Href(Agent.Id), replace: true);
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
        }

        _saved = now;
        _from = agent;
    }

    private AgentForm FormOf(AgentDefinition agent)
    {
        var form = AgentForm.From(agent.Settings);

        // An agent deleted since cannot be taken away by hand; drop it here so saving is not blocked by it.
        form.Delegates.IntersectWith(All.Select(other => other.Id));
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

    private int CountOf(AgentSettingsTab tab) =>
        tab == AgentSections.PermissionsTab ? SavedRow?.Tools.Count ?? 0
        : tab == AgentSections.ToolsTab ? _form!.Tools.Count(tool => !AgentToolProfiles.IsWithheld(tool))
        : tab == AgentSections.HandoffsTab ? _form!.Delegates.Count
        : tab == AgentSections.ScheduleTab ? Jobs.Count : 0;

    private bool IsLocked(AgentSettingsTab tab) =>
        (Kept && (tab == AgentSections.ProfileTab || tab == AgentSections.InstructionsTab)) || (Agent.IsBuiltIn && tab == AgentSections.HandoffsTab);

    /// <summary>What a tab has to tell while another is open: something to fix, something unsaved, or something that waits for the owner.</summary>
    private (string Css, string Says)? DotOf(AgentSettingsTab tab, IReadOnlyList<AgentSettingsChange> changes) =>
        Errors.Any(error => AgentSettingsView.TabOfError(error)?.Slug == tab.Slug) ? ("err", "Something to fix")
        : changes.Any(change => change.Tab.Slug == tab.Slug) ? ("draft", "Not saved yet")
        : (tab == AgentSections.PermissionsTab && SavedRow?.ToReview > 0) || (tab == AgentSections.AppTab && Connector?.Connector.State == Waymark.Core.Connectors.ConnectorState.SignedOut) ? ("warn", "Needs you")
        : null;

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
        _may = SavedRow is { } row ? new ConnectorPermissions(row.Agent.Access) : null;
        _errors = [];
    }

    // What Save found wrong stays until the owner changes something: then it may no longer be true. The page goes where it can be put right.
    private void Refuse(IReadOnlyList<string> errors)
    {
        _errors = errors;
        _refused = _form?.Copy();
        var tabs = errors.Select(AgentSettingsView.TabOfError).OfType<AgentSettingsTab>().ToList();
        if (tabs.Count > 0 && tabs.All(tab => tab.Slug != Tab.Slug))
        {
            Navigation.NavigateTo(tabs[0].Href(Agent.Id));
        }
    }

    private async Task SaveAsync()
    {
        if (_busy || _form is not { } form || _saved is not { } before)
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
            if (!form.SameAs(before))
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
            }

            if (PermissionsChanged && SavedRow is { } row && _may is { } may)
            {
                if (!await Connect.SavePermissionsAsync(Agent.Id, may.Access, may.Decided(row), Cancel))
                {
                    Refuse(["Its app is no longer connected, so its permissions could not be saved."]);
                    return;
                }

                // The page reads the app again in a moment; until then this is what counts.
                _maySaved = true;
            }

            Snackbar.Add($"Saved {_from?.Name ?? Agent.Name}.", Severity.Success);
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
}
