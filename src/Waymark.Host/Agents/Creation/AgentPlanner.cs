using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Host.Connectors;

namespace Waymark.Host.Agents;

/// <summary>One agent of a call, checked: the plan, or everything that is wrong with it.</summary>
public sealed record AgentPlanResult(AgentPlan? Plan, IReadOnlyList<string> Errors);

/// <summary>
/// Turns what a caller of the agents tool describes into a complete plan, and checks a stored plan again before it is carried out. An agent that makes
/// another can never give it more than it has itself: tools, workspaces, agents to call and access to an app.
/// </summary>
public sealed class AgentPlanner(IAgentStore agents, IConnectorStore connectors, IWorkspaceStore workspaces, IToolRegistry registry, IAgentProviders providers)
{
    private const string DefaultProvider = "anthropic";

    /// <param name="maker">The agent that asks; null when an MCP client does.</param>
    /// <param name="grant">What that agent may use in the task it works on.</param>
    public async Task<AgentPlanResult> PlanCreateAsync(AgentSpec spec, AgentCreationPolicy policy, AgentDefinition? maker, AgentGrant? grant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(policy);
        var errors = CommonErrors(spec);
        var all = await agents.ListAsync(ct).ConfigureAwait(false);
        var temporary = LifetimeOf(spec, errors);
        var minutes = MinutesOf(spec, policy, temporary, errors);
        var name = NameOf(spec, temporary, all, errors);
        var description = (spec.Description ?? string.Empty).Trim();
        if (description.Length == 0)
        {
            errors.Add("description: say in one line what the agent is for.");
        }

        var model = ModelOf(spec.Model, policy, errors);
        var kind = KindOf(spec.Kind, errors) ?? AgentKind.Conversation;
        if (spec.Prompt is not null && AgentRules.PromptError(spec.Prompt) is { } promptError)
        {
            errors.Add("prompt: " + promptError);
        }

        // A temporary agent spends from the budget all of them share; one that stays has its own.
        var limits = temporary ? AgentRules.DefaultLimits with { DailyTokenBudget = 0 } : AgentRules.DefaultLimits;
        var draft = new AgentSettings(
            name, description, (providers.Find(DefaultProvider) ?? providers.All.FirstOrDefault())?.Id ?? string.Empty, model, spec.Instructions ?? string.Empty,
            [], [], AgentApprovalMode.Ask, limits, [], true, kind);
        var plan = new AgentPlan(draft, temporary ? minutes : null, Prompt: spec.Prompt?.Trim());
        plan = string.IsNullOrWhiteSpace(spec.Connector)
            ? await ForWorkspacesAsync(plan, spec, all, maker, grant, errors, ct).ConfigureAwait(false)
            : await ForConnectorAsync(plan, spec, all, maker, errors, ct).ConfigureAwait(false);

        // Checked with one real tool for an app's agent, because an agent without tools is an error for every other kind.
        var checkedSettings = plan.ConnectorId is null ? plan.Settings : plan.Settings with { Tools = [AgentPrompt.AgentToolName] };

        // The name was checked above, in the words of the tool's field.
        errors.AddRange(AgentRules.Normalize(checkedSettings, out var clean).Where(error => !error.StartsWith("The name", StringComparison.Ordinal)));
        return errors.Count > 0
            ? new AgentPlanResult(null, [.. errors.Distinct(StringComparer.Ordinal)])
            : new AgentPlanResult(plan with { Settings = plan.ConnectorId is null ? clean : clean with { Tools = [] } }, []);
    }

