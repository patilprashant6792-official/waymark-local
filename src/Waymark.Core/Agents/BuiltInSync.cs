namespace Waymark.Core.Agents;

/// <summary>What start-up does with one built-in agent.</summary>
public enum BuiltInChange
{
    /// <summary>Not saved yet: create it, switched off.</summary>
    Create,

    /// <summary>What the manifest owns changed (or it was retired and ships again): replace those fields, keep the owner's dials.</summary>
    Update,

    Unchanged,

    /// <summary>No longer shipped: switch it off and mark it retired. Its tasks and history stay.</summary>
    Retire,

    /// <summary>One of the owner's own agents already has this name: the built-in is skipped and the Agents page says why.</summary>
    Conflict,
}

public sealed record BuiltInAgentPlan(BuiltInChange Change, string Id, long? AgentId, BuiltInAgentManifest? Manifest, string? Reason = null);

public enum BuiltInJobChange
{
    Create,
    Update,
    Delete,
}

public sealed record BuiltInJobPlan(BuiltInJobChange Change, long? JobId, AgentJobSettings? Settings);

/// <summary>
/// Decides how the saved agents follow the catalog. Pure: the host applies the plan. The manifest's fields replace the saved ones; the owner's
/// dials (on or off, model, budget, workspaces, approvals, and each job's on or off) are always kept.
/// </summary>
public static class BuiltInSync
{
    public static IReadOnlyList<BuiltInAgentPlan> PlanAgents(BuiltInCatalog catalog, IReadOnlyList<AgentDefinition> saved)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(saved);
        if (!catalog.IsValid)
        {
            return [];
        }

        var builtIns = saved.Where(agent => agent.BuiltIn is not null).ToDictionary(agent => agent.BuiltIn!.Id, StringComparer.OrdinalIgnoreCase);
        var nameOf = saved.ToDictionary(agent => agent.Id, agent => agent.Name);
        var plans = new List<BuiltInAgentPlan>();
        foreach (var manifest in catalog.Agents)
        {
            var id = manifest.Id.Trim().ToLowerInvariant();
            if (builtIns.TryGetValue(id, out var existing))
            {
                plans.Add(new BuiltInAgentPlan(NeedsUpdate(manifest, existing, nameOf) ? BuiltInChange.Update : BuiltInChange.Unchanged, id, existing.Id, manifest));
            }
            else if (saved.FirstOrDefault(agent => agent.BuiltIn is null && string.Equals(agent.Name, id, StringComparison.OrdinalIgnoreCase)) is { } own)
            {
                plans.Add(new BuiltInAgentPlan(BuiltInChange.Conflict, id, own.Id, manifest, $"One of your own agents is already named '{own.Name}'. Rename it to get the built-in {id}."));
            }
            else
            {
                plans.Add(new BuiltInAgentPlan(BuiltInChange.Create, id, null, manifest));
            }
        }

        foreach (var (id, existing) in builtIns)
        {
            if (catalog.Find(id) is null && !existing.BuiltIn!.Retired)
            {
                plans.Add(new BuiltInAgentPlan(BuiltInChange.Retire, id, existing.Id, null));
            }
        }

