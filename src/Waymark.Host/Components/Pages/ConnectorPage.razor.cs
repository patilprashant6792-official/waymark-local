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

/// <summary>One connected app: its agents, what each may do down to single tools, the shared sign-in, and disconnecting.</summary>
public partial class ConnectorPage : LiveComponentBase
{
    private const string AgentsTab = "agents";
    private const string ToolsTab = ConnectorLinks.ToolsTab;
    private const string ConnectionTab = "connection";

    /// <summary>As many tools as fit without pushing the next group off the screen.</summary>
    private const int ShortGroup = 6;

    private readonly Dictionary<string, bool> _open = new(StringComparer.Ordinal);
    private ConnectorRow? _row;
    private long? _picked;
    private long? _linked;
    private bool _loaded;
    private bool _busy;
    private string? _error;

    [Parameter]
    public long Id { get; set; }

    /// <summary>The agent whose permissions are shown first, from a link on that agent's pages.</summary>
    [SupplyParameterFromQuery(Name = "agent")]
    public long? AgentId { get; set; }

    /// <summary>Which tab, kept in the address so Back and a link lead to it.</summary>
    [SupplyParameterFromQuery(Name = "view")]
    public string? View { get; set; }

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    [Inject]
    private ILogger<ConnectorPage> Logger { get; set; } = default!;

    /// <summary>The agent whose permissions are shown; the main one until the owner picks another, or when the picked one was deleted.</summary>
    private ConnectorAgentRow? Picked => _row is not { } row ? null : row.Agents.FirstOrDefault(agent => agent.Agent.Id == _picked) ?? row.Main ?? row.Agents.FirstOrDefault();

    private bool CanChange => Hidden > 0;

    private int Hidden => Picked?.Tools.Count(tool => tool.Kind == ConnectorToolKind.Change) ?? 0;

    /// <summary>The tab in the address; a link to one agent leads to what it may do.</summary>
    private string Tab => View is ToolsTab or ConnectionTab or AgentsTab ? View : AgentId is null ? AgentsTab : ToolsTab;

    private static IReadOnlyList<WmTab> TabsOf(ConnectorRow row) =>
    [
        new(AgentsTab, row.Agents.Count > 1 ? $"Agents ({row.Agents.Count})" : "Agent"),
        new(ToolsTab, "Permissions", row.Agents.Sum(agent => agent.ToReview), "Tools to check"),
        new(ConnectionTab, "Connection"),
    ];

    /// <summary>What waits for the owner is open, and so is a short group; a long one opens with a click, and stays as the owner left it.</summary>
    private bool IsOpen(ConnectorToolGroup group) => _open.TryGetValue(group.Id, out var open) ? open : group.ToCheck || group.Tools.Count <= ShortGroup;

    protected override void OnInitialized()
    {
        RefreshOn<ConnectorsChanged>(LoadAsync);
        RefreshOn<AgentsChanged>(LoadAsync);
        RefreshOn<AgentTaskChanged>(LoadAsync);
        RefreshOn<AgentApprovalsChanged>(LoadAsync);
        RefreshOn<AgentProviderChanged>(LoadAsync);
    }

    protected override Task OnParametersSetAsync()
    {
        // Taken once per link, so a later click on another agent stays; a tab's address names no agent and changes nothing.
        if (AgentId != _linked)
        {
            _linked = AgentId;
            _picked = AgentId ?? _picked;
        }

        return LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            _row = await Connect.GetAsync(Id, Cancel);
            _error = null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The connector {ConnectorId} could not be loaded", Id);
            _error = "The connector could not be loaded. The Live page has the details.";
        }

        _loaded = true;
    }

    private Task SetOnAsync(AgentDefinition agent, bool on) => RunAsync(() => Admin.SetEnabledAsync(agent.Id, on, Cancel));

    private Task SetWindowAsync(bool shown) => RunAsync(() => Connect.SetWindowAsync(Id, shown, Cancel));

    private void ShowTab(string tab) => Nav.NavigateTo(ConnectorLinks.Tab(Id, tab));
    private Task SetAccessAsync(ConnectorAccess access) => Picked is { } picked ? RunAsync(() => Connect.SetAccessAsync(picked.Agent.Id, access, Cancel)) : Task.CompletedTask;

    private Task SetToolAsync(ConnectorTool tool, ConnectorToolChoice choice) => Picked is { } picked
        ? RunAsync(() => Connect.SetToolAsync(
            picked.Agent.Id, tool.RemoteName, choice != ConnectorToolChoice.Off, choice == ConnectorToolChoice.Off ? tool.AsksFirst : choice == ConnectorToolChoice.Asks, Cancel))
        : Task.CompletedTask;

    private Task RefreshAsync() => RunAsync(async () =>
    {
        if (await Connect.RefreshAsync(Id, Cancel) is { } problem)
        {
            Snackbar.Add(problem, Severity.Error);
        }
        else
        {
            Snackbar.Add("The app's tools were read again.", Severity.Success);
        }
    });

    private async Task DeleteAgentAsync(AgentDefinition agent)
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Delete the agent {agent.Name}?",
            "Its running task is stopped, and it is deleted with its jobs, its queued tasks, its conversations and transcripts. The app stays connected and its other agents are not touched.",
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

    private async Task DisconnectAsync()
    {
        if (_row is not { } row)
        {
            return;
        }

        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Disconnect {row.Connector.Name}?",
            ConnectorsView.DisconnectQuestion(row.Connector, row.Agents.Select(agent => agent.Agent.Name)),
            "Disconnect",
            destructive: true);
        if (!confirmed)
        {
            return;
        }

        var done = false;
        await RunAsync(async () => done = await Connect.DisconnectAsync(Id, Cancel));
        if (done)
        {
            Snackbar.Add($"Disconnected {row.Connector.Name}.", Severity.Success);
            Nav.NavigateTo(ConnectorLinks.All);
        }
    }

    private async Task RunAsync(Func<Task> work)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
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
            Logger.LogError(ex, "An action on connector {ConnectorId} failed", Id);
            // Not at the top of the page: the switch or button may be far below it.
            Snackbar.Add("That did not work. The Live page has the details.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }
}
