using System.Text.Json;
using System.Text.Json.Serialization;

namespace Waymark.Core.Agents;

/// <summary>
/// Built-in agents: agents the author of Waymark defines, versions and ships inside Waymark. Each is described by a manifest (one JSON file per
/// agent, plus team.json), validated here with the same rules Waymark applies to any agent, so an authoring tool that references this assembly
/// cannot produce a manifest Waymark would refuse. The author owns what an agent is (its instructions, tools, the agents it may call, its limits,
/// jobs and triggers); the owner of this computer controls only its dials (see <see cref="BuiltInDials"/>).
/// </summary>
public static class BuiltInAgents
{
    /// <summary>The manifest format this Waymark reads. A manifest with a higher number needs a newer Waymark and is refused.</summary>
    public const int SchemaVersion = 1;

    /// <summary>Every built-in agent's name starts with this; the owner's own agents may not.</summary>
    public const string NamePrefix = "wm-";

    public const string TeamFileName = "team.json";

    public const string ManifestExtension = ".json";

    public const int MinCooldownMinutes = 5;

    public const int MaxCooldownMinutes = 10_080;

    /// <summary>In a trigger's prompt, replaced by the name of the workspace the event happened in.</summary>
    public const string WorkspacePlaceholder = "{workspace}";

    public static bool IsReservedName(string? name) =>
        name is not null && name.TrimStart().StartsWith(NamePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether Waymark's built-in agents may work in a workspace: it is switched on and the owner opted it in. The one rule the queue, the
    /// triggers and the task's grant all apply, so a built-in never works, wakes or reaches into a workspace the owner did not choose.
    /// </summary>
    public static bool WorksIn(Workspaces.Workspace? workspace) => workspace is { Enabled: true, WaymarkAgents: true };

    /// <summary>Why a built-in agent may not work in a workspace, as the queue and the task page say it.</summary>
    public static string NotAllowedMessage(string agentName, string workspace) =>
        $"Waymark agents are off in '{workspace}', so {agentName} does not work there. Allow them on the workspace's page.";

    /// <summary>A built-in agent's task must name the workspace it works in, so the workspace's opt-in can be checked.</summary>
    public static string NoWorkspaceMessage(string agentName) =>
        $"{agentName} is one of Waymark's agents and works in one workspace at a time: name a workspace where Waymark agents are on.";

    /// <summary>
    /// The built-in agents whose work is in no workspace: the one that sorts what agents report, and the one that checks a shell script before the
    /// owner decides. Neither reads code or memory, so no workspace's opt-in is theirs to wait for.
    /// </summary>
    public static bool WorksWithoutWorkspace(string agentName) => WallRules.IsHerald(agentName) || ScriptCheckRules.IsChecker(agentName);

    /// <summary>
    /// The one agent that has no tools and needs none: the script checker judges the text it is handed. Without tools, nothing a script says to it
    /// can become an action.
    /// </summary>
    public static bool WorksWithoutTools(string? agentName) => ScriptCheckRules.IsChecker(agentName);

    /// <summary>
    /// The built-in agents that file nothing on the owner's wall and are not told how to: the one that sorts the wall, and the script checker, whose
    /// answer is read where the owner asked for it. Their runs stay on the trail like any other.
    /// </summary>
    public static bool StaysOffTheWall(string? agentName) => WallRules.IsHerald(agentName) || ScriptCheckRules.IsChecker(agentName);
    /// <summary>The dials a new built-in starts with: switched off, the manifest's model and budget, every workspace, the manifest's approvals.</summary>
    public static BuiltInDials DefaultDials(BuiltInAgentManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return new BuiltInDials(false, (manifest.Model ?? string.Empty).Trim(), (manifest.Limits ?? Fallback).DailyTokenBudget, [], ApprovalOf(manifest.ApprovalMode) ?? AgentApprovalMode.Auto);
    }

    public static BuiltInDials DialsOf(AgentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new BuiltInDials(settings.Enabled, settings.Model, settings.Limits.DailyTokenBudget, settings.Workspaces, settings.ApprovalMode);
    }

    /// <summary>The agent as Waymark saves it: what the manifest owns, with the owner's dials and the resolved ids of the agents it may call.</summary>
    public static AgentSettings ToSettings(BuiltInAgentManifest manifest, BuiltInDials dials, IReadOnlyList<long> delegates)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(dials);
        ArgumentNullException.ThrowIfNull(delegates);
        var limits = manifest.Limits ?? Fallback;
        return new AgentSettings(
            (manifest.Id ?? string.Empty).Trim().ToLowerInvariant(),
            (manifest.Description ?? string.Empty).Trim(),
            (manifest.Provider ?? string.Empty).Trim().ToLowerInvariant(),
            dials.Model,
            (manifest.Instructions ?? string.Empty).Trim(),
            [.. (manifest.Tools ?? []).Select(tool => tool.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            dials.Workspaces,
            dials.ApprovalMode,
            new AgentLimits(limits.MaxTurns, limits.TaskTimeoutSeconds, dials.DailyTokenBudget),
            [.. delegates.Distinct().Order()],
            dials.Enabled,
            KindOf(manifest.Kind) ?? AgentKind.Task,
            (manifest.News ?? string.Empty).Trim());
    }

    /// <summary>
    /// The fields of <paramref name="requested"/> that differ from <paramref name="current"/> but belong to the manifest, in words. Saving a
    /// built-in agent with any of them is refused: only the dials may change.
    /// </summary>
    public static IReadOnlyList<string> OwnedChanges(AgentSettings current, AgentSettings requested)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(requested);
        var changes = new List<string>();
        if (!string.Equals(current.Name, requested.Name, StringComparison.Ordinal)) changes.Add("name");
        if (!string.Equals(current.Description, requested.Description, StringComparison.Ordinal)) changes.Add("description");
        if (!string.Equals(current.Provider, requested.Provider, StringComparison.Ordinal)) changes.Add("provider");
        if (!string.Equals(current.Instructions, requested.Instructions, StringComparison.Ordinal)) changes.Add("instructions");
        if (!string.Equals(current.News, requested.News, StringComparison.Ordinal)) changes.Add("what it tells you about");
        if (!current.Tools.ToHashSet(StringComparer.Ordinal).SetEquals(requested.Tools)) changes.Add("tools");
        if (!current.Delegates.ToHashSet().SetEquals(requested.Delegates)) changes.Add("the agents it may call");
        if (current.Limits.MaxTurns != requested.Limits.MaxTurns) changes.Add("max turns");
        if (current.Limits.TaskTimeoutSeconds != requested.Limits.TaskTimeoutSeconds) changes.Add("the time limit");
        if (current.Kind != requested.Kind) changes.Add("whether it holds conversations");
        return changes;
    }

    /// <summary>A name for the owner's own copy of a built-in agent: its name without the prefix, then -copy, -copy-2 and so on until one is free.</summary>
    public static string CopyName(string builtInName, Func<string, bool> taken)
    {
        ArgumentNullException.ThrowIfNull(builtInName);
        ArgumentNullException.ThrowIfNull(taken);
        var stem = builtInName.StartsWith(NamePrefix, StringComparison.OrdinalIgnoreCase) ? builtInName[NamePrefix.Length..] : builtInName;
        var root = (stem.Length == 0 ? "agent" : stem) + "-copy";
        if (root.Length > AgentRules.MaxNameLength - 3)
        {
            root = root[..(AgentRules.MaxNameLength - 3)].TrimEnd('-');
        }

        var name = root;
        for (var n = 2; taken(name); n++)
        {
            name = root + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return name;
    }

    internal static AgentApprovalMode? ApprovalOf(string? value) => (value ?? "auto").Trim().ToLowerInvariant() switch
    {
        "auto" => AgentApprovalMode.Auto,
        "ask" => AgentApprovalMode.Ask,
        _ => null,
    };

    internal static AgentKind? KindOf(string? value) => (value ?? "task").Trim().ToLowerInvariant() switch
    {
        "task" => AgentKind.Task,
        "conversation" => AgentKind.Conversation,
        _ => null,
    };
    internal static BuiltInLimits Fallback { get; } = new(AgentRules.DefaultLimits.MaxTurns, AgentRules.DefaultLimits.TaskTimeoutSeconds, AgentRules.DefaultLimits.DailyTokenBudget);
}

/// <summary>The events a built-in agent can be woken by, besides its jobs.</summary>
public static class BuiltInTriggerKinds
{
    /// <summary>Memory drift: a workspace's repair queue has open items.</summary>
    public const string MemoryRepairs = "memory.repairs";

    /// <summary>A workspace finished indexing and has no flows yet: a new workspace, ready to be mapped.</summary>
    public const string IndexCompleted = "index.completed";

    /// <summary>
    /// Flows or notes were saved, changed or removed in a workspace, by anyone (the owner, Claude, another agent): new knowledge to place and
    /// spread. An agent is not woken by this while it is running, so its own saves never wake it again.
    /// </summary>
    public const string MemorySaved = "memory.saved";

    public static IReadOnlyList<string> All { get; } = [MemoryRepairs, IndexCompleted, MemorySaved];
}

/// <summary>What the owner of this computer may change on a built-in agent.</summary>
public sealed record BuiltInDials(bool Enabled, string Model, long DailyTokenBudget, IReadOnlyList<string> Workspaces, AgentApprovalMode ApprovalMode);

/// <summary>A built-in agent's limits per task, and the daily token budget it starts with (a dial the owner may change).</summary>
public sealed record BuiltInLimits(int MaxTurns, int TaskTimeoutSeconds, long DailyTokenBudget);

/// <summary>A job a built-in agent ships with: a cron expression (in this computer's time zone) or every N minutes, and whether it starts on.</summary>
public sealed record BuiltInJob(string Name, string? Cron, int? EveryMinutes, string Prompt, bool Enabled = true);

/// <summary>An event that queues a task for the agent: the event kind, the task (with {workspace}), and the least time between two tasks per workspace.</summary>
public sealed record BuiltInTrigger(string On, string Prompt, int CooldownMinutes);

/// <summary>
/// One built-in agent, as its manifest file describes it. Id is also its name and must start with wm-. Kind is task (the default) or conversation.
/// News says what of its work the owner should hear about, and what is routine.
/// </summary>
public sealed record BuiltInAgentManifest(
    int SchemaVersion,
    string Id,
    int Version,
    string Description,
    string Provider,
    string Model,
    string Instructions,
    string? ApprovalMode = null,
    IReadOnlyList<string>? Tools = null,
    IReadOnlyList<string>? Calls = null,
    BuiltInLimits? Limits = null,
    IReadOnlyList<BuiltInJob>? Jobs = null,
    IReadOnlyList<BuiltInTrigger>? Triggers = null,
    string? Kind = null,
    string? News = null);

/// <summary>The team: which built-in agents ship together, in the order the Agents page lists them.</summary>
public sealed record BuiltInTeamManifest(int SchemaVersion, string Name, string Description, IReadOnlyList<string>? Agents = null);

/// <summary>
/// The built-in agents one Waymark carries, read from <paramref name="Source"/> (the build, or a folder in development). A catalog with any error
/// holds no agents: nothing is synced, and the agents already saved stay as they are.
/// </summary>
public sealed record BuiltInCatalog(string Source, BuiltInTeamManifest? Team, IReadOnlyList<BuiltInAgentManifest> Agents, IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;

    public static BuiltInCatalog Empty(string source) => new(source, null, [], []);

    public BuiltInAgentManifest? Find(string id) =>
        Agents.FirstOrDefault(agent => string.Equals(agent.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Reads and checks a set of manifest files. Pure: the caller supplies the files, the tool names this Waymark has, and the time.</summary>
public static class BuiltInCatalogReader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static BuiltInCatalog Read(string source, IReadOnlyCollection<(string FileName, string Json)> files, IReadOnlyCollection<string> knownTools, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(knownTools);
        if (files.Count == 0)
        {
            return BuiltInCatalog.Empty(source);
        }

        var errors = new List<string>();
        BuiltInTeamManifest? team = null;
        var agents = new List<BuiltInAgentManifest>();
        foreach (var (fileName, json) in files.OrderBy(file => file.FileName, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(fileName);
            if (string.Equals(name, BuiltInAgents.TeamFileName, StringComparison.OrdinalIgnoreCase))
            {
                team = Parse<BuiltInTeamManifest>(name, json, errors);
                if (team is not null)
                {
                    CheckSchema(name, team.SchemaVersion, errors);
                }

                continue;
            }

            var agent = Parse<BuiltInAgentManifest>(name, json, errors);
            if (agent is null)
            {
                continue;
            }

            CheckSchema(name, agent.SchemaVersion, errors);
            if (!string.Equals(name, (agent.Id ?? string.Empty).Trim() + BuiltInAgents.ManifestExtension, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{name}: the file must be named after the agent's id ({agent.Id}{BuiltInAgents.ManifestExtension}).");
            }

            agents.Add(agent);
        }

        if (agents.Count > 0 && team is null)
        {
            errors.Add($"{BuiltInAgents.TeamFileName} is missing: it lists the agents that ship together.");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in agents)
        {
            if (!ids.Add((agent.Id ?? string.Empty).Trim()))
            {
                errors.Add($"{agent.Id}: two manifests use this id.");
            }
        }

        var tools = new HashSet<string>(knownTools, StringComparer.Ordinal);
        foreach (var agent in agents)
        {
            CheckAgent(agent, ids, tools, now, errors);
        }

        if (team is not null)
        {
            CheckTeam(team, ids, errors);
        }

        return errors.Count > 0
            ? new BuiltInCatalog(source, null, [], errors)
            : new BuiltInCatalog(source, team, [.. OrderByTeam(agents, team)], []);
    }

    private static T? Parse<T>(string name, string json, List<string> errors)
        where T : class
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(json, Options);
            if (value is null)
            {
                errors.Add($"{name}: the file is empty.");
            }

            return value;
        }
        catch (JsonException ex)
        {
            errors.Add($"{name}: {ex.Message}");
            return null;
        }
    }

    private static void CheckSchema(string name, int schemaVersion, List<string> errors)
    {
        if (schemaVersion > BuiltInAgents.SchemaVersion)
        {
            errors.Add($"{name}: schema version {schemaVersion} needs a newer Waymark (this one reads up to {BuiltInAgents.SchemaVersion}).");
        }
        else if (schemaVersion < 1)
        {
            errors.Add($"{name}: schemaVersion must be 1 or more.");
        }
    }

    private static void CheckAgent(BuiltInAgentManifest agent, HashSet<string> ids, HashSet<string> tools, DateTimeOffset now, List<string> errors)
    {
        var id = (agent.Id ?? string.Empty).Trim();
        var label = id.Length == 0 ? "(no id)" : id;
        if (!BuiltInAgents.IsReservedName(id) || !AgentRules.IsValidName(id.ToLowerInvariant()))
        {
            errors.Add($"{label}: the id must start with {BuiltInAgents.NamePrefix} and be lower-case words joined by hyphens, such as {BuiltInAgents.NamePrefix}memory-steward.");
        }

        if (agent.Version < 1)
        {
            errors.Add($"{label}: version must be 1 or more.");
        }

        var approval = BuiltInAgents.ApprovalOf(agent.ApprovalMode);
        if (approval is null)
        {
            errors.Add($"{label}: approvalMode must be auto or ask.");
        }

        if (BuiltInAgents.KindOf(agent.Kind) is null)
        {
            errors.Add($"{label}: kind must be task or conversation.");
        }
        var settingsErrors = AgentRules.Normalize(BuiltInAgents.ToSettings(agent, BuiltInAgents.DefaultDials(agent), []), out var clean);
        foreach (var error in settingsErrors)
        {
            errors.Add($"{label}: {error}");
        }

        // The editor shows the time limit in whole minutes; a manifest in seconds that are not would read back changed and block the owner's saves.
        if (agent.Limits is { TaskTimeoutSeconds: var seconds } && seconds % 60 != 0)
        {
            errors.Add($"{label}: limits.taskTimeoutSeconds must be whole minutes (a multiple of 60).");
        }

        foreach (var tool in (agent.Tools ?? []).Select(tool => tool.Trim().ToLowerInvariant()))
        {
            if (AgentToolProfiles.IsWithheld(tool))
            {
                errors.Add($"{label}: '{tool}' is never given to agents.");
            }
            else if (!tools.Contains(tool))
            {
                errors.Add($"{label}: '{tool}' is not a tool this Waymark has.");
            }
        }

        var calls = (agent.Calls ?? []).Select(call => call.Trim()).ToList();
        foreach (var call in calls)
        {
            if (string.Equals(call, id, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{label}: an agent cannot call itself.");
            }
            else if (!ids.Contains(call))
            {
                errors.Add($"{label}: it calls '{call}', which is not one of the built-in agents.");
            }
        }

        if (calls.Count > 0 && !clean.Tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal))
        {
            errors.Add($"{label}: to call other agents it needs the {AgentPrompt.AgentToolName} tool.");
        }

        var jobs = agent.Jobs ?? [];
        if (jobs.Count > AgentJobRules.MaxJobsPerAgent)
        {
            errors.Add($"{label}: at most {AgentJobRules.MaxJobsPerAgent} jobs.");
        }

        var jobNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            foreach (var error in AgentJobRules.Normalize(ToJobSettings(job, AgentJobRules.DefaultTimeZone), [], now, out _))
            {
                errors.Add($"{label}, job {job.Name}: {error}");
            }

            if (!jobNames.Add((job.Name ?? string.Empty).Trim()))
            {
                errors.Add($"{label}: two jobs are named '{job.Name}'.");
            }
        }

        var kinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trigger in agent.Triggers ?? [])
        {
            var on = (trigger.On ?? string.Empty).Trim();
            if (!BuiltInTriggerKinds.All.Contains(on, StringComparer.Ordinal))
            {
                errors.Add($"{label}: '{on}' is not a trigger Waymark knows ({string.Join(", ", BuiltInTriggerKinds.All)}).");
            }
            else if (!kinds.Add(on))
            {
                errors.Add($"{label}: two triggers on {on}.");
            }

            if (AgentRules.PromptError(trigger.Prompt) is { } promptError)
            {
                errors.Add($"{label}, trigger {on}: {promptError}");
            }

            if (trigger.CooldownMinutes is < BuiltInAgents.MinCooldownMinutes or > BuiltInAgents.MaxCooldownMinutes)
            {
                errors.Add($"{label}, trigger {on}: cooldownMinutes must be from {BuiltInAgents.MinCooldownMinutes} to {BuiltInAgents.MaxCooldownMinutes}.");
            }
        }
    }

    private static void CheckTeam(BuiltInTeamManifest team, HashSet<string> ids, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(team.Name))
        {
            errors.Add($"{BuiltInAgents.TeamFileName}: give the team a name.");
        }

        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in (team.Agents ?? []).Select(id => id.Trim()))
        {
            if (!ids.Contains(id))
            {
                errors.Add($"{BuiltInAgents.TeamFileName}: '{id}' has no manifest.");
            }
            else if (!listed.Add(id))
            {
                errors.Add($"{BuiltInAgents.TeamFileName}: '{id}' is listed twice.");
            }
        }

        foreach (var id in ids.Where(id => !listed.Contains(id)))
        {
            errors.Add($"{BuiltInAgents.TeamFileName}: '{id}' has a manifest but is not in the team.");
        }
    }

    private static IEnumerable<BuiltInAgentManifest> OrderByTeam(List<BuiltInAgentManifest> agents, BuiltInTeamManifest? team)
    {
        var order = (team?.Agents ?? []).Select((id, index) => (id.Trim(), index)).ToDictionary(pair => pair.Item1, pair => pair.index, StringComparer.OrdinalIgnoreCase);
        return agents.OrderBy(agent => order.TryGetValue(agent.Id.Trim(), out var index) ? index : int.MaxValue);
    }

    /// <summary>A manifest job as Waymark saves it, in the given time zone, with no workspace of its own (the agent's workspaces apply).</summary>
    public static AgentJobSettings ToJobSettings(BuiltInJob job, string timeZone)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new AgentJobSettings(job.Name ?? string.Empty, job.Cron, job.EveryMinutes, timeZone, job.Prompt ?? string.Empty, null, job.Enabled);
    }
}