        return plans;
    }

    /// <summary>True when a saved built-in no longer matches its manifest: another version, retired, or any field the manifest owns.</summary>
    public static bool NeedsUpdate(BuiltInAgentManifest manifest, AgentDefinition existing, IReadOnlyDictionary<long, string> nameOf)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(nameOf);
        if (existing.BuiltIn is not { } info || info.Retired || info.Version != manifest.Version)
        {
            return true;
        }

        var desired = BuiltInAgents.ToSettings(manifest, BuiltInAgents.DialsOf(existing.Settings), existing.Settings.Delegates);
        if (BuiltInAgents.OwnedChanges(existing.Settings, desired).Count > 0)
        {
            return true;
        }

        var calls = existing.Settings.Delegates.Select(id => nameOf.GetValueOrDefault(id)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return !calls.SetEquals((manifest.Calls ?? []).Select(call => call.Trim()));
    }

    /// <summary>The ids of the agents a manifest calls, from their names; a name not saved (yet) is left out.</summary>
    public static IReadOnlyList<long> ResolveCalls(BuiltInAgentManifest manifest, Func<string, long?> idOf)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(idOf);
        return [.. (manifest.Calls ?? []).Select(call => idOf(call.Trim().ToLowerInvariant())).OfType<long>().Distinct().Order()];
    }

    /// <summary>
    /// How one built-in agent's jobs follow its manifest. Jobs are matched by name. A new job is created as the manifest says (on or off); a
    /// changed one keeps the owner's on or off and time zone; a built-in job the manifest no longer has is deleted. The owner's own jobs on a
    /// built-in agent are left alone.
    /// </summary>
    public static IReadOnlyList<BuiltInJobPlan> PlanJobs(BuiltInAgentManifest manifest, IReadOnlyList<AgentJob> agentJobs, string timeZone, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(agentJobs);
        var builtIn = agentJobs.Where(job => job.BuiltIn).ToList();
        var plans = new List<BuiltInJobPlan>();
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in manifest.Jobs ?? [])
        {
            AgentJobRules.Normalize(BuiltInCatalogReader.ToJobSettings(job, timeZone), [], now, out var desired);
            wanted.Add(desired.Name);
            var existing = builtIn.FirstOrDefault(saved => string.Equals(saved.Settings.Name, desired.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                plans.Add(new BuiltInJobPlan(BuiltInJobChange.Create, null, desired));
                continue;
            }

            var kept = desired with { Enabled = existing.Settings.Enabled, TimeZone = existing.Settings.TimeZone };
            if (kept != existing.Settings)
            {
                plans.Add(new BuiltInJobPlan(BuiltInJobChange.Update, existing.Id, kept));
            }
        }

        foreach (var stale in builtIn.Where(job => !wanted.Contains(job.Settings.Name)))
        {
            plans.Add(new BuiltInJobPlan(BuiltInJobChange.Delete, stale.Id, null));
        }

        return plans;
    }
}

/// <summary>A built-in agent that one trigger may wake, with what decides whether it does: switched on, its workspaces, the trigger.</summary>
public sealed record BuiltInTriggerTarget(long AgentId, string AgentName, bool Enabled, IReadOnlyList<string> Workspaces, BuiltInTrigger Trigger);

/// <summary>
/// Which built-in agents an event wakes, and with what task. Pure. A task is queued at job priority with a dedupe key per trigger and workspace,
/// so one never waits behind another for the same workspace, and not again within the trigger's cooldown.
/// </summary>
public static class BuiltInTriggerRules
{
    public static string DedupeKey(string kind, string workspace) =>
        "trigger:" + kind + ":" + (workspace ?? string.Empty).Trim().ToLowerInvariant();

    public static string CooldownKey(long agentId, string kind, string workspace) =>
        agentId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + DedupeKey(kind, workspace);

    public static IReadOnlyList<NewAgentTask> Match(string kind, string workspace, IEnumerable<BuiltInTriggerTarget> targets, Func<string, DateTimeOffset?> lastQueued, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(lastQueued);
        var tasks = new List<NewAgentTask>();
        foreach (var target in targets)
        {
            if (!target.Enabled
                || !string.Equals(target.Trigger.On, kind, StringComparison.Ordinal)
                || !AgentRules.AllowsWorkspace(target.Workspaces, workspace))
            {
                continue;
            }

            if (lastQueued(CooldownKey(target.AgentId, kind, workspace)) is { } last && now - last < TimeSpan.FromMinutes(target.Trigger.CooldownMinutes))
            {
                continue;
            }

            var prompt = target.Trigger.Prompt.Replace(BuiltInAgents.WorkspacePlaceholder, workspace, StringComparison.Ordinal);
            tasks.Add(new NewAgentTask(target.AgentId, prompt, workspace, AgentTaskSources.Event, DedupeKey(kind, workspace), AgentPriorities.Job));
        }

        return tasks;
    }
}
