using System.Globalization;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Components.Shared;

/// <summary>Asks for the name and the budget of a temporary agent the owner keeps. What is refused is said here and the dialog stays open.</summary>
public partial class KeepAgentDialog
{
    private string _name = string.Empty;
    private string _tokens = AgentRules.DefaultLimits.DailyTokenBudget.ToString(CultureInfo.InvariantCulture);
    private IReadOnlyList<string> _errors = [];
    private string? _failure;
    private bool _busy;

    [CascadingParameter]
    private IMudDialogInstance Dialog { get; set; } = default!;

    [Parameter, EditorRequired]
    public AgentDefinition Agent { get; set; } = default!;

    [Inject]
    private AgentLife Life { get; set; } = default!;

    [Inject]
    private ILogger<KeepAgentDialog> Logger { get; set; } = default!;

    /// <summary>Opens the dialog; the agent as it stays, or null when the owner closed it.</summary>
    public static async Task<AgentDefinition?> ShowAsync(IDialogService dialogs, AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(agent);
        var parameters = new DialogParameters<KeepAgentDialog> { { x => x.Agent, agent } };
        var options = new DialogOptions { CloseOnEscapeKey = true, MaxWidth = MaxWidth.Small, FullWidth = true };
        var dialog = await dialogs.ShowAsync<KeepAgentDialog>($"Keep {agent.Name}", parameters, options);
        return await dialog.Result is { Canceled: false, Data: AgentDefinition kept } ? kept : null;
    }

    protected override void OnInitialized() => _name = AgentCreationRules.WithoutPrefix(Agent.Name);

    private async Task KeepAsync()
    {
        if (_busy)
        {
            return;
        }

        if (!long.TryParse(_tokens.Trim(), NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var tokens))
        {
            _errors = ["The daily token budget must be a whole number."];
            return;
        }

        _busy = true;
        _failure = null;
        try
        {
            // The owner's decision must not be lost because the page was closed meanwhile: no page token here.
            var kept = await Life.KeepAsync(Agent.Id, _name, tokens, CancellationToken.None);
            _errors = kept.Errors;
            if (kept.Agent is { } agent)
            {
                Dialog.Close(DialogResult.Ok(agent));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(ex, "The temporary agent {AgentId} could not be kept", Agent.Id);
            _failure = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }
}
