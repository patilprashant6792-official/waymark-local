using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>One connected app: its agents, what each may do down to single tools, the shared sign-in, and disconnecting.</summary>
public partial class ConnectorPage : LiveComponentBase
{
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

    /// <summary>The tools it can be given now: those that wait to be checked first, then looking, then changing.</summary>
    private IEnumerable<ConnectorTool> Shown => Picked is not { } picked
        ? []
        : picked.Tools
            .Where(tool => tool.Kind == ConnectorToolKind.Look || picked.Agent.Access == ConnectorAccess.Change)
            .OrderBy(tool => tool.Review == ConnectorToolReview.None ? 1 : 0)
            .ThenBy(tool => tool.Kind)
            .ThenBy(tool => tool.Label, StringComparer.OrdinalIgnoreCase);

    private int Hidden => Picked?.Tools.Count(tool => tool.Kind == ConnectorToolKind.Change) ?? 0;

    protected override void OnInitialized()
    {
        RefreshOn<ConnectorsChanged>(LoadAsync);
        RefreshOn<AgentsChanged>(LoadAsync);
        RefreshOn<AgentTaskChanged>(LoadAsync);
        RefreshOn<AgentApprovalsChanged>(LoadAsync);
    }

    protected override Task OnParametersSetAsync()
    {
        // Taken once per link, so a later click on another agent stays.
        if (AgentId != _linked)
        {
            _linked = AgentId;
            _picked = AgentId;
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
