using Waymark.Core.Agents;
using Waymark.Core.Connectors;

namespace Waymark.Host.Agents;

/// <summary>The second look at a plan: some time passed since it was made, and the owner approves what is true now.</summary>
public sealed partial class AgentPlanner
{
    /// <summary>
    /// What no longer holds of a plan the owner approves now, some time after it was made: a workspace switched off, an app disconnected, an agent
    /// deleted, or something the agent that asked no longer has itself. Of a change only what it adds is checked: the rest the agent has already.
    /// </summary>
    /// <param name="maker">The agent that asked, as it is now; null when an MCP client did.</param>
    public async Task<IReadOnlyList<string>> RecheckAsync(AgentPlan plan, AgentDefinition? maker, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var errors = new List<string>();
        var settings = plan.Settings;
        var tools = settings.Tools.Except(plan.Before?.Tools ?? [], StringComparer.Ordinal).ToList();
        var places = settings.Workspaces.Except(plan.Before?.Workspaces ?? [], StringComparer.OrdinalIgnoreCase).ToList();
        var called = settings.Delegates.Except(plan.Before?.Delegates ?? []).ToList();
        var known = registry.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        if (tools.Where(tool => !known.Contains(tool)).ToList() is { Count: > 0 } gone)
        {
            errors.Add($"{settings.Name}: these tools no longer exist: {string.Join(", ", gone)}.");
        }

        foreach (var name in places)
        {
            if (await workspaces.GetByNameAsync(name, ct).ConfigureAwait(false) is not { Enabled: true })
            {
                errors.Add($"{settings.Name}: the workspace '{name}' is no longer there or is switched off.");
            }
        }

        var all = await agents.ListAsync(ct).ConfigureAwait(false);
        if (called.Any(id => all.All(agent => agent.Id != id)))
        {
            errors.Add($"{settings.Name}: an agent it should hand work to no longer exists.");
        }

        if (plan is { TargetId: null, ConnectorId: { } connectorId } && await connectors.GetAsync(connectorId, ct).ConfigureAwait(false) is not { State: not ConnectorState.Disconnected })
        {
            errors.Add($"{settings.Name}: {plan.ConnectorName} is no longer connected.");
        }

        if (maker is not null)
        {
            errors.AddRange(BeyondMaker(plan, maker, tools, places, called, all));
        }

        return errors;
    }

    // An agent never passes on more than it has, also when it had it at the time it asked.
    private static IEnumerable<string> BeyondMaker(
        AgentPlan plan, AgentDefinition maker, IReadOnlyList<string> tools, IReadOnlyList<string> places, IReadOnlyList<long> called, IReadOnlyList<AgentDefinition> all)
    {
        var name = plan.Settings.Name;
        if (tools.Except(maker.Settings.Tools, StringComparer.Ordinal).ToList() is { Count: > 0 } lost)
        {
            yield return $"{name}: {maker.Name} no longer has {string.Join(", ", lost)} itself, so it cannot give it to another agent.";
        }

        if (places.Where(place => !AgentRules.AllowsWorkspace(maker.Settings.Workspaces, place)).ToList() is { Count: > 0 } outside)
        {
            yield return $"{name}: {maker.Name} no longer works in {string.Join(", ", outside)} itself.";
        }

        if (called.Select(id => all.FirstOrDefault(agent => agent.Id == id)).OfType<AgentDefinition>().Where(agent => !AgentDelegation.MayCall(maker, agent)).Select(agent => agent.Name).ToList() is { Count: > 0 } strangers)
        {
            yield return $"{name}: {maker.Name} may no longer call {string.Join(", ", strangers)} itself.";
        }

        if (plan is { TargetId: null, ConnectorId: { } connectorId } && !MayUseApp(maker, connectorId, plan.Access, all))
        {
            yield return $"{name}: {maker.Name} may no longer use {plan.ConnectorName} that far itself.";
        }
    }

    private static bool MayUseApp(AgentDefinition maker, long connectorId, ConnectorAccess access, IReadOnlyList<AgentDefinition> all) =>
        all.Any(agent => agent.ConnectorId == connectorId && AgentDelegation.MayCall(maker, agent) && agent.Access >= access);

    // Saving would refuse these whatever the change is about, so the owner is not asked for something they could never approve.
    private async Task<IReadOnlyList<string>> NoLongerThereAsync(AgentDefinition target, AgentSettings after, CancellationToken ct)
    {
        if (target.IsConnector)
        {
            return [];
        }

        var errors = new List<string>();
        var known = registry.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        if (after.Tools.Where(tool => !known.Contains(tool)).ToList() is { Count: > 0 } tools)
        {
            errors.Add($"{target.Name} still has tools that no longer exist: {string.Join(", ", tools)}. Pass its whole tools list without them.");
        }

        var there = (await workspaces.ListAsync(ct).ConfigureAwait(false)).Select(workspace => workspace.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (after.Workspaces.Where(name => !there.Contains(name)).ToList() is { Count: > 0 } places)
        {
            errors.Add($"{target.Name} still lists workspaces that no longer exist: {string.Join(", ", places)}. Pass its whole workspaces list without them.");
        }

        return errors;
    }
}
