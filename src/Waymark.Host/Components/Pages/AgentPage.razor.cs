using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// One agent: a slim head (whose it is, the way to another one, its state, the on switch, rarer actions) over its two halves. Work is a chat with
/// everything it was asked; Settings is who it is, when it works and what it may do, in tabs with addresses of their own. A call that waits for the
/// owner is only named here: it is decided in the bell.
/// </summary>
public partial class AgentPage : LiveComponentBase
{
    private AgentDefinition? _agent;
    private AgentOverviewRow? _row;
    private IReadOnlyList<AgentDefinition> _all = [];
    private IReadOnlyList<AgentJob> _jobs = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private string? _error;

    /// <summary>The app it works in, with every agent of it; null for an agent of no app, and while the app is not connected.</summary>
    private ConnectorRow? _connector;

    /// <summary>The id of that app, which its icon goes by.</summary>
    private string? _app;
    private IReadOnlyDictionary<long, string> _slugs = new Dictionary<long, string>();

    /// <summary>The tab of the settings that is open, or was when the owner went to the work.</summary>
    private AgentSettingsTab? _tab;
    private readonly Dictionary<string, string> _clients = [];
    private AgentPlace _place = new();
    private bool _settingsOpened;
    private bool _workOpened;
    private bool _notFound;
    private bool _busy;
    private int _waiting;
    private WallPost? _lastPost;

    [Parameter]
    public long Id { get; set; }

    /// <summary>settings, one of its tabs, or an older tab's address; the work when missing or unknown.</summary>
    [Parameter]
    public string? Section { get; set; }

    /// <summary>The conversation to open.</summary>
    [SupplyParameterFromQuery(Name = "chat")]
    public long? Chat { get; set; }

    /// <summary>The task to open, on its own or in its conversation.</summary>
    [SupplyParameterFromQuery(Name = "task")]
    public long? TaskId { get; set; }

    /// <summary>True for an empty message box.</summary>
    [SupplyParameterFromQuery(Name = "new")]
    public bool? New { get; set; }

