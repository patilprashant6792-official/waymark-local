using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <param name="Waiting">Why this agent's queued tasks do not start now, in words; null when they can.</param>
/// <param name="Brief">The same in a few words, for a card's one line.</param>
/// <param name="Fix">What the owner can do about it.</param>
/// <param name="CostToday">What it cost since the owner's midnight; null where nobody asked for it.</param>
public sealed record AgentOverviewRow(
    AgentDefinition Agent, AgentTaskSummary Summary, string? Waiting, string? Brief = null, AgentHoldFix Fix = AgentHoldFix.None, AgentCost? CostToday = null);

public sealed record AgentProviderView(IAgentModelProvider Provider, AgentKeyInfo Key, AgentProviderState State);

/// <param name="Stale">Refused because the agent was changed since the caller read it.</param>
public sealed record AgentSaveResult(AgentDefinition? Agent, IReadOnlyList<string> Errors, bool Stale = false)
{
    public bool Saved => Agent is not null && Errors.Count == 0;
}

public sealed record AgentJobSaveResult(AgentJob? Job, IReadOnlyList<string> Errors)
{
    public bool Saved => Job is not null && Errors.Count == 0;
}

/// <param name="Job">The first job, when one was asked for.</param>
public sealed record AgentCreateResult(AgentDefinition? Agent, AgentJob? Job, IReadOnlyList<string> Errors)
{
    public bool Created => Agent is not null && Errors.Count == 0;
}

/// <summary>What the name field says while the owner types.</summary>
public enum AgentNameStatus
{
    Empty,
    Invalid,
    Reserved,

    /// <summary>The agent is temporary, and this name lacks the mark of one.</summary>
    NeedsMark,
    Taken,
    Free
}

/// <param name="Above">The tasks above it, the first one handed on by nobody (a job, the owner or a client); empty when nobody handed it on.</param>
/// <param name="Below">The tasks it handed on, oldest first.</param>
/// <param name="MissingParent">The id of a parent that no longer exists (pruned), where the walk stopped.</param>
/// <param name="JobName">The job that started the chain, when a job did and it still exists.</param>
public sealed record AgentTaskChain(IReadOnlyList<AgentTask> Above, AgentTask Task, IReadOnlyList<AgentTask> Below, long? MissingParent, string? JobName);

/// <param name="Thread">Null when the conversation is no longer kept and cannot go on.</param>
public sealed record AgentConversationView(long Id, AgentThread? Thread, IReadOnlyList<AgentTask> Turns);

