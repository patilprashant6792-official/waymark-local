using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The Setup page's card for the agents' model providers: per provider the API key (save, rotate, remove, last four only) and Test, which asks
/// the provider whether the key works and which models it offers. Every action goes through <see cref="AgentAdminService"/>, which audits it.
/// </summary>
public partial class AgentProvidersCard : LiveComponentBase
{
    private IReadOnlyList<AgentProviderView> _views = [];
    private bool _busy;
    private string? _error;

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentProvidersCard> Logger { get; set; } = default!;

    private (StatusState State, string Text) Overall
    {
        get
        {
            if (_views.Count == 0 || !_views.Any(view => view.Key.Saved))
            {
                return (StatusState.Off, "No key");
            }

            if (_views.Any(view => view.Key.Saved && (view.State.Rejected || view.State.PausedUntil is not null)))
            {
                return (StatusState.Attention, "Needs attention");
            }

            return _views.Any(view => view.State.LastCheck?.Ok == true) ? (StatusState.Healthy, "Ready") : (StatusState.Working, "Saved, not tested");
        }
    }

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        RefreshOn<AgentProviderChanged>(LoadAsync);
    }

    private async Task LoadAsync()
    {
        try
        {
            _views = await Admin.ProvidersAsync(Cancel);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The agent providers could not be loaded");
            _error = "The agent providers could not be loaded.";
        }
    }

    private Task SaveAsync(IAgentModelProvider provider, string key) => RunAsync(async () =>
    {
        await Admin.SaveKeyAsync(provider.Id, key, Cancel);
        Snackbar.Add("Key saved. Test it next.", Severity.Success);
    });

    private async Task<bool?> ClearAsync(IAgentModelProvider provider)
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Remove the {provider.DisplayName} key?",
            "The key is deleted from this computer. Agents that use this provider stop starting tasks until you save a key again; their tasks wait in the queue.",
            "Remove",
            destructive: true);
        if (!confirmed)
        {
            return null;
        }

        return await RunAsync(() => Admin.ClearKeyAsync(provider.Id, Cancel));
    }

    private async Task<bool?> TestAsync(IAgentModelProvider provider)
    {
        ModelKeyCheck? check = null;
        var ran = await RunAsync(async () => check = await Admin.TestKeyAsync(provider.Id, Cancel));
        return ran && check is { Ok: true };
    }

    private async Task<bool> RunAsync(Func<Task> work)
    {
        _busy = true;
        try
        {
            await work();
            _error = null;
            await LoadAsync();
            return true;
        }
        catch (ArgumentException ex)
        {
            _error = ex.Message;
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An agent provider setting could not be changed");
            _error = "The change could not be saved.";
            return false;
        }
        finally
        {
            _busy = false;
        }
    }
}
