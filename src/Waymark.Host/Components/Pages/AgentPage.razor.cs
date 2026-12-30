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
/// One agent: a slim head (its state, the on switch, rarer actions) over its two halves. Work is a chat with everything it was asked; Settings is
/// who it is, when it works and what it may do. A call that waits for the owner is only named here: it is decided in the bell.
/// </summary>
public partial class AgentPage : LiveComponentBase
{
    private AgentDefinition? _agent;
    private AgentOverviewRow? _row;
    private IReadOnlyList<AgentDefinition> _all = [];
    private IReadOnlyList<AgentJob> _jobs = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private string? _error;

    /// <summary>The id of the connector it works in.</summary>
    private string? _app;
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

    /// <summary>settings, or an older tab's address; the work when missing or unknown.</summary>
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
        }

        if (other)
        {
            await LoadAsync();
            await LoadWallAsync();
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
            _app = _agent?.ConnectorId is { } connectorId ? (await Connect.SlugsAsync(Cancel)).GetValueOrDefault(connectorId) : null;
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

    // Back to Work is back to what was open there, half-typed text included.
    private void Show(string slug) =>
        Navigation.NavigateTo(AgentSections.Find(slug) == AgentSections.Work ? AgentSections.WorkHref(Id, _place) : AgentSections.Settings.Href(Id));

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
