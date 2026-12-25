using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Connectors;

namespace Waymark.Host.Components.Pages;

/// <summary>The Connectors page: the connected apps with their state and switch, and the apps that can be added.</summary>
public partial class Connectors : LiveComponentBase
{
    private IReadOnlyList<ConnectorRow> _rows = [];
    private bool _hasKey = true;
    private bool _loaded;
    private bool _busy;
    private string? _error;

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private ILogger<Connectors> Logger { get; set; } = default!;

    private IEnumerable<ConnectorManifest> ToAdd => Connect.Catalog.Manifests.Where(manifest => _rows.All(row => row.Connector.Slug != manifest.Id));

    private IEnumerable<ConnectorManifest> ToInstall => ToAdd.Where(manifest => manifest.Local is not null);

    private IEnumerable<ConnectorManifest> ToConnect => ToAdd.Where(manifest => manifest.Local is null);

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        RefreshOn<ConnectorsChanged>(LoadAsync);
        RefreshOn<AgentsChanged>(LoadAsync);
        RefreshOn<AgentTaskChanged>(LoadAsync);
        RefreshOn<AgentProviderChanged>(LoadAsync);
        RefreshOn<AgentApprovalsChanged>(LoadAsync);
    }

    private async Task LoadAsync()
    {
        try
        {
            _rows = await Connect.ListAsync(Cancel);
            _hasKey = (await Admin.ProvidersAsync(Cancel)).Any(view => view.Key.Saved);
            _error = null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The connectors could not be loaded");
            _error = "The connectors could not be loaded. The Live page has the details.";
        }

        _loaded = true;
    }

    private async Task SetOnAsync(ConnectorRow row, bool on)
    {
        if (row.Agents.Count != 1)
        {
            return;
        }

        _busy = true;
        try
        {
            await Admin.SetEnabledAsync(row.Agents[0].Agent.Id, on, Cancel);
            await LoadAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The connector {Connector} could not be switched", row.Connector.Slug);
            Snackbar.Add("That did not work. The Live page has the details.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }
}