/// <summary>
/// What the Setup and Agents pages do, in one place: the provider keys (save, test, remove), the agents (create, change, switch, delete), their
/// jobs, work (run now, ask more, cancel) and which calls wait for the owner. Every change is checked, audited and announced on the event bus.
/// </summary>
public sealed partial class AgentAdminService(
    IAgentStore agents,
    IAgentTaskStore tasks,
    IAgentJobStore jobs,
    IAgentQueue queue,
    IAgentProviders providers,
    AgentKeyStore keys,
    AgentProviderHealth health,
    AgentReadiness readiness,
    AgentApprovals approvals,
    AgentRuns runs,
    AgentWorkSignal signal,
    IToolRegistry registry,
    IWorkspaceStore workspaces,
    IAuditStore audit,
    IEventBus events,
    TimeProvider time,
    AgentOptions options,
    ILogger<AgentAdminService> logger,
    AgentModelCatalog? models = null,
    AgentSpending? spending = null)
{
    /// <summary>Every step a transcript can hold (the store stops at this many), so a long run never hides its newest calls.</summary>
    public const int TranscriptLimit = 2_000;

    public AgentOptions Options => options;

    public IReadOnlyList<IAgentModelProvider> Providers => providers.All;

    /// <summary>The tools an agent can be given: every registered tool except the withheld (waymark_guide).</summary>
    public IReadOnlyList<ToolDescriptor> Tools => AgentToolProfiles.Offered(registry.Tools);

    public IReadOnlyList<PendingAgentApproval> PendingApprovals => approvals.List();

    /// <summary>Why no agent can run at all right now, or null.</summary>
    public string? Offline => !options.McpAvailable
        ? "Agents do not run in --stdio mode: there is no MCP listener for them to connect to. Start Waymark normally to use them."
        : !options.Enabled ? "Agents are switched off in configuration (Waymark:Agents:Enabled). Queued tasks wait." : null;

    public AgentSettings NewSettings()
    {
        var provider = providers.Find("anthropic") ?? providers.All.FirstOrDefault();
        return new AgentSettings(
            string.Empty,
            string.Empty,
            provider?.Id ?? string.Empty,
            provider?.DefaultModel ?? string.Empty,
            string.Empty,
            AgentToolProfiles.Resolve(AgentToolProfiles.Memory, registry.Tools),
            [],
            AgentApprovalMode.Auto,
            AgentRules.DefaultLimits,
            [],
            true);
    }

    public async Task<IReadOnlyList<Workspace>> WorkspacesAsync(CancellationToken ct) =>
        [.. (await workspaces.ListAsync(ct)).Where(workspace => workspace.Enabled).OrderBy(workspace => workspace.Name, StringComparer.OrdinalIgnoreCase)];

    public async Task<IReadOnlyList<AgentProviderView>> ProvidersAsync(CancellationToken ct)
    {
        var views = new List<AgentProviderView>();
        foreach (var provider in providers.All)
        {
            views.Add(new AgentProviderView(provider, await keys.GetInfoAsync(provider.Id, ct), health.Get(provider.Id)));
        }

        return views;
    }

    public async Task<IReadOnlyList<AgentOverviewRow>> OverviewAsync(CancellationToken ct)
    {
        var all = await agents.ListAsync(ct);
        var summaries = (await tasks.SummarizeAsync(AgentWorker.StartOfDay(time.GetUtcNow()), ct)).ToDictionary(summary => summary.AgentId);
        var costs = spending is null ? null : (await spending.ListAsync(spending.Today, spending.Today, null, ct)).ToLookup(cost => cost.AgentId);
        var rows = new List<AgentOverviewRow>();
        foreach (var agent in all)
        {
            var row = await RowOfAsync(agent, summaries.GetValueOrDefault(agent.Id), ct);
            rows.Add(costs is null ? row : row with { CostToday = SpendView.Sum(costs[agent.Id]).Cost });
        }

        return rows;
    }

    /// <summary>What agents that are deleted by now spent today, for the day's total.</summary>
    public Task<long> SpentByDeletedAsync(CancellationToken ct) => agents.DeletedTokensAsync(AgentWorker.StartOfDay(time.GetUtcNow()), ct);

    /// <summary>One agent with why its queued work waits, as <see cref="OverviewAsync"/> gives it; null when there is no such agent.</summary>
    public async Task<AgentOverviewRow?> OverviewOfAsync(long agentId, CancellationToken ct) =>
        await agents.GetAsync(agentId, ct) is { } agent
            ? await RowOfAsync(agent, (await tasks.SummarizeAsync(AgentWorker.StartOfDay(time.GetUtcNow()), ct)).FirstOrDefault(summary => summary.AgentId == agentId), ct)
            : null;

    private async Task<AgentOverviewRow> RowOfAsync(AgentDefinition agent, AgentTaskSummary? known, CancellationToken ct)
    {
        var summary = known ?? new AgentTaskSummary(agent.Id, 0, 0, null, null, 0);
        var hold = Offline is null ? await readiness.HoldAsync(agent, summary.TokensToday, ct) : null;
        return new AgentOverviewRow(agent, summary, Offline ?? hold?.Owner, hold?.Brief, hold?.Fix ?? AgentHoldFix.None);
    }

    public Task<AgentDefinition?> GetAsync(long id, CancellationToken ct) => agents.GetAsync(id, ct);

    /// <param name="basedOn">When the agent was last changed as the caller read it; a newer change refuses the save. Null saves whatever happened since.</param>
    /// <param name="actor">Who the change comes from; null: the owner. A change Claude asked for keeps its name, also after the owner approved it.</param>
    public async Task<AgentSaveResult> SaveAsync(long? id, AgentSettings settings, CancellationToken ct, DateTimeOffset? basedOn = null, string? actor = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (id is { } connected && await agents.GetAsync(connected, ct) is { IsConnector: true } app)
        {
            return await SaveConnectorAgentAsync(app, settings, basedOn, actor ?? AuthDefaults.AdminActor, ct);
        }

        var errors = AgentRules.Normalize(settings, out var clean).ToList();
        if (clean.Provider.Length > 0 && providers.Find(clean.Provider) is null)
        {
            errors.Add($"There is no provider '{clean.Provider}'.");
        }

        var known = registry.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var unknownTools = clean.Tools.Where(tool => !known.Contains(tool)).ToList();
        if (unknownTools.Count > 0)
        {
            errors.Add($"These are not Waymark tools: {string.Join(", ", unknownTools)}.");
        }

        // Workspace names are stored as Waymark spells them, so the grant and the prompt match the tools' own names.
        var existing = (await workspaces.ListAsync(ct)).ToDictionary(workspace => workspace.Name, workspace => workspace.Name, StringComparer.OrdinalIgnoreCase);
        var unknownWorkspaces = clean.Workspaces.Where(name => !existing.ContainsKey(name)).ToList();
        if (unknownWorkspaces.Count > 0)
        {
            errors.Add($"There is no workspace named {string.Join(", ", unknownWorkspaces.Select(name => $"'{name}'"))}.");
        }

        // The agents it may call must exist and must not be itself; calling them takes the agents tool.
        var allAgents = (await agents.ListAsync(ct)).ToDictionary(agent => agent.Id);

        // Saved in another tab, or by an update of Waymark, since these fields were read: writing them all would undo that without a word.
        if (id is { } changedId && basedOn is { } read && allAgents.TryGetValue(changedId, out var current) && current.UpdatedUtc != read)
        {
            return new AgentSaveResult(null, ["Its settings were changed somewhere else since you opened them. Those changes are in the fields now, beside yours: check them, then save again."], Stale: true);
        }

        var unknownDelegates = clean.Delegates.Where(delegateId => !allAgents.ContainsKey(delegateId)).ToList();
        if (unknownDelegates.Count > 0)
        {
            errors.Add("Some of the agents it may call no longer exist; pick them again.");
        }

        if (id is { } selfId && clean.Delegates.Contains(selfId))
        {
            errors.Add("An agent cannot call itself.");
        }

        if (clean.Delegates.Count > 0 && !clean.Tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal))
        {
            errors.Add($"To call other agents it needs the {AgentPrompt.AgentToolName} tool: tick it under Tools, or pick the Orchestrator preset.");
        }

        errors.AddRange(BuiltInErrors(id is { } savedId ? allAgents.GetValueOrDefault(savedId) : null, clean));

        if (errors.Count > 0)
        {
            return new AgentSaveResult(null, errors);
        }

        clean = clean with { Workspaces = [.. clean.Workspaces.Select(name => existing[name])] };

        var now = time.GetUtcNow();
        var saved = id is { } existingId
            ? await agents.UpdateAsync(existingId, clean, actor ?? AuthDefaults.AdminActor, now, ct)
            : await agents.CreateAsync(clean, actor ?? AuthDefaults.AdminActor, now, ct);
        if (saved is null)
        {
            var taken = await agents.GetByNameAsync(clean.Name, ct);
            return new AgentSaveResult(null, [taken is not null && taken.Id != id ? $"An agent named '{clean.Name}' already exists." : "That agent no longer exists."]);
        }

        await AuditAsync(id is null ? "agent.created" : "agent.updated", saved.ClientId, $"{saved.Settings.Provider}/{saved.Settings.Model}, {saved.Settings.Tools.Count} tools, {saved.Settings.ApprovalMode.ToString().ToLowerInvariant()}", ct, actor: actor);
        await events.PublishAsync(new AgentsChanged(saved.Id));
        signal.Notify();
        return new AgentSaveResult(saved, []);
    }

    /// <summary>
    /// Saves what the owner may set on an agent of a connected app: its model, its limits and whether it is on, and for one the owner added also its
    /// name, purpose, instructions and what it tells the owner about. A request that changes anything else is refused rather than half applied.
    /// </summary>
    private async Task<AgentSaveResult> SaveConnectorAgentAsync(AgentDefinition agent, AgentSettings requested, DateTimeOffset? basedOn, string actor, CancellationToken ct)
    {
        if (basedOn is { } read && agent.UpdatedUtc != read)
        {
            return new AgentSaveResult(null, ["Its settings were changed somewhere else since you opened them. Those changes are in the fields now, beside yours: check them, then save again."], Stale: true);
        }

        // Checked with one real tool, because an agent without tools is an error for every other kind.
        var next = agent.Settings with { Provider = requested.Provider, Model = requested.Model, Limits = requested.Limits, Enabled = requested.Enabled };
        if (!agent.IsConnectorMain)
        {
            next = next with { Name = requested.Name, Description = requested.Description, Instructions = requested.Instructions, News = requested.News };
        }

        var errors = AgentRules.Normalize(next with { Tools = [AgentPrompt.AgentToolName] }, out var clean).ToList();
        if (clean.Provider.Length > 0 && providers.Find(clean.Provider) is null)
        {
            errors.Add($"There is no provider '{clean.Provider}'.");
        }

        if (!agent.IsConnectorMain && NameError(agent, clean.Name) is { } nameError)
        {
            errors.Add(nameError);
        }

        if (!agent.IsConnectorMain && clean.Description.Length == 0)
        {
            errors.Add("Say in one line what this agent is for: Claude picks between the app's agents by it.");
        }

        // What is left to differ is not the owner's to set here: the tools, the kind and the hand-offs, and for the main agent its name and instructions.
        var kept = BuiltInAgents.OwnedChanges(next, requested);
        if (kept.Count > 0 || requested.ApprovalMode != agent.Settings.ApprovalMode || requested.Workspaces.Count > 0)
        {
            errors.Add($"{agent.Name} belongs to a connected app: change what it may do on the Connectors page.");
        }

        if (errors.Count > 0)
        {
            return new AgentSaveResult(null, errors);
        }

        var saved = await agents.UpdateAsync(agent.Id, clean with { Tools = agent.Settings.Tools }, actor, time.GetUtcNow(), ct);
        if (saved is null)
        {
            var taken = await agents.GetByNameAsync(clean.Name, ct);
            return new AgentSaveResult(null, [taken is not null && taken.Id != agent.Id ? $"An agent named '{clean.Name}' already exists." : "That agent no longer exists."]);
        }

        await AuditAsync("agent.updated", saved.ClientId, $"{saved.Settings.Provider}/{saved.Settings.Model}", ct, actor: actor);
        await events.PublishAsync(new AgentsChanged(saved.Id));
        signal.Notify();
        return new AgentSaveResult(saved, []);
    }

    public async Task<bool> SetEnabledAsync(long id, bool enabled, CancellationToken ct)
    {
        var agent = await agents.GetAsync(id, ct);
        if (agent is null || (enabled && agent.BuiltIn is { Retired: true }) || !await agents.SetEnabledAsync(id, enabled, AuthDefaults.AdminActor, time.GetUtcNow(), ct))
        {
            return false;
        }

        await AuditAsync(enabled ? "agent.enabled" : "agent.disabled", agent.ClientId, null, ct);
        await events.PublishAsync(new AgentsChanged(id));
        signal.Notify();
        return true;
    }

    /// <summary>Stops its running task, then deletes the agent with its tasks and transcripts. Its audit rows stay.</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct)
    {
        // A built-in agent stays: the owner switches it off or duplicates it; Waymark retires it when a release drops it. The main agent of a
        // connected app goes with its connector (ConnectorAdminService.DisconnectAsync); one the owner added to an app can go.
        var agent = await agents.GetAsync(id, ct);
        if (agent is null || agent.IsBuiltIn || agent.IsConnectorMain)
        {
            return false;
        }

        runs.CancelAgent(id);
        if (!await agents.DeleteAsync(id, ct))
        {
            return false;
        }

        // Again, now that it is gone: a task claimed meanwhile had read the agent before its run could be stopped above.
        runs.CancelAgent(id);

        await AuditAsync("agent.deleted", agent.ClientId, null, ct);
        await events.PublishAsync(new AgentsChanged(id));
        await events.PublishAsync(new WallChanged(WallChangeKind.Decided));
        return true;
    }

    /// <param name="dedupeKey">While a task of this agent with the same key waits or runs, no second one is queued: the outcome is a duplicate that names it.</param>
    public async Task<EnqueueOutcome> RunNowAsync(long agentId, string prompt, string? workspace, CancellationToken ct, string? dedupeKey = null)
    {
        var outcome = await queue.EnqueueAsync(new NewAgentTask(agentId, prompt, workspace, AgentTaskSources.Manual, dedupeKey, AgentPriorities.Owner), ct);
        if (outcome.Task is { } task && outcome.Accepted)
        {
            await AuditAsync("agent.task.queued", AgentRules.ClientIdOf(task.AgentName), $"#{task.Id}", ct);
        }

        return outcome;
    }

    /// <summary>
    /// The owner asks more in a conversation, whoever opened it. The queue refuses with the reason when it still works on a turn, is used up or is
    /// no longer kept.
    /// </summary>
    public async Task<EnqueueOutcome> AskAsync(long threadId, string prompt, CancellationToken ct)
    {
        if (await tasks.GetThreadAsync(threadId, ct) is not { } thread)
        {
            return new EnqueueOutcome(EnqueueResult.ConversationClosed, null, $"Conversation {threadId} is no longer kept: conversations are removed {AgentWords.Count(options.ThreadRetentionDays, "day")} after their last use.");
        }

        var outcome = await queue.EnqueueAsync(
            new NewAgentTask(thread.AgentId, prompt, thread.Workspace, AgentTaskSources.Manual, Priority: AgentPriorities.Owner, ThreadId: threadId), ct);
        if (outcome.Task is { } task && outcome.Accepted)
        {
            await AuditAsync("agent.task.queued", AgentRules.ClientIdOf(task.AgentName), $"#{task.Id}, conversation {threadId} turn {task.ThreadTurn}", ct);
        }

        return outcome;
    }

    /// <summary>The conversation a task is a turn of, with all its turns in order; Thread is null when it is no longer kept (its turns still are).</summary>
    public async Task<AgentConversationView?> ConversationAsync(AgentTask task, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.ThreadId is { } threadId ? await ConversationAsync(threadId, ct) : null;
    }

    /// <summary>A conversation with all its turns in order. No turns: there is no such conversation, or they were removed.</summary>
    public async Task<AgentConversationView> ConversationAsync(long threadId, CancellationToken ct)
    {
        var turns = await tasks.ListAsync(new AgentTaskQuery(ThreadId: threadId, Limit: AgentOptions.HighestMaxTurnsPerThread), ct);
        return new AgentConversationView(threadId, await tasks.GetThreadAsync(threadId, ct), [.. turns.OrderBy(turn => turn.ThreadTurn)]);
    }
    /// <summary>
    /// Cancels a task and every open task it handed on (<see cref="IAgentQueue.CancelTreeAsync"/>). Cancelled is false when the task had already
    /// ended or does not exist; HandedOn counts the tasks below it that went with it.
    /// </summary>
    public async Task<AgentCancelOutcome> CancelTaskAsync(long taskId, CancellationToken ct)
    {
        var task = await tasks.GetAsync(taskId, ct);
        if (task is null || task.IsFinished)
        {
            return new AgentCancelOutcome(false, 0);
        }

        var outcome = await queue.CancelTreeAsync(taskId, ct);
        if (outcome.Cancelled || outcome.HandedOn > 0)
        {
            await AuditAsync("agent.task.cancelled", AgentRules.ClientIdOf(task.AgentName), outcome.HandedOn > 0 ? $"#{task.Id} and {outcome.HandedOn} handed on" : $"#{task.Id}", ct);
        }

        return outcome;
    }

    /// <summary>
    /// Creates an agent and, when given, its first job, as one step: both are checked before either is written, and if the job cannot be stored
    /// the new agent is removed again, so the owner never finds half an agent.
    /// </summary>
    public async Task<AgentCreateResult> CreateAsync(AgentSettings settings, AgentJobSettings? firstJob, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (firstJob is not null)
        {
            var jobErrors = await FirstJobErrorsAsync(settings, firstJob, ct);
            if (jobErrors.Count > 0)
            {
                return new AgentCreateResult(null, null, jobErrors);
            }
        }

        var created = await SaveAsync(null, settings, ct);
        if (!created.Saved || created.Agent is not { } agent)
        {
            return new AgentCreateResult(null, null, created.Errors);
        }

        if (firstJob is null)
        {
            return new AgentCreateResult(agent, null, []);
        }

        var job = await SaveJobAsync(agent.Id, null, firstJob, ct);
        if (job.Saved)
        {
            return new AgentCreateResult(agent, job.Job, []);
        }

        logger.LogWarning("The first job of the new agent {Agent} could not be saved; the agent is removed again: {Errors}", agent.Name, string.Join(" ", job.Errors));
        if (await agents.DeleteAsync(agent.Id, ct))
        {
            await AuditAsync("agent.deleted", agent.ClientId, "its first job could not be saved", ct);
            await events.PublishAsync(new AgentsChanged(agent.Id));
        }

        return new AgentCreateResult(null, null, job.Errors);
    }

    /// <summary>Whether a name can be used for a new agent (or kept by the agent <paramref name="exceptId"/>), for the check under the name field.</summary>
    public async Task<AgentNameStatus> NameStatusAsync(string? name, long? exceptId, CancellationToken ct)
    {
        var clean = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (clean.Length == 0)
        {
            return AgentNameStatus.Empty;
        }

        if (!AgentRules.IsValidName(clean))
        {
            return AgentNameStatus.Invalid;
        }

        var taken = await agents.GetByNameAsync(clean, ct);
        if (taken is not null && taken.Id != exceptId)
        {
            return AgentNameStatus.Taken;
        }

        if (exceptId is { } kept && await agents.GetAsync(kept, ct) is { IsTemporary: true })
        {
            return AgentCreationRules.IsTemporaryName(clean) ? AgentNameStatus.Free : AgentNameStatus.NeedsMark;
        }

        return taken is null && (BuiltInAgents.IsReservedName(clean) || AgentCreationRules.IsTemporaryName(clean)) ? AgentNameStatus.Reserved : AgentNameStatus.Free;
    }

    /// <summary>The last few tasks the owner gave this agent, newest first, to give again with one click.</summary>
    public Task<IReadOnlyList<string>> RecentPromptsAsync(long agentId, CancellationToken ct) => tasks.RecentPromptsAsync(agentId, RecentPrompts, ct);

    /// <summary>
    /// Where a task sits: the tasks above it (oldest first, up to the one nobody handed on) and the tasks it handed on. A parent that was pruned
    /// ends the walk: the task page then says it is gone.
    /// </summary>
    public async Task<AgentTaskChain?> ChainAsync(long taskId, CancellationToken ct)
    {
        var task = await tasks.GetAsync(taskId, ct);
        if (task is null)
        {
            return null;
        }

        var above = new List<AgentTask>();
        var seen = new HashSet<long> { task.Id };
        var parentId = task.ParentTaskId;
        long? missingParent = null;
        while (parentId is { } id && above.Count < ChainWalk && seen.Add(id))
        {
            var parent = await tasks.GetAsync(id, ct);
            if (parent is null)
            {
                missingParent = id;
                break;
            }

            above.Insert(0, parent);
            parentId = parent.ParentTaskId;
        }

        var jobName = (above.Count > 0 ? above[0] : task).JobId is { } jobId ? (await jobs.GetAsync(jobId, ct))?.Settings.Name : null;
        return new AgentTaskChain(above, task, await ListChildTasksAsync(taskId, ct), missingParent, jobName);
    }

    private async Task<IReadOnlyList<string>> FirstJobErrorsAsync(AgentSettings settings, AgentJobSettings job, CancellationToken ct)
    {
        // The agent's own rules come later, from SaveAsync; here only what the job needs from it: its workspaces.
        AgentRules.Normalize(settings, out var clean);
        var errors = AgentJobRules.Normalize(job, clean.Workspaces, time.GetUtcNow(), out var cleanJob).ToList();
        if (cleanJob.Workspace is { } named && await workspaces.GetByNameAsync(named, ct) is null)
        {
            errors.Add($"There is no workspace named '{named}'.");
        }

        return errors;
    }

    private const int RecentPrompts = 3;

    /// <summary>Levels walked above a task: past the deepest chain agents may build.</summary>
    private const int ChainWalk = 16;
    private const int FailedLimit = 100;

    public Task<IReadOnlyList<AgentTask>> ListTasksAsync(AgentTaskQuery query, CancellationToken ct) => tasks.ListAsync(query, ct);

    public Task<AgentTask?> GetTaskAsync(long taskId, CancellationToken ct) => tasks.GetAsync(taskId, ct);

    public Task<IReadOnlyList<StoredAgentStep>> ListStepsAsync(long taskId, CancellationToken ct) => tasks.ListStepsAsync(taskId, TranscriptLimit, ct);

    /// <summary>An agent's conversations, the one used last first; those no longer kept too, as their turns can still be read.</summary>
    public Task<IReadOnlyList<AgentConversationSummary>> ListConversationsAsync(long agentId, int limit, CancellationToken ct) => tasks.ListConversationsAsync(agentId, limit, ct);

    /// <summary>What an agent did on its own, one row per job, with today's runs (the owner's day, not UTC's).</summary>
    public Task<IReadOnlyList<AgentRoutine>> ListRoutinesAsync(long agentId, CancellationToken ct) => tasks.ListRoutinesAsync(agentId, Today, ct);

    /// <summary>What every working agent is doing now.</summary>
    public Task<IReadOnlyList<AgentNow>> ListNowAsync(CancellationToken ct) => tasks.ListNowAsync(ct);

    /// <summary>The tasks that failed since local midnight, newest first.</summary>
    public async Task<IReadOnlyList<AgentTask>> ListFailedTodayAsync(CancellationToken ct)
    {
        var failed = await tasks.ListAsync(new AgentTaskQuery(Status: AgentTaskStatus.Failed, Limit: FailedLimit), ct);
        return [.. failed.Where(task => (task.FinishedUtc ?? task.CreatedUtc) >= Today)];
    }

    private DateTimeOffset Today
    {
        get
        {
            var now = time.GetLocalNow();
            return new DateTimeOffset(now.Date, now.Offset);
        }
    }

    public async Task SaveKeyAsync(string provider, string key, CancellationToken ct)
    {
        var found = providers.Find(provider) ?? throw new ArgumentException($"There is no provider '{provider}'.", nameof(provider));
        await keys.SetAsync(found.Id, key, AuthDefaults.AdminActor, ct);
        health.Reset(found.Id);
        models?.Expire(found.Id);
        await AuditAsync("agent.key.saved", found.Id, null, ct);
        await events.PublishAsync(new AgentProviderChanged(found.Id));
        signal.Notify();
    }

    public async Task ClearKeyAsync(string provider, CancellationToken ct)
    {
        var found = providers.Find(provider) ?? throw new ArgumentException($"There is no provider '{provider}'.", nameof(provider));
        await keys.ClearAsync(found.Id, AuthDefaults.AdminActor, ct);
        health.Reset(found.Id);
        models?.Expire(found.Id);
        await AuditAsync("agent.key.cleared", found.Id, null, ct);
        await events.PublishAsync(new AgentProviderChanged(found.Id));
    }

    /// <summary>Checks the saved key with the provider and remembers the answer (and the models it lists) for the editor and the worker.</summary>
    public async Task<ModelKeyCheck> TestKeyAsync(string provider, CancellationToken ct)
    {
        var found = providers.Find(provider) ?? throw new ArgumentException($"There is no provider '{provider}'.", nameof(provider));
        var key = await keys.GetAsync(found.Id, ct);
        var check = key is null
            ? new ModelKeyCheck(false, $"No {found.DisplayName} key is saved.", [], KeyRejected: true)
            : await found.CheckKeyAsync(key, ct);
        health.RecordCheck(found.Id, check);
        if (check.Ok && check.Listed is { Count: > 0 } listed && models is not null)
        {
            await models.KeepAsync(found.Id, listed, ct);
        }

        await AuditAsync("agent.key.tested", found.Id, check.Ok ? "ok" : check.Message, ct, check.Ok ? AuditOutcome.Ok : AuditOutcome.Error);
        await events.PublishAsync(new AgentProviderChanged(found.Id));
        if (check.Ok)
        {
            signal.Notify();
        }

        return check;
    }

    /// <summary>Every job, or one agent's.</summary>
    public Task<IReadOnlyList<AgentJob>> ListJobsAsync(long? agentId, CancellationToken ct) => jobs.ListAsync(agentId, ct);

    /// <summary>
    /// Creates (jobId null) or changes one job of an agent: checks every rule, spells its workspace as Waymark does, and sets its next run from now,
    /// so a changed schedule takes effect at once.
    /// </summary>
    public async Task<AgentJobSaveResult> SaveJobAsync(long agentId, long? jobId, AgentJobSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var agent = await agents.GetAsync(agentId, ct);
        if (agent is null)
        {
            return new AgentJobSaveResult(null, ["That agent no longer exists."]);
        }

        if (agent.IsTemporary)
        {
            return new AgentJobSaveResult(null, [$"{agent.Name} is temporary: a job would end with it. Keep it first."]);
        }

        var now = time.GetUtcNow();
        var errors = AgentJobRules.Normalize(settings, agent.Settings.Workspaces, now, out var clean).ToList();
        var existingJobs = await jobs.ListAsync(agentId, ct);
        if (jobId is null && existingJobs.Count >= AgentJobRules.MaxJobsPerAgent)
        {
            errors.Add($"An agent can have at most {AgentJobRules.MaxJobsPerAgent} jobs.");
        }

        if (jobId is { } id && existingJobs.All(job => job.Id != id))
        {
            errors.Add("That job no longer exists.");
        }

        if (jobId is { } builtInJobId && existingJobs.FirstOrDefault(job => job.Id == builtInJobId) is { BuiltIn: true })
        {
            errors.Add(BuiltInJobMessage);
        }

        if (clean.Workspace is { } named)
        {
            var found = await workspaces.GetByNameAsync(named, ct);
            if (found is null)
            {
                errors.Add($"There is no workspace named '{named}'.");
            }
            else
            {
                clean = clean with { Workspace = found.Name };
            }
        }

        if (errors.Count > 0)
        {
            return new AgentJobSaveResult(null, errors);
        }

        var next = AgentJobRules.NextRun(clean, now);
        var saved = jobId is { } existingId
            ? await jobs.UpdateAsync(existingId, clean, next, AuthDefaults.AdminActor, now, ct)
            : await jobs.CreateAsync(agentId, clean, next, AuthDefaults.AdminActor, now, ct);
        if (saved is null)
        {
            return new AgentJobSaveResult(null, ["That agent or job no longer exists."]);
        }

        await AuditAsync(jobId is null ? "agent.job.created" : "agent.job.updated", agent.ClientId, $"{saved.Settings.Name}: {AgentJobRules.Describe(saved.Settings)}", ct);
        await events.PublishAsync(new AgentsChanged(agentId));
        return new AgentJobSaveResult(saved, []);
    }

    /// <summary>Switches a job on (its next run counted from now) or off.</summary>
    public async Task<bool> SetJobEnabledAsync(long jobId, bool enabled, CancellationToken ct)
    {
        var job = await jobs.GetAsync(jobId, ct);
        if (job is null)
        {
            return false;
        }

        var settings = job.Settings with { Enabled = enabled };
        var now = time.GetUtcNow();
        var saved = await jobs.UpdateAsync(jobId, settings, AgentJobRules.NextRun(settings, now), AuthDefaults.AdminActor, now, ct);
        if (saved is null)
        {
            return false;
        }

        await AuditAsync(enabled ? "agent.job.enabled" : "agent.job.disabled", AgentRules.ClientIdOf((await agents.GetAsync(job.AgentId, ct))?.Name ?? "?"), job.Settings.Name, ct);
        await events.PublishAsync(new AgentsChanged(job.AgentId));
        return true;
    }

    public async Task<bool> DeleteJobAsync(long jobId, CancellationToken ct)
    {
        // A built-in agent's jobs come with it: the owner switches them on or off, the next update of Waymark changes them.
        var job = await jobs.GetAsync(jobId, ct);
        if (job is null || job.BuiltIn || !await jobs.DeleteAsync(jobId, ct))
        {
            return false;
        }

        await AuditAsync("agent.job.deleted", AgentRules.ClientIdOf((await agents.GetAsync(job.AgentId, ct))?.Name ?? "?"), job.Settings.Name, ct);
        await events.PublishAsync(new AgentsChanged(job.AgentId));
        return true;
    }

    /// <summary>
    /// Queues a job's work now, ahead of everything else, as a run of that job: it shows with the job's other runs. The schedule is unchanged. Like
    /// a scheduled run it is skipped while the last one still waits or works, and a job of one of Waymark's agents that names no workspace queues
    /// one task per workspace that lets them in.
    /// </summary>
    public async Task<EnqueueOutcome> RunJobNowAsync(long jobId, CancellationToken ct)
    {
        if (await jobs.GetAsync(jobId, ct) is not { } job)
        {
            return new EnqueueOutcome(EnqueueResult.Invalid, null, "That job no longer exists.");
        }

        if (await agents.GetAsync(job.AgentId, ct) is not { } agent)
        {
            return new EnqueueOutcome(EnqueueResult.UnknownAgent, null, "That agent no longer exists.");
        }

        EnqueueOutcome? result = null;
        var queued = 0;
        foreach (var run in AgentJobRules.TasksOf(job, agent, await workspaces.ListAsync(ct)))
        {
            var outcome = await queue.EnqueueAsync(run with { Priority = AgentPriorities.Owner }, ct);
            if (outcome is { Accepted: true, Task: { } task })
            {
                queued++;
                await AuditAsync("agent.task.queued", agent.ClientId, $"#{task.Id}, job {job.Settings.Name}", ct);
            }
            else if (outcome is { Result: EnqueueResult.Duplicate, Task: { } open })
            {
                outcome = outcome with { Message = $"Its last run (task #{open.Id}) is still {open.Status.ToString().ToLowerInvariant()}, so it was not queued again." };
            }

            result = result is { Accepted: true } ? result : outcome;
        }

        result ??= new EnqueueOutcome(EnqueueResult.WorkspaceNotAllowed, null, BuiltInAgents.NoWorkspaceMessage(agent.Name));
        return queued > 1 ? result with { Message = $"Queued {queued} tasks for '{agent.Name}', one per workspace." } : result;
    }

    /// <summary>The tasks one task asked other agents for, oldest first, for its page.</summary>
    public async Task<IReadOnlyList<AgentTask>> ListChildTasksAsync(long taskId, CancellationToken ct) =>
        [.. (await tasks.ListAsync(new AgentTaskQuery(Limit: AgentDelegation.MaxOpenPerTask * 10, ParentTaskId: taskId), ct)).OrderBy(task => task.Id)];

    public const string BuiltInJobMessage = "This job comes with a built-in agent: switch it on or off here; Waymark updates it. Add a job of your own for a different schedule.";

    /// <summary>
    /// Saves the owner's own copy of an agent (a built-in one, usually), switched off and named like it with -copy, so its instructions, tools and
    /// limits can be changed. The copy is an ordinary agent: no update of Waymark touches it.
    /// </summary>
    public async Task<AgentSaveResult> DuplicateAsync(long id, CancellationToken ct)
    {
        var source = await agents.GetAsync(id, ct);
        if (source is null)
        {
            return new AgentSaveResult(null, ["That agent no longer exists."]);
        }

        if (source.IsConnector)
        {
            return new AgentSaveResult(null, [$"{source.Name} works in one connected app. Add another agent to that app on its connector's page."]);
        }

        var names = (await agents.ListAsync(ct)).Select(agent => agent.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The copy of a temporary agent stays, so it gets a name and a daily budget of its own.
        var name = BuiltInAgents.CopyName(AgentCreationRules.WithoutPrefix(source.Name), names.Contains);
        var limits = source.IsTemporary && source.Settings.Limits.DailyTokenBudget == 0
            ? source.Settings.Limits with { DailyTokenBudget = AgentRules.DefaultLimits.DailyTokenBudget }
            : source.Settings.Limits;
        return await SaveAsync(null, source.Settings with { Name = name, Enabled = false, Limits = limits }, ct);
    }

    /// <summary>
    /// What the owner may not do to a built-in agent (change what its manifest owns, switch a retired one on) and that the wm- prefix is Waymark's.
    /// </summary>
    internal static IEnumerable<string> BuiltInErrors(AgentDefinition? existing, AgentSettings requested)
    {
        if (existing?.BuiltIn is { } info)
        {
            var owned = BuiltInAgents.OwnedChanges(existing.Settings, requested);
            if (owned.Count > 0)
            {
                yield return $"{existing.Name} is maintained by Waymark, so its {string.Join(", ", owned)} cannot be changed here. Duplicate it to make your own version.";
            }

            if (info.Retired && requested.Enabled)
            {
                yield return $"{existing.Name} was retired by Waymark and cannot be switched on. Duplicate it to keep using it.";
            }

            yield break;
        }

        if (NameError(existing, requested.Name) is { } nameError)
        {
            yield return nameError;
        }
    }

    /// <summary>
    /// Why an agent of the owner's cannot be given this name, or null: wm- is Waymark's, and tmp- marks the agents that are deleted by themselves, so
    /// one that stays never has it and a temporary one always does. An agent that has its name already keeps it.
    /// </summary>
    internal static string? NameError(AgentDefinition? existing, string name)
    {
        if (existing is not null && string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (BuiltInAgents.IsReservedName(name))
        {
            return $"Names starting with '{BuiltInAgents.NamePrefix}' are kept for Waymark's built-in agents. Pick another name.";
        }

        return existing is { IsTemporary: true }
            ? AgentCreationRules.IsTemporaryName(name) ? null : $"A temporary agent's name starts with '{AgentCreationRules.TemporaryPrefix}'. Keep the agent to give it another name."
            : AgentCreationRules.IsTemporaryName(name) ? $"Names starting with '{AgentCreationRules.TemporaryPrefix}' are kept for temporary agents. Pick another name." : null;
    }

    private async Task AuditAsync(string action, string? target, string? args, CancellationToken ct, AuditOutcome outcome = AuditOutcome.Ok, string? actor = null)
    {
        try
        {
            await audit.AppendAsync(AuditEntries.Create(time, AuditCategory.Config, action, actor ?? AuthDefaults.AdminActor, target, outcome, args), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the audit row for {Action}", action);
        }
    }
}