    public async Task<AgentPlanResult> PlanUpdateAsync(AgentDefinition target, AgentSpec spec, AgentCreationPolicy policy, AgentDefinition? maker, AgentGrant? grant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(policy);
        var errors = CommonErrors(spec);
        var fixedFields = new (string Field, bool Set)[]
        {
            ("name", spec.Name is not null), ("lifetime", spec.Lifetime is not null), ("minutes", spec.Minutes is not null),
            ("connector", spec.Connector is not null), ("access", spec.Access is not null), ("prompt", spec.Prompt is not null),
        }.Where(field => field.Set).Select(field => field.Field).ToList();
        if (fixedFields.Count > 0)
        {
            errors.Add($"{string.Join(", ", fixedFields)} cannot be changed with update: the owner does that on the agent's page. Give it work with action run.");
        }

        // Waymark keeps its own agents, and an app's main agent, as they are shipped.
        var modelOnly = target.IsBuiltIn || target.IsConnectorMain;
        var refused = new (string Field, bool Set)[]
        {
            ("description", modelOnly && spec.Description is not null), ("instructions", modelOnly && spec.Instructions is not null),
            ("tools", (modelOnly || target.IsConnector) && (spec.Tools is not null || spec.Preset is not null)), ("workspaces", (modelOnly || target.IsConnector) && spec.Workspaces is not null),
            ("mayCall", (modelOnly || target.IsConnector) && spec.MayCall is not null), ("kind", (modelOnly || target.IsConnector) && spec.Kind is not null),
        }.Where(field => field.Set).Select(field => field.Field).ToList();
        if (refused.Count > 0)
        {
            errors.Add($"{target.Name} {(target.IsBuiltIn ? "comes with Waymark" : "works in a connected app")}, so its {string.Join(", ", refused)} cannot be changed. {(modelOnly ? "Only its model can." : "Its description, instructions and model can.")}");
        }

        var all = await agents.ListAsync(ct).ConfigureAwait(false);
        var after = target.Settings;
        if (spec.Description is { } description)
        {
            after = after with { Description = description.Trim() };
            if (after.Description.Length == 0)
            {
                errors.Add("description: say in one line what the agent is for.");
            }
        }

        if (spec.Instructions is { } instructions)
        {
            after = after with { Instructions = instructions.Trim() };
        }

        if (spec.Model is not null)
        {
            after = after with { Model = ModelOf(spec.Model, policy, errors) };
        }

        if (KindOf(spec.Kind, errors) is { } kind)
        {
            after = after with { Kind = kind };
        }

        if (refused.Count == 0 && !target.IsConnector && !modelOnly)
        {
            if (spec.MayCall is not null)
            {
                after = after with { Delegates = DelegatesOf(spec.MayCall, all, maker, target.Id, errors) };
            }

            if (spec.Tools is not null || spec.Preset is not null)
            {
                after = after with { Tools = ToolsOf(spec, grant, errors) };
            }

            if (after.Delegates.Count > 0 && !after.Tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal))
            {
                after = after with { Tools = [.. after.Tools, AgentPrompt.AgentToolName] };
            }

            if (spec.Workspaces is not null)
            {
                after = after with { Workspaces = await WorkspacesOfAsync(spec.Workspaces, grant, errors, ct).ConfigureAwait(false) };
            }
        }

        errors.AddRange(CleanOf(target, after, out var clean));

        // Settings saved before a rule changed can differ from their clean form without anybody asking for that.
        _ = CleanOf(target, target.Settings, out var now);
        if (errors.Count == 0 && AgentCreationRules.SameWork(now, clean))
        {
            errors.Add($"This changes nothing: {target.Name} already is like that.");
        }

