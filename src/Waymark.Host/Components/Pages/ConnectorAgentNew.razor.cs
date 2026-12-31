using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>Adds an agent to a connected app: its name and purpose, its job, how far it may go and its model.</summary>
public partial class ConnectorAgentNew : LiveComponentBase
{
    private ConnectorRow? _row;
    private IReadOnlyList<string> _errors = [];
    private string? _failure;
    private string? _loadError;
    private ConnectorAccess _access = ConnectorAccess.Look;
    private string _name = string.Empty;
    private string _description = string.Empty;
    private string _instructions = string.Empty;
    private string _news = string.Empty;
    private string _model = string.Empty;
    private bool _loaded;
    private bool _busy;

    [Parameter]
    public long Id { get; set; }

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    [Inject]
    private ILogger<ConnectorAgentNew> Logger { get; set; } = default!;

    protected override async Task OnInitializedAsync()
    {
        try
        {
            _row = await Connect.GetAsync(Id, Cancel);
            _model = _row?.Main?.Agent.Settings.Model ?? ConnectorManifests.DefaultModel;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The connector {ConnectorId} could not be loaded", Id);
            _loadError = "The connector could not be loaded. The Live page has the details.";
        }

        _loaded = true;
    }

    private async Task AddAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _failure = null;
        try
        {
            var added = await Connect.AddAgentAsync(Id, new NewConnectorAgent(_name, _description, _instructions, _model, _access, _news), Cancel);
            _errors = added.Errors;
            if (added.Agent is { } agent)
            {
                var why = (await Connect.GetAsync(Id, Cancel))?.Agents.FirstOrDefault(row => row.Agent.Id == agent.Id)?.Why;
                Snackbar.Add(ConnectorsView.AddedText(agent.Name, why), why is null ? Severity.Success : Severity.Warning);
                Nav.NavigateTo(ConnectorLinks.Item(Id, agent.Id));
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An agent for connector {ConnectorId} could not be added", Id);
            _failure = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }
}
