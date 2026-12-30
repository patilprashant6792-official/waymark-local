using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Auth;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>Earlier settings of an agent and the way back to them. Going back is a change like any other, so it can be taken back too.</summary>
public partial class AgentVersions : LiveComponentBase
{
    private readonly Dictionary<string, string> _clients = [];
    private IReadOnlyList<AgentVersion> _versions = [];
    private (long Id, DateTimeOffset At)? _loaded;
    private string? _error;
    private bool _busy;

    [Parameter, EditorRequired]
    public AgentDefinition Agent { get; set; } = default!;

    /// <summary>Every agent, for the names of those it could hand work to.</summary>
    [Parameter]
    public IReadOnlyList<AgentDefinition> All { get; set; } = [];

    [Inject]
    private AgentLife Life { get; set; } = default!;

    [Inject]
    private HomeFactsService Facts { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private ILogger<AgentVersions> Logger { get; set; } = default!;

    protected override async Task OnParametersSetAsync()
    {
        if (_loaded != (Agent.Id, Agent.UpdatedUtc))
        {
            _loaded = (Agent.Id, Agent.UpdatedUtc);
            await LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            var versions = await Life.VersionsAsync(Agent.Id, Cancel);
            foreach (var client in versions.Select(version => version.ChangedBy).Where(by => by != AuthDefaults.AdminActor && AgentRules.NameOf(by) is null).Distinct())
            {
                if (!_clients.ContainsKey(client) && await Facts.ClientNameAsync(client, Cancel) is var name && name != HomeFactsService.UnknownClient)
                {
                    _clients[client] = name;
                }
            }

            _versions = versions;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The versions of agent {AgentId} could not be loaded", Agent.Id);
            _error = "The versions could not be loaded.";
        }
    }

    private string By(AgentVersion version) => version.ChangedBy == AuthDefaults.AdminActor ? "by you" : $"by {AgentRequestView.Who(version.ChangedBy, _clients)}";

    private string WhatChanged(AgentVersion? older, AgentVersion version)
    {
        if (older is null)
        {
            return "the oldest kept";
        }

        var fields = AgentCreationRules.Changes(older.Settings, version.Settings, id => All.FirstOrDefault(agent => agent.Id == id)?.Name).Select(change => change.Field.ToLowerInvariant()).ToList();
        if (older.Settings.Limits != version.Settings.Limits)
        {
            fields.Add("limits");
        }

        return fields.Count == 0 ? "nothing visible" : "changed " + string.Join(", ", fields);
    }

    private async Task RestoreAsync(AgentVersion version)
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Go back to the settings of {DisplayFormat.DateAndClock(version.CreatedUtc)}?",
            "Its instructions, tools, workspaces, model and limits become what they were then. Its name, its work and whether it is on stay as they are.",
            "Go back",
            "The settings it has now are kept as a version, so you can return to them.");
        if (!confirmed)
        {
            return;
        }

        _busy = true;
        _error = null;
        try
        {
            var restored = await Life.RestoreAsync(Agent.Id, version.Id, Cancel);
            if (restored.Saved)
            {
                Snackbar.Add($"{Agent.Name} has its earlier settings again.", Severity.Success);
            }
            else
            {
                _error = string.Join(" ", restored.Errors);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Version {VersionId} of agent {AgentId} could not be restored", version.Id, Agent.Id);
            _error = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }
}