        return errors.Count > 0
            ? new AgentPlanResult(null, [.. errors.Distinct(StringComparer.Ordinal)])
            : new AgentPlanResult(new AgentPlan(clean, ConnectorId: target.ConnectorId, Access: target.Access, CanChange: AgentCreationRules.CanChange(clean.Tools, registry.Tools), TargetId: target.Id, Before: target.Settings), []);
    }

    /// <summary>What no longer holds of a plan the owner approves now, some time after it was made: a workspace switched off, an app disconnected, an agent deleted.</summary>
    public async Task<IReadOnlyList<string>> RecheckAsync(AgentPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var errors = new List<string>();
        var settings = plan.Settings;
        var known = registry.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        if (settings.Tools.Where(tool => !known.Contains(tool)).ToList() is { Count: > 0 } gone)
        {
            errors.Add($"{settings.Name}: these tools no longer exist: {string.Join(", ", gone)}.");
        }

        foreach (var name in settings.Workspaces)
        {
            if (await workspaces.GetByNameAsync(name, ct).ConfigureAwait(false) is not { Enabled: true })
            {
                errors.Add($"{settings.Name}: the workspace '{name}' is no longer there or is switched off.");
            }
        }

        var all = (await agents.ListAsync(ct).ConfigureAwait(false)).Select(agent => agent.Id).ToHashSet();
        if (settings.Delegates.Any(id => !all.Contains(id)))
        {
            errors.Add($"{settings.Name}: an agent it should hand work to no longer exists.");
        }

        if (plan is { TargetId: null, ConnectorId: { } connectorId } && await connectors.GetAsync(connectorId, ct).ConfigureAwait(false) is not { State: not ConnectorState.Disconnected })
        {
            errors.Add($"{settings.Name}: {plan.ConnectorName} is no longer connected.");
        }

        return errors;
    }

    /// <summary>The tools of its app a new agent starts with; null for an agent of no app.</summary>
    public async Task<IReadOnlyList<ConnectorTool>?> ConnectorToolsAsync(AgentPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.ConnectorId is not { } connectorId)
        {
            return null;
        }

        var main = (await agents.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(agent => agent.ConnectorId == connectorId && agent.IsConnectorMain)
            ?? throw new AgentCreationException($"{plan.ConnectorName} is no longer connected.");
        return ConnectorRules.FirstChoices(await connectors.ListToolsAsync(main.Id, ct).ConfigureAwait(false), plan.Access);
    }

    private async Task<AgentPlan> ForWorkspacesAsync(
        AgentPlan plan, AgentSpec spec, IReadOnlyList<AgentDefinition> all, AgentDefinition? maker, AgentGrant? grant, List<string> errors, CancellationToken ct)
    {
        if (spec.Access is not null)
        {
            errors.Add("access goes with connector: name the connected app, or leave access out.");
        }

        var tools = ToolsOf(spec, grant, errors);
        var delegates = spec.MayCall is null ? [] : DelegatesOf(spec.MayCall, all, maker, null, errors);
        if (delegates.Count > 0 && !tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal))
        {
            tools = [.. tools, AgentPrompt.AgentToolName];
        }

        var where = await WorkspacesOfAsync(spec.Workspaces ?? [], grant, errors, ct).ConfigureAwait(false);
        return plan with
        {
            Settings = plan.Settings with { Tools = tools, Workspaces = where, Delegates = delegates },
            Workspace = where.Count == 1 ? where[0] : null,
            CanChange = AgentCreationRules.CanChange(tools, registry.Tools),
        };
    }

    private async Task<AgentPlan> ForConnectorAsync(AgentPlan plan, AgentSpec spec, IReadOnlyList<AgentDefinition> all, AgentDefinition? maker, List<string> errors, CancellationToken ct)
    {
        if (spec.Tools is not null || spec.Preset is not null || spec.Workspaces is not null || spec.MayCall is not null)
        {
            errors.Add("An agent of a connected app has that app's tools and nothing else: leave out tools, preset, workspaces and mayCall.");
        }

        ConnectorAccess? access = (spec.Access ?? "look").Trim().ToLowerInvariant() switch
        {
            "look" => ConnectorAccess.Look,
            "change" => ConnectorAccess.Change,
            _ => null,
        };
        if (access is null)
        {
            errors.Add("access is 'look' or 'change'.");
        }

        var wanted = spec.Connector!.Trim();
        var open = (await connectors.ListAsync(ct).ConfigureAwait(false)).Where(connector => connector.State != ConnectorState.Disconnected).ToList();
        var found = open.FirstOrDefault(connector => string.Equals(connector.Slug, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(connector.Name, wanted, StringComparison.OrdinalIgnoreCase));
        var main = found is null ? null : all.FirstOrDefault(agent => agent.ConnectorId == found.Id && agent.IsConnectorMain);
        if (found is null || main is null)
        {
            errors.Add($"connector: there is no connected app '{wanted}'. {(open.Count == 0 ? "The owner connects apps on the Connectors page." : "Connected: " + string.Join(", ", open.Select(connector => connector.Name)) + ".")}");
            return plan;
        }

        if (all.Count(agent => agent.ConnectorId == found.Id) >= ConnectorAdminService.MaxAgents)
        {
            errors.Add($"{found.Name} already has {ConnectorAdminService.MaxAgents} agents, the most an app can have.");
        }

        if (maker is not null && !all.Any(agent => agent.ConnectorId == found.Id && AgentDelegation.MayCall(maker, agent) && agent.Access >= (access ?? ConnectorAccess.Look)))
        {
            errors.Add($"You may make an agent for {found.Name} only when you may already call one there that may do as much.");
        }

        return plan with
        {
            Settings = plan.Settings with { Provider = main.Settings.Provider },
            ConnectorId = found.Id,
            ConnectorName = found.Name,
            Access = access ?? ConnectorAccess.Look,
            CanChange = access == ConnectorAccess.Change,
        };
    }

    // An app's agent has no Waymark tool, which would be an error for every other kind: checked with one, saved with its own.
    private static IReadOnlyList<string> CleanOf(AgentDefinition target, AgentSettings settings, out AgentSettings clean)
    {
        var errors = AgentRules.Normalize(target.IsConnector ? settings with { Tools = [AgentPrompt.AgentToolName] } : settings, out clean);
        clean = target.IsConnector ? clean with { Tools = target.Settings.Tools } : clean;
        return errors;
    }

    private static List<string> CommonErrors(AgentSpec spec)
    {
        var errors = new List<string>();
        if (spec.Unknown is { Count: > 0 } unknown)
        {
            errors.Add($"There is no field {string.Join(", ", unknown.Keys.Select(key => $"'{key}'"))}. Budgets, limits and approvals are the owner's to set.");
        }

        if (AgentCreationRules.MarkedField(spec) is { } marked)
        {
            errors.Add($"{marked} holds a [redacted:...] marker, which stands for a hidden secret. Leave the secret out and say where the agent finds it.");
        }

        return errors;
    }

    private static bool LifetimeOf(AgentSpec spec, List<string> errors)
    {
        switch ((spec.Lifetime ?? "temporary").Trim().ToLowerInvariant())
        {
            case "temporary":
                return true;
            case "permanent":
                return false;
            default:
                errors.Add("lifetime is 'temporary' or 'permanent'.");
                return true;
        }
    }

    private static int MinutesOf(AgentSpec spec, AgentCreationPolicy policy, bool temporary, List<string> errors)
    {
        if (spec.Minutes is not { } minutes)
        {
            return policy.IdleMinutes;
        }

        if (!temporary)
        {
            errors.Add("minutes goes with a temporary agent: leave it out for a permanent one.");
        }
        else if (minutes < AgentCreationRules.MinIdleMinutes || minutes > policy.IdleMinutes)
        {
            errors.Add($"minutes is {AgentCreationRules.MinIdleMinutes} to {policy.IdleMinutes}, the owner's limit.");
        }

        return minutes;
    }

    private static string NameOf(AgentSpec spec, bool temporary, IReadOnlyList<AgentDefinition> all, List<string> errors)
    {
        var asked = (spec.Name ?? string.Empty).Trim().ToLowerInvariant();
        if (!AgentRules.IsValidName(asked))
        {
            errors.Add($"name must be 2 to {AgentRules.MaxNameLength} lower-case letters, digits or single hyphens, such as {AgentRules.NameExample}.");
            return asked;
        }

        if (BuiltInAgents.IsReservedName(AgentCreationRules.WithoutPrefix(asked)))
        {
            errors.Add($"Names starting with '{BuiltInAgents.NamePrefix}' are kept for Waymark. Pick another name.");
            return asked;
        }

        bool Taken(string name) => all.Any(agent => string.Equals(agent.Name, name, StringComparison.OrdinalIgnoreCase));
        if (temporary)
        {
            return AgentCreationRules.TemporaryName(asked, Taken);
        }

        if (AgentCreationRules.IsTemporaryName(asked))
        {
            errors.Add($"Names starting with '{AgentCreationRules.TemporaryPrefix}' are kept for temporary agents. Pick another name.");
        }
        else if (Taken(asked))
        {
            errors.Add($"An agent named '{asked}' already exists. Give it work with action run, or pick another name.");
        }

        return asked;
    }

    private static string ModelOf(string? asked, AgentCreationPolicy policy, List<string> errors)
    {
        if (AgentCreationRules.ModelOf(asked, policy.Models) is { } model)
        {
            return model;
        }

        errors.Add($"model: the owner allows {string.Join(", ", policy.Models)}.");
        return policy.Models.Count > 0 ? policy.Models[0] : string.Empty;
    }

    private static AgentKind? KindOf(string? asked, List<string> errors)
    {
        switch (asked?.Trim().ToLowerInvariant())
        {
            case null or "":
                return null;
            case "conversation":
                return AgentKind.Conversation;
            case "task":
                return AgentKind.Task;
            default:
                errors.Add("kind is 'conversation' or 'task'.");
                return null;
        }
    }

    private IReadOnlyList<string> ToolsOf(AgentSpec spec, AgentGrant? grant, List<string> errors)
    {
        var preset = string.IsNullOrWhiteSpace(spec.Preset) ? spec.Tools is { Count: > 0 } ? null : AgentToolProfiles.Reader : spec.Preset.Trim().ToLowerInvariant();
        if (preset is not null && AgentToolProfiles.All.All(profile => profile.Id != preset))
        {
            errors.Add($"preset is one of: {string.Join(", ", AgentToolProfiles.All.Select(profile => profile.Id))}.");
            preset = null;
        }

        var named = (spec.Tools ?? []).Select(tool => (tool ?? string.Empty).Trim().ToLowerInvariant()).Where(tool => tool.Length > 0).ToList();
        var known = registry.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        if (named.Where(tool => !known.Contains(tool)).ToList() is { Count: > 0 } unknown)
        {
            errors.Add($"tools: these are not Waymark tools: {string.Join(", ", unknown)}.");
        }

        // A preset of a maker with fewer tools is cut to what it has; a tool it names itself and does not have is an error.
        var fromPreset = preset is null ? [] : AgentToolProfiles.Resolve(preset, registry.Tools).Where(tool => grant is null || grant.Tools.Contains(tool));
        if (grant is not null && named.Where(tool => known.Contains(tool) && !grant.Tools.Contains(tool)).ToList() is { Count: > 0 } beyond)
        {
            errors.Add($"tools: you do not have {string.Join(", ", beyond)} yourself, so you cannot give it.");
        }

        return [.. fromPreset.Concat(named.Where(known.Contains)).Where(tool => !AgentToolProfiles.IsWithheld(tool)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private async Task<IReadOnlyList<string>> WorkspacesOfAsync(IReadOnlyList<string> asked, AgentGrant? grant, List<string> errors, CancellationToken ct)
    {
        var names = asked.Select(name => (name ?? string.Empty).Trim()).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0)
        {
            errors.Add("workspaces: name the ones it works in. A created agent never gets every workspace by default.");
            return [];
        }

        var open = (await workspaces.ListAsync(ct).ConfigureAwait(false)).Where(workspace => workspace.Enabled).ToDictionary(workspace => workspace.Name, workspace => workspace.Name, StringComparer.OrdinalIgnoreCase);
        if (names.Where(name => !open.ContainsKey(name)).ToList() is { Count: > 0 } unknown)
        {
            errors.Add($"workspaces: there is no workspace that is switched on named {string.Join(", ", unknown.Select(name => $"'{name}'"))}.");
        }

        if (grant?.Workspaces is { } allowed && names.Where(name => open.ContainsKey(name) && !allowed.Contains(open[name])).ToList() is { Count: > 0 } beyond)
        {
            errors.Add($"workspaces: you do not work in {string.Join(", ", beyond)} yourself, so an agent of yours cannot either.");
        }

        return [.. names.Where(open.ContainsKey).Select(name => open[name])];
    }

    private static IReadOnlyList<long> DelegatesOf(IReadOnlyList<string> asked, IReadOnlyList<AgentDefinition> all, AgentDefinition? maker, long? self, List<string> errors)
    {
        var ids = new List<long>();
        foreach (var name in asked.Select(name => (name ?? string.Empty).Trim()).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var agent = all.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            if (agent is null)
            {
                errors.Add($"mayCall: there is no agent named '{name}'.");
            }
            else if (agent.Id == self)
            {
                errors.Add("mayCall: an agent cannot call itself.");
            }
            else if (maker is not null && !AgentDelegation.MayCall(maker, agent))
            {
                errors.Add($"mayCall: you may not call '{agent.Name}' yourself, so an agent of yours cannot either.");
            }
            else
            {
                ids.Add(agent.Id);
            }
        }

        return ids;
    }
}
