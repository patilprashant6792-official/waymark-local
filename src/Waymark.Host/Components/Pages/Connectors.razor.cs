using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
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
/// The Connectors page, in two views: the connected apps, one row each with its state and switch, and the apps that can be added. A search looks
/// through both.
/// </summary>
public partial class Connectors : LiveComponentBase
{
    private const string ConnectedView = "connected";
    private const string AddView = "add";
    private const string SearchId = "connectors-search";
    private const int MaxQuery = 100;

    private IReadOnlyList<ConnectorRow> _rows = [];
    private string _query = string.Empty;
    private bool _hasKey = true;
    private bool _loaded;
    private bool _busy;
    private string? _error;

    /// <summary>Which view, kept in the address so Back and a link lead to it.</summary>
    [SupplyParameterFromQuery(Name = "view")]
    public string? View { get; set; }

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ILogger<Connectors> Logger { get; set; } = default!;

    private IReadOnlyList<ConnectorManifest> ToAdd => [.. Connect.Catalog.Manifests.Where(manifest => _rows.All(row => row.Connector.Slug != manifest.Id))];

    private bool Searching => !string.IsNullOrWhiteSpace(_query);

    /// <summary>Without a choice in the address the page opens on what is connected, or, while nothing is, on what could be.</summary>
    private bool ShowAdd => View is null ? _rows.Count == 0 : string.Equals(View, AddView, StringComparison.OrdinalIgnoreCase);

    private IReadOnlyList<WmTab> ViewTabs => [new(ConnectedView, $"Connected ({_rows.Count})"), new(AddView, $"Add an app ({ToAdd.Count})")];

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

    private void ShowView(string view)
    {
        _query = string.Empty;
        Nav.NavigateTo(view == AddView ? ConnectorLinks.Add : $"{ConnectorLinks.All}?view={ConnectedView}");
    }

    private async Task ClearSearchAsync()
    {
        _query = string.Empty;
        try
        {
            // The button leaves the page with the empty result; the owner goes on where they searched.
            await Js.InvokeVoidAsync("waymark.focusById", Cancel, SearchId);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The search field could not be focused");
        }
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
