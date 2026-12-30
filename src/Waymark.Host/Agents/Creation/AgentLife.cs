using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;

namespace Waymark.Host.Agents;

/// <summary>
/// What happens to agents over time: temporary ones end by themselves or are kept by the owner, earlier settings come back, and the owner says which
/// agents may create others.
/// </summary>
public sealed class AgentLife(IAgentStore agents, AgentAdminService admin, IAuditStore audit, IEventBus events, AgentWorkSignal signal, TimeProvider time, ILogger<AgentLife> logger)
{
    /// <summary>Deletes the temporary agents whose idle time is over, with everything they did. Returns how many.</summary>
    public async Task<int> EndIdleAsync(CancellationToken ct)
    {
        var ended = await agents.DeleteIdleAsync(time.GetUtcNow(), ct).ConfigureAwait(false);
        foreach (var (id, name) in ended)
        {
            logger.LogInformation("The temporary agent {Agent} was idle for its whole time and is deleted", name);
            await AuditAsync("agent.ended", AgentRules.ClientIdOf(name), "temporary, idle", "system").ConfigureAwait(false);
            await events.PublishAsync(new AgentsChanged(id)).ConfigureAwait(false);
        }

        return ended.Count;
    }

    /// <summary>Makes a temporary agent stay, under its own name and with its own daily budget; its work and conversations stay with it.</summary>
    public async Task<AgentSaveResult> KeepAsync(long id, string? name, long dailyTokens, CancellationToken ct)
    {
        var wanted = (name ?? string.Empty).Trim().ToLowerInvariant();
        var errors = new List<string>();
        if (!AgentRules.IsValidName(wanted))
        {
            errors.Add($"The name must be 2 to {AgentRules.MaxNameLength} lower-case letters, digits or single hyphens, such as {AgentRules.NameExample}.");
        }
        else if (BuiltInAgents.IsReservedName(wanted) || AgentCreationRules.IsTemporaryName(wanted))
        {
            errors.Add($"Names starting with '{BuiltInAgents.NamePrefix}' or '{AgentCreationRules.TemporaryPrefix}' are kept for other agents. Pick another name.");
        }

        if (dailyTokens is < 0 or > AgentRules.MaxDailyTokenBudget)
        {
            errors.Add("The daily token budget must be 0 (no budget) or a positive number.");
        }

        if (errors.Count > 0)
        {
            return new AgentSaveResult(null, errors);
        }

        if (await agents.KeepAsync(id, wanted, dailyTokens, AuthDefaults.AdminActor, time.GetUtcNow(), ct) is not { } kept)
        {
            var now = await agents.GetAsync(id, ct);
            return new AgentSaveResult(null, [now is null ? "That agent no longer exists: its time was over." : !now.IsTemporary ? $"{now.Name} already stays." : $"An agent named '{wanted}' already exists."]);
        }

        await AuditAsync("agent.kept", kept.ClientId, $"made by {kept.MadeBy}, {dailyTokens} tokens a day", AuthDefaults.AdminActor);
        await events.PublishAsync(new AgentsChanged(id));
        signal.Notify();
        return new AgentSaveResult(kept, []);
    }

    /// <summary>Whether an agent may create agents. Only one that stays and has the agents tool can be given that.</summary>
    public async Task<AgentSaveResult> SetMayCreateAsync(long id, bool allowed, CancellationToken ct)
    {
        var agent = await agents.GetAsync(id, ct);
        if (agent is null)
        {
            return new AgentSaveResult(null, ["That agent no longer exists."]);
        }

        if (allowed && (agent.IsTemporary || !agent.Settings.Tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal)))
        {
            return new AgentSaveResult(null, [agent.IsTemporary ? "A temporary agent never creates agents. Keep it first." : $"{agent.Name} needs the {AgentPrompt.AgentToolName} tool for that: tick it in its settings."]);
        }

        await agents.SetMayCreateAsync(id, allowed, ct);
        await AuditAsync(allowed ? "agent.maker.allowed" : "agent.maker.stopped", agent.ClientId, string.Empty, AuthDefaults.AdminActor);
        await events.PublishAsync(new AgentsChanged(id));
        return new AgentSaveResult(agent with { MayCreate = allowed }, []);
    }

    public Task<IReadOnlyList<AgentVersion>> VersionsAsync(long agentId, CancellationToken ct) => agents.ListVersionsAsync(agentId, ct);

    /// <summary>
    /// Goes back to earlier settings. The name and whether it is on stay as they are; tools and agents that no longer exist are left out. Of Waymark's own
    /// agents and an app's agents only what the owner may set comes back. The settings it has now become a version too, so this can be taken back.
    /// </summary>
    public async Task<AgentSaveResult> RestoreAsync(long agentId, long versionId, CancellationToken ct)
    {
        var agent = await agents.GetAsync(agentId, ct);
        var version = (await agents.ListVersionsAsync(agentId, ct)).FirstOrDefault(candidate => candidate.Id == versionId);
        if (agent is null || version is null)
        {
            return new AgentSaveResult(null, [agent is null ? "That agent no longer exists." : "That version is no longer kept."]);
        }

        var was = version.Settings;
        AgentSettings next;
        if (agent.IsBuiltIn)
        {
            next = agent.Settings with { Model = was.Model, Workspaces = was.Workspaces, ApprovalMode = was.ApprovalMode, Limits = agent.Settings.Limits with { DailyTokenBudget = was.Limits.DailyTokenBudget } };
        }
        else if (agent.IsConnector)
        {
            next = agent.Settings with { Model = was.Model, Limits = was.Limits };
            next = agent.IsConnectorMain ? next : next with { Description = was.Description, Instructions = was.Instructions };
        }
        else
        {
            var tools = admin.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
            var existing = (await agents.ListAsync(ct)).Select(other => other.Id).ToHashSet();
            next = was with
            {
                Name = agent.Name,
                Enabled = agent.Settings.Enabled,
                Tools = [.. was.Tools.Where(tools.Contains)],
                Delegates = [.. was.Delegates.Where(delegateId => existing.Contains(delegateId) && delegateId != agent.Id)],
            };
        }

        // A workspace that is gone is an error, not left out: with none left the agent could work everywhere.
        return await admin.SaveAsync(agentId, next, ct, agent.UpdatedUtc);
    }

    private async Task AuditAsync(string action, string target, string args, string actor)
    {
        try
        {
            await audit.AppendAsync(AuditEntries.Create(time, AuditCategory.Config, action, actor, target, AuditOutcome.Ok, args.Length == 0 ? null : args), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not write the audit row for {Action}", action);
        }
    }
}