    /// <summary>A finished task to make a job from: Settings opens a new job with its text and workspace.</summary>
    [SupplyParameterFromQuery(Name = "fromTask")]
    public long? FromTask { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ILogger<AgentPage> Logger { get; set; } = default!;

    [Inject]
    private HomeFactsService Facts { get; set; } = default!;

    [Inject]
    private IWallStore Wall { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    private static IReadOnlyList<WmOption<string>> SectionOptions { get; } = [.. AgentSections.All.Select(section => new WmOption<string>(section.Slug, section.Title))];

    private AgentSection Current => AgentSections.Find(Section);

    private int CallsWaiting => _approvals.Count(pending => pending.Request.AgentId == Id);

    protected override void OnInitialized()
    {
        RefreshOn<AgentsChanged>(LoadAsync);
        // A key that was saved, or an app that came back, is what a waiting agent waits for.
        RefreshOn<AgentProviderChanged>(LoadAsync);
        RefreshOn<ConnectorsChanged>(LoadAsync);
        RefreshOn<AgentTaskChanged>(async change =>
        {
            if (change.AgentId == Id)
            {
                await LoadAsync();
            }
        });
        RefreshOn<AgentApprovalsChanged>(() =>
        {
            _approvals = Admin.PendingApprovals;
            return Task.CompletedTask;
        });
        RefreshOn<WallChanged>(LoadWallAsync);
    }

    protected override async Task OnParametersSetAsync()
    {
        var other = _agent?.Id != Id;
        if (other)
        {
            _settingsOpened = false;
            _workOpened = false;
            _place = new AgentPlace();
            _tab = null;
            _error = null;
        }

        if (Current == AgentSections.Work)
        {
            _workOpened = true;
            _place = new AgentPlace(Chat, TaskId, New == true);
        }
        else
        {
            _settingsOpened = true;
            SetTab();
        }

        if (other)
        {
            await LoadAsync();
            await LoadWallAsync();
        }
    }

    // Which tabs there are depends on whose agent it is, so the address is read again once the agent is known.
    private void SetTab()
    {
        if (Current == AgentSections.Settings && _agent is { } agent && agent.Id == Id)
        {
            _tab = AgentSections.TabOf(agent, Section);
        }
    }
    private async Task LoadAsync()
    {
        try
        {
            var rows = await Admin.OverviewAsync(Cancel);
            _jobs = await Admin.ListJobsAsync(Id, Cancel);
            _all = [.. rows.Select(row => row.Agent)];
            _row = rows.FirstOrDefault(row => row.Agent.Id == Id);
            _agent = _row?.Agent;
            _slugs = await Connect.SlugsAsync(Cancel);
            _connector = _agent?.ConnectorId is { } connectorId ? await Connect.GetAsync(connectorId, Cancel) : null;
            _app = _agent?.ConnectorId is { } slugOf ? _slugs.GetValueOrDefault(slugOf) : null;
            SetTab();
            await NameMakerAsync();
            _approvals = Admin.PendingApprovals;
            _notFound = _agent is null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Agent {AgentId} could not be loaded", Id);
            _error = "The agent could not be loaded.";
        }
    }

    private async Task LoadWallAsync()
    {
        try
        {
            _waiting = (await Wall.WaitingByAgentAsync(Time.GetUtcNow(), Cancel)).GetValueOrDefault(Id);
            _lastPost = (await Wall.LastPostsAsync(Cancel)).GetValueOrDefault(Id);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What agent {AgentId} has on the wall could not be read", Id);
        }
    }

    private string MakerName(string? maker) => maker is null ? AgentChatView.UnknownClient : AgentRequestView.Who(maker, _clients);

    private async Task NameMakerAsync()
    {
        if (_agent?.MadeBy is { } maker && AgentRules.NameOf(maker) is null && !_clients.ContainsKey(maker)
            && await Facts.ClientNameAsync(maker, Cancel) is var name && name != HomeFactsService.UnknownClient)
        {
            _clients[maker] = name;
        }
    }

    private async Task KeepAsync()
    {
        if (_agent is { } agent && await KeepAgentDialog.ShowAsync(Dialogs, agent) is { } kept)
        {
            Snackbar.Add($"{kept.Name} stays.", Severity.Success);
            await LoadAsync();
        }
    }

    // Back to Work is back to what was open there, half-typed text included; back to Settings is back to the tab that was open.
    private void Show(string slug) =>
        Navigation.NavigateTo(AgentSections.Find(slug) == AgentSections.Work ? AgentSections.WorkHref(Id, _place) : _tab?.Href(Id) ?? AgentSections.Settings.Href(Id));

    /// <summary>Another agent at the same place: its work, or the same tab of its settings when it has one.</summary>
    private string SwitchHref(AgentDefinition other) =>
        Current == AgentSections.Work ? AgentSections.Work.Href(other.Id) : AgentSections.TabOf(other, _tab?.Slug).Href(other.Id);

    private string Kind(AgentDefinition agent) =>
        AgentTeamView.KindOf(agent, _connector?.Connector.Name) + (agent.MadeBy is { } maker ? $", made by {MakerName(maker)}" : string.Empty);

    private Task SetEnabledAsync(bool enabled) =>
        ActAsync(async () =>
        {
            if (!await Admin.SetEnabledAsync(Id, enabled, Cancel))
            {
                _error = _agent?.BuiltIn is { Retired: true } ? "It was retired by Waymark and stays off. Duplicate it to keep using it." : "That agent no longer exists.";
            }
        });

    private async Task DuplicateAsync()
    {
        AgentSaveResult? result = null;
        await ActAsync(async () =>
        {
            result = await Admin.DuplicateAsync(Id, Cancel);
            if (!result.Saved)
            {
                _error = string.Join(" ", result.Errors);
            }
        });

        if (result is { Agent: { } copy })
        {
            Snackbar.Add($"Saved {copy.Name}, switched off: change what you need, then switch it on.", Severity.Success);
            Navigation.NavigateTo(AgentSections.Settings.Href(copy.Id));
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
            "Its running task is stopped, and the agent is deleted with its jobs, its queued tasks and their transcripts. What it reported and asked stays on the wall, under its name; nobody can answer for it. Notes and flows it wrote stay, and its tool calls stay in the audit trail.",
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
            Navigation.NavigateTo(AgentSections.Team);
        }
    }

    private async Task ActAsync(Func<Task> work)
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
            Logger.LogError(ex, "An action on agent {AgentId} failed", Id);
            _error = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }
}
