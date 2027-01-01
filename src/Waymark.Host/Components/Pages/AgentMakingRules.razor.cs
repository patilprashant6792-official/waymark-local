using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>What the owner lets Claude do with agents: whether it may create or change them, the limits of temporary ones, and which agents may do it too.</summary>
public partial class AgentMakingRules : LiveComponentBase
{
    private AgentCreationPolicy? _saved;
    private AgentCreationForm? _form;
    private IReadOnlyList<AgentDefinition> _candidates = [];
    private IReadOnlyList<AgentModelInfo> _models = [];
    private IReadOnlyList<string> _errors = [];
    private string? _failure;
    private string? _error;
    private long _spent;
    private int _alive;
    private bool _busy;

    [Inject]
    private AgentCreationSettings Settings { get; set; } = default!;

    [Inject]
    private AgentTemporaryBudget Budget { get; set; } = default!;

    [Inject]
    private AgentLife Life { get; set; } = default!;

    [Inject]
    private IAgentStore Store { get; set; } = default!;

    [Inject]
    private AgentModelCatalog Models { get; set; } = default!;

    [Inject]
    private IAgentProviders Providers { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private ILogger<AgentMakingRules> Logger { get; set; } = default!;

    private static IReadOnlyList<WmOption<AgentCreationMode>> ModeOptions { get; } =
    [
        new(AgentCreationMode.Off, "Off"),
        new(AgentCreationMode.Ask, "Ask me"),
        new(AgentCreationMode.Auto, "Auto"),
    ];

    private static IReadOnlyList<WmOption<bool>> EditOptions { get; } = [new(false, "Off"), new(true, "Ask me")];

    private bool Changed => _saved is not null && _form is not null && _form != AgentCreationForm.From(_saved);

    /// <summary>The models the key can use that are not in the field yet.</summary>
    private IReadOnlyList<AgentModelInfo> Addable => _form is not { } form ? [] : [.. _models.Where(model => !form.ModelIds.Contains(model.Id, StringComparer.Ordinal))];

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync();
        RefreshOn<AgentsChanged>(LoadAsync);
        await LoadModelsAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var policy = await Settings.GetAsync(Cancel);
            var all = await Store.ListAsync(Cancel);
            var today = await Budget.TodayAsync(Cancel);

            // What the owner is typing stays; only an untouched form follows what was saved elsewhere.
            if (_form is null || !Changed)
            {
                _form = AgentCreationForm.From(policy);
            }

            _saved = policy;
            _candidates = [.. all.Where(agent => !agent.IsTemporary && agent.BuiltIn is not { Retired: true } && agent.Settings.Tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal)).OrderBy(agent => agent.Name, StringComparer.Ordinal)];
            _alive = all.Count(agent => agent.IsTemporary);
            _spent = today.Spent;
            _error = null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The rules about creating agents could not be loaded");
            _error = "These rules could not be loaded. The Live page has the details.";
        }
    }

    // The list only helps to fill the field in: without it the ids are typed.
    private async Task LoadModelsAsync()
    {
        try
        {
            _models = (Providers.Find(AgentPlanner.DefaultProvider) ?? Providers.All.FirstOrDefault()) is { } provider ? (await Models.RefreshAsync(provider.Id, false, Cancel)).Models : [];
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The models to choose from could not be loaded");
        }
    }

    private void Undo()
    {
        _form = _saved is null ? null : AgentCreationForm.From(_saved);
        _errors = [];
        _failure = null;
    }

    private Task SaveAsync() =>
        ActAsync(async () =>
        {
            var (policy, errors) = _form!.ToPolicy();
            _errors = policy is null ? errors : await Settings.SaveAsync(policy, Cancel);
            if (policy is not null && _errors.Count == 0)
            {
                _saved = policy;
                _form = AgentCreationForm.From(policy);
                Snackbar.Add("Saved. It holds from the next request on.", Severity.Success);
            }
        });

    private Task AllowAsync(AgentDefinition agent, bool allowed) =>
        ActAsync(async () =>
        {
            var result = await Life.SetMayCreateAsync(agent.Id, allowed, Cancel);
            if (result.Errors.Count > 0)
            {
                Snackbar.Add(string.Join(" ", result.Errors), Severity.Warning);
            }
        });

    private async Task ActAsync(Func<Task> work)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _failure = null;
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The rules about creating agents could not be saved");
            _failure = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }
}
