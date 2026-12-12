using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;
using Waymark.Core.Settings;

namespace Waymark.Host.Agents.BuiltIn;

public enum BuiltInTeamState
{
    NotStarted,
    Started,
    Dismissed,
}

/// <summary>The built-in team as the Agents page shows it.</summary>
public sealed record BuiltInTeamView(
    string? Name,
    string? Description,
    string Source,
    bool FromFolder,
    IReadOnlyList<AgentDefinition> Agents,
    BuiltInTeamState State,
    bool KeyReady,
    IReadOnlyList<string> Problems)
{
    /// <summary>The one-click card: there is a team, the owner has neither started nor declined it, a key is ready, and none of it runs yet.</summary>
    public bool OfferStart => Agents.Count > 0 && State == BuiltInTeamState.NotStarted && KeyReady && Agents.All(agent => !agent.Settings.Enabled);
}

public sealed record BuiltInTeamStart(int Enabled, int Queued);

/// <summary>
/// The owner's side of the built-in team: what it is, whether a key is ready, and the one click that starts it (every built-in agent switched
/// on, then each trigger fired once for the workspaces that already call for it), or the choice not to. Nothing runs before that click.
/// </summary>
public sealed class BuiltInTeamService(
    BuiltInAgentCatalogProvider catalogs,
    BuiltInAgentSync sync,
    BuiltInAgentTriggers triggers,
    IAgentStore agents,
    IAgentProviders providers,
    AgentKeyStore keys,
    IConfigStore config,
    IAuditStore audit,
    IEventBus events,
    AgentWorkSignal signal,
    TimeProvider time,
    ILogger<BuiltInTeamService> logger)
{
    private const string Started = "started";
    private const string Dismissed = "dismissed";

    public async Task<BuiltInTeamView> GetAsync(CancellationToken ct)
    {
        var catalog = catalogs.Current;
        var team = (await agents.ListAsync(ct)).Where(agent => agent.BuiltIn is { Retired: false }).ToList();
        var order = catalog.Agents.Select((manifest, index) => (manifest.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index, StringComparer.OrdinalIgnoreCase);
        team = [.. team.OrderBy(agent => order.TryGetValue(agent.BuiltIn!.Id, out var index) ? index : int.MaxValue).ThenBy(agent => agent.Name, StringComparer.Ordinal)];

        var keyReady = false;
        foreach (var provider in team.Select(agent => agent.Settings.Provider).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (providers.Find(provider) is { } found && await keys.GetAsync(found.Id, ct) is not null)
            {
                keyReady = true;
                break;
            }
        }

        var problems = catalog.IsValid ? sync.Last.Problems : catalog.Errors;
        return new BuiltInTeamView(catalog.Team?.Name, catalog.Team?.Description, catalog.Source, catalogs.Folder is not null, team, await StateAsync(ct), keyReady, problems);
    }

    /// <summary>Switches on every built-in agent, remembers the owner's choice, and fires each trigger once for the workspaces that already call for it.</summary>
    public async Task<BuiltInTeamStart> StartAsync(CancellationToken ct)
    {
        var enabled = 0;
        var now = time.GetUtcNow();
        foreach (var agent in (await agents.ListAsync(ct)).Where(agent => agent.BuiltIn is { Retired: false } && !agent.Settings.Enabled))
        {
            if (await agents.SetEnabledAsync(agent.Id, true, AuthDefaults.AdminActor, now, ct))
            {
                enabled++;
            }
        }

        await config.SetAsync(SettingScope.Global, SettingKeys.AgentsBuiltInTeam, JsonSerializer.Serialize(Started), AuthDefaults.AdminActor, ct);
        await AuditAsync("agent.builtin.team.started", $"{enabled} agents switched on", ct);
        await events.PublishAsync(new AgentsChanged(null));
        signal.Notify();

        var queued = await triggers.FireForCurrentStateAsync(ct);
        return new BuiltInTeamStart(enabled, queued);
    }

    /// <summary>Hides the card. The agents stay as they are (switched off), and the owner can still switch any of them on.</summary>
    public async Task DismissAsync(CancellationToken ct)
    {
        await config.SetAsync(SettingScope.Global, SettingKeys.AgentsBuiltInTeam, JsonSerializer.Serialize(Dismissed), AuthDefaults.AdminActor, ct);
        await AuditAsync("agent.builtin.team.dismissed", null, ct);
        await events.PublishAsync(new AgentsChanged(null));
    }

    private async Task<BuiltInTeamState> StateAsync(CancellationToken ct)
    {
        var stored = await config.GetAsync(SettingScope.Global, SettingKeys.AgentsBuiltInTeam, ct);
        string? value = null;
        try
        {
            value = stored is null ? null : JsonSerializer.Deserialize<string>(stored.ValueJson);
        }
        catch (JsonException)
        {
            // An unreadable value counts as not started; the next choice overwrites it.
        }

        return value switch
        {
            Started => BuiltInTeamState.Started,
            Dismissed => BuiltInTeamState.Dismissed,
            _ => BuiltInTeamState.NotStarted,
        };
    }

    private async Task AuditAsync(string action, string? args, CancellationToken ct)
    {
        try
        {
            await audit.AppendAsync(AuditEntries.Create(time, AuditCategory.Config, action, AuthDefaults.AdminActor, "built-in team", AuditOutcome.Ok, args), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the audit row for {Action}", action);
        }
    }
}
