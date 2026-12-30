using Waymark.Core.Agents;
using Waymark.Core.Calls;
using Waymark.Core.Events;

namespace Waymark.Host.Agents;

/// <summary>Who calls the agents tool: the client id from the pipeline, and the agent grant when a background agent calls from its task.</summary>
public sealed record AgentToolCaller(string ClientId, AgentGrant? Grant)
{
    public bool IsAgent => Grant is not null;
}

/// <summary>A rule refused the request (who may call whom, how deep, how much): the audit trail records the call as refused, not failed.</summary>
public sealed class AgentRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// What the agents tool does: list the agents a caller may use, give one work, ask it more in the conversation that work opened, follow it (wait
/// for it or look again later), list the caller's tasks or one conversation's turns, and cancel one. Work goes through the one queue
/// (<see cref="IAgentQueue"/>) with who asked recorded, so the pages show the chain.
/// <para>
/// The rules (<see cref="AgentDelegation"/>): an MCP client may use any agent that is on; an agent only the agents the owner listed for it, never
/// itself or one above it in the chain, at most as many levels deep as the owner allows. An agent sees and cancels only the tasks it asked for, and
/// continues only the conversations it opened, inside its own workspaces; whose they are goes by the agent's number, so they stay its own under
/// another name and never pass to a later agent of the same name. A wait is bounded per call
/// and refused when it could never end; while an agent waits, its place in the worker is free for the task it waits for.
/// </para>
/// </summary>
public sealed class AgentDelegationService(
    IAgentStore agents,
    IAgentTaskStore tasks,
    IAgentJobStore jobs,
    IAgentQueue queue,
    AgentRuns runs,
    AgentReadiness readiness,
    AgentWorkSignal signal,
    IEventBus events,
    TimeProvider time,
    AgentOptions options)
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 50;
    public const int MaxTaskPages = 25;
    public const int MaxStatusTasks = 10;

    // While waiting, the store is read again at least this often, in case an event was missed.
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    public async Task<string> ListAsync(AgentToolCaller caller, string? query, int? page, int? pageSize, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var all = await agents.ListAsync(ct).ConfigureAwait(false);
        var callerAgent = caller.Grant is { } grant ? all.FirstOrDefault(agent => agent.Id == grant.AgentId) ?? throw Gone() : null;
        var wanted = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var visible = all
            .Where(agent => callerAgent is null || AgentDelegation.MayCall(callerAgent, agent))
            .Where(agent => wanted is null
                || agent.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                || agent.Settings.Description.Contains(wanted, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        var pages = Math.Max(1, (visible.Count + size - 1) / size);
        var number = page ?? 1;
        if (number < 1 || number > pages)
        {
            throw new ArgumentException(pages == 1 ? "There is only 1 page of agents." : $"There are {pages} pages of agents; ask for page 1 to {pages}.");
        }

        var shown = visible.Skip((number - 1) * size).Take(size).ToList();
        var summaries = (await tasks.SummarizeAsync(AgentWorker.StartOfDay(time.GetUtcNow()), ct).ConfigureAwait(false)).ToDictionary(summary => summary.AgentId);
        var allJobs = await jobs.ListAsync(null, ct).ConfigureAwait(false);
        var items = new List<AgentListItem>();
        foreach (var agent in shown)
        {
            var summary = summaries.GetValueOrDefault(agent.Id);
            var held = await readiness.WaitReasonAsync(agent, summary?.TokensToday ?? 0, ct).ConfigureAwait(false);
            var life = agent.IsTemporary ? "temporary, " + AgentCreationRules.LifeText(AgentCreationRules.EndsAt(agent, summary), time.GetUtcNow()) : null;
            items.Add(new AgentListItem(agent, summary, [.. allJobs.Where(job => job.AgentId == agent.Id)], held, life));
        }
        return AgentToolText.List(items, number, pages, visible.Count, wanted, caller.IsAgent);
    }

    public async Task<string> RunAsync(
        AgentToolCaller caller,
        string? agentName,
        string? prompt,
        string? workspace,
        string? priority,
        int? waitSeconds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (string.IsNullOrWhiteSpace(agentName))
        {
            throw new ArgumentException("Name the agent: agent='<name>'. agents(action='list') shows the ones you may use.");
        }

        if (AgentRules.PromptError(prompt) is { } promptError)
        {
            throw new ArgumentException(promptError + " Pass it as prompt.");
        }

        CheckPriority(priority);
        CheckAgentsRun();
        var target = await agents.GetByNameAsync(agentName.Trim(), ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"There is no agent named '{agentName.Trim()}'. agents(action='list') shows the ones you may use.");
        var (callerAgent, chain) = await CheckMayCallAsync(caller, target, ct).ConfigureAwait(false);

        // A connected app's agent works in no workspace, whatever the caller names.
        var taskWorkspace = target.IsConnector ? null : WorkspaceFor(caller, workspace);
        var outcome = await queue.EnqueueAsync(
            new NewAgentTask(
                target.Id,
                prompt!.Trim(),
                taskWorkspace,
                callerAgent is null ? AgentTaskSources.Api : AgentTaskSources.Agent,
                Priority: AgentDelegation.PriorityOf(priority),
                ParentTaskId: chain?.TaskId,
                RequestedBy: caller.ClientId,
                Depth: chain is null ? 0 : chain.Depth + 1,
                RequestedByAgentId: callerAgent?.Id),
            ct).ConfigureAwait(false);
        if (!outcome.Accepted || outcome.Task is null)
        {
            throw new InvalidOperationException(outcome.Message);
        }

        return await ReportAsync(chain, outcome.Task, AgentDelegation.WaitSecondsOf(waitSeconds), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks an agent more in a conversation it is in: the next turn, with everything said and read before. The conversation is named by its id, or by
    /// the task of any of its turns.
    /// </summary>
    public async Task<string> AskAsync(
        AgentToolCaller caller,
        long? conversationId,
        long? taskId,
        string? prompt,
        string? priority,
        int? waitSeconds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (AgentRules.PromptError(prompt) is { } promptError)
        {
            throw new ArgumentException(promptError + " Pass it as prompt.");
        }

        CheckPriority(priority);
        CheckAgentsRun();
        var thread = await VisibleThreadAsync(caller, conversationId, taskId, ct).ConfigureAwait(false);

        var target = await agents.GetAsync(thread.AgentId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"The agent of conversation {thread.Id} no longer exists.");

        // The pipeline checks the workspace a call names; this one names a conversation, whose workspace may no longer be one of the caller's.
        // A connected app's agent works in no workspace, so there is none to check: whom the caller may ask is the owner's list alone.
        if (!target.IsConnector && caller.Grant?.Workspaces is { } allowed && (thread.Workspace is null || !allowed.Contains(thread.Workspace)))
        {
            throw new AgentRefusedException($"Conversation {thread.Id} works in {(thread.Workspace is null ? "any workspace" : $"'{thread.Workspace}'")}, which is outside yours: {string.Join(", ", allowed.Order(StringComparer.OrdinalIgnoreCase))}.");
        }
        var (callerAgent, chain) = await CheckMayCallAsync(caller, target, ct).ConfigureAwait(false);
        var outcome = await queue.EnqueueAsync(
            new NewAgentTask(
                target.Id,
                prompt!.Trim(),
                thread.Workspace,
                callerAgent is null ? AgentTaskSources.Api : AgentTaskSources.Agent,
                Priority: AgentDelegation.PriorityOf(priority),
                ParentTaskId: chain?.TaskId,
                RequestedBy: caller.ClientId,
                Depth: chain is null ? 0 : chain.Depth + 1,
                ThreadId: thread.Id,
                RequestedByAgentId: callerAgent?.Id),
            ct).ConfigureAwait(false);
        if (outcome is { Result: EnqueueResult.ConversationBusy, Task: { } busy })
        {
            throw new AgentRefusedException($"{outcome.Message} Wait for it: agents(action='status', taskId={busy.Id}, waitSeconds={AgentDelegation.MaxWaitSeconds}).");
        }

        if (outcome.Result == EnqueueResult.ConversationClosed)
        {
            throw new AgentRefusedException($"{outcome.Message} agents(action='run', agent='{target.Name}', prompt='...').");
        }

        if (!outcome.Accepted || outcome.Task is null)
        {
            throw new InvalidOperationException(outcome.Message);
        }

        return await ReportAsync(chain, outcome.Task, AgentDelegation.WaitSecondsOf(waitSeconds), ct).ConfigureAwait(false);
    }

    /// <summary>The turns of one conversation, oldest first, with what was asked and answered.</summary>
    public async Task<string> ConversationAsync(AgentToolCaller caller, long conversationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var thread = await VisibleThreadAsync(caller, conversationId, null, ct).ConfigureAwait(false);
        var turns = await tasks.ListAsync(new AgentTaskQuery(ThreadId: thread.Id, Limit: AgentOptions.HighestMaxTurnsPerThread), ct).ConfigureAwait(false);
        return AgentToolText.Conversation(thread, [.. turns.OrderBy(turn => turn.ThreadTurn)], options.MaxTurnsPerThread);
    }

    /// <summary>The task a call means: the one it names, or the newest turn of the conversation it names.</summary>
    public async Task<long?> TaskIdOfAsync(AgentToolCaller caller, long? taskId, long? conversationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (taskId is not null || conversationId is null)
        {
            return taskId;
        }

        var thread = await VisibleThreadAsync(caller, conversationId, null, ct).ConfigureAwait(false);
        return (await tasks.ListAsync(new AgentTaskQuery(ThreadId: thread.Id, Limit: 1), ct).ConfigureAwait(false)).FirstOrDefault()?.Id;
    }

    public async Task<string> StatusAsync(AgentToolCaller caller, long? taskId, int? waitSeconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var task = await VisibleTaskAsync(caller, taskId, ct).ConfigureAwait(false);
        var (_, chain) = await ResolveAsync(caller, ct).ConfigureAwait(false);
        return await ReportAsync(chain, task, AgentDelegation.WaitSecondsOf(waitSeconds), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Several tasks at once, for a caller that asked more than one agent: waits until all have ended or the time is up, then reports each. The
    /// waits share one deadline, so the call takes no longer than for one task.
    /// </summary>
    /// <param name="taskIds">Task ids, comma separated.</param>
    public async Task<string> StatusOfSeveralAsync(AgentToolCaller caller, string taskIds, int? waitSeconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var parts = (taskIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
        if (parts.Count is 0 or > MaxStatusTasks || parts.Any(part => !long.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)))
        {
            throw new ArgumentException($"taskIds takes 1 to {MaxStatusTasks} task ids, comma separated, such as 12,15.");
        }

        // Every id is checked before any wait: a wrong one is said at once.
        var asked = new List<AgentTask>();
        foreach (var part in parts)
        {
            asked.Add(await VisibleTaskAsync(caller, long.Parse(part, System.Globalization.CultureInfo.InvariantCulture), ct).ConfigureAwait(false));
        }

        // All of them at once: the owner sees every agent the call waits for, not only the one it waits for first.
        foreach (var task in asked)
        {
            CallFacts.AddAgentTask(task.Id);
        }

        var (_, chain) = await ResolveAsync(caller, ct).ConfigureAwait(false);
        var wait = AgentDelegation.WaitSecondsOf(waitSeconds);
        var started = time.GetTimestamp();
        var reports = new List<string>();
        foreach (var task in asked)
        {
            var left = Math.Max(0, wait - (int)time.GetElapsedTime(started).TotalSeconds);
            var now = await tasks.GetAsync(task.Id, ct).ConfigureAwait(false) ?? task;
            reports.Add(await ReportAsync(chain, now, left, ct).ConfigureAwait(false));
        }

        return string.Join("\n\n---\n\n", reports);
    }

    public async Task<string> TasksAsync(AgentToolCaller caller, string? agentName, string? status, int? page, int? pageSize, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        AgentTaskStatus? wantedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            wantedStatus = Enum.TryParse<AgentTaskStatus>(status.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                ? parsed
                : throw new ArgumentException("status is one of: queued, running, succeeded, failed, cancelled.");
        }

        long? agentId = null;
        if (!string.IsNullOrWhiteSpace(agentName))
        {
            agentId = (await agents.GetByNameAsync(agentName.Trim(), ct).ConfigureAwait(false))?.Id
                ?? throw new KeyNotFoundException($"There is no agent named '{agentName.Trim()}'.");
        }

        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        var number = page ?? 1;
        if (number is < 1 or > MaxTaskPages)
        {
            throw new ArgumentException($"page is 1 to {MaxTaskPages}.");
        }

        // An agent sees only what it asked for; an MCP client sees what it asked for, or one agent's whole queue when it names the agent.
        var ownOnly = caller.IsAgent || agentId is null;
        var found = await tasks.ListAsync(
            new AgentTaskQuery(agentId, wantedStatus, null, number * size + 1, RequestedBy: ownOnly && !caller.IsAgent ? caller.ClientId : null, RequestedByAgentId: caller.Grant?.AgentId), ct).ConfigureAwait(false);
        var shown = found.Skip((number - 1) * size).Take(size).ToList();
        var scope = !ownOnly ? $"every task of {agentName!.Trim()}" : "the ones you asked for" + (agentName is null ? string.Empty : $" from {agentName.Trim()}");
        return AgentToolText.Tasks(shown, number, found.Count > number * size, scope + (wantedStatus is { } s ? ", " + s.ToString().ToLowerInvariant() : string.Empty));
    }

    public async Task<string> CancelAsync(AgentToolCaller caller, long? taskId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var task = await VisibleTaskAsync(caller, taskId, ct).ConfigureAwait(false);
        CallFacts.AddAgentTask(task.Id);
        if (!task.IsOpen)
        {
            return AgentToolText.Task(
                task,
                null,
                time.GetUtcNow(),
                "It had already ended, so nothing was cancelled.",
                maxTurns: options.MaxTurnsPerThread,
                savedTurn: await SavedTurnAsync(task, ct).ConfigureAwait(false));
        }

        var cancelled = await queue.CancelAsync(task.Id, ct).ConfigureAwait(false);
        var latest = await tasks.GetAsync(task.Id, ct).ConfigureAwait(false) ?? task;
        return AgentToolText.Task(
            latest,
            null,
            time.GetUtcNow(),
            cancelled ? latest.IsOpen ? "Asked it to stop; it ends after its current step." : null : "It ended before it could be cancelled.",
            maxTurns: options.MaxTurnsPerThread,
            savedTurn: await SavedTurnAsync(latest, ct).ConfigureAwait(false));
    }

    /// <summary>The calling agent and its place in the chain, read from the store; nulls for an MCP client.</summary>
    public async Task<(AgentDefinition? Agent, AgentCallChain? Chain)> ResolveAsync(AgentToolCaller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.Grant is not { } grant)
        {
            return (null, null);
        }

        var agent = await agents.GetAsync(grant.AgentId, ct).ConfigureAwait(false) ?? throw Gone();
        var task = await tasks.GetAsync(grant.TaskId, ct).ConfigureAwait(false) ?? throw Gone();
        var ancestors = new List<long>();
        var parentId = task.ParentTaskId;
        // Depth is bounded, so the walk is too; the extra steps only guard against a broken chain in the store.
        for (var step = 0; parentId is { } id && step <= AgentDelegation.HighestMaxDepth + 2; step++)
        {
            var parent = await tasks.GetAsync(id, ct).ConfigureAwait(false);
            if (parent is null)
            {
                break;
            }

            ancestors.Add(parent.AgentId);
            parentId = parent.ParentTaskId;
        }

        return (agent, new AgentCallChain(task.Id, agent.Id, task.Depth, ancestors));
    }

    private static void CheckPriority(string? priority)
    {
        if (priority is not null && !string.Equals(priority.Trim(), "normal", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(priority.Trim(), "high", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("priority is 'normal' (the default) or 'high'.");
        }
    }

    private void CheckAgentsRun()
    {
        if (!options.CanRun)
        {
            throw new AgentRefusedException(options.McpAvailable
                ? "Agents are switched off in this Waymark (Waymark:Agents:Enabled), so nothing would run the task."
                : "Agents do not run while Waymark serves over --stdio, so nothing would run the task.");
        }
    }

    /// <summary>Refuses a caller that may not give this agent work now; otherwise who the caller is and its place in the chain.</summary>
    private async Task<(AgentDefinition? Agent, AgentCallChain? Chain)> CheckMayCallAsync(AgentToolCaller caller, AgentDefinition target, CancellationToken ct)
    {
        var (callerAgent, chain) = await ResolveAsync(caller, ct).ConfigureAwait(false);
        var open = chain is null
            ? await tasks.CountOpenAsync(caller.ClientId, null, ct).ConfigureAwait(false)
            : await tasks.CountOpenAsync(null, chain.TaskId, ct).ConfigureAwait(false);
        var names = (await agents.ListAsync(ct).ConfigureAwait(false)).ToDictionary(agent => agent.Id, agent => agent.Name);
        return AgentDelegation.RunRefusal(callerAgent, chain, target, open, id => names.GetValueOrDefault(id), options.MaxDepth) is { } refusal
            ? throw new AgentRefusedException(refusal)
            : (callerAgent, chain);
    }

    /// <summary>
    /// The conversation a caller may continue or read. An MCP client may use any, as with tasks (a new chat goes on where another stopped); an agent
    /// only those it opened, and it is not told whether another exists.
    /// </summary>
    private async Task<AgentThread> VisibleThreadAsync(AgentToolCaller caller, long? conversationId, long? taskId, CancellationToken ct)
    {
        var id = conversationId;
        if (id is null && taskId is not null)
        {
            var task = await VisibleTaskAsync(caller, taskId, ct).ConfigureAwait(false);
            id = task.ThreadId ?? throw new AgentRefusedException(
                $"Task #{task.Id} was a single task, not a conversation, so '{task.AgentName}' no longer knows about it. Give it a new one with everything it needs: agents(action='run', agent='{task.AgentName}', prompt='...').");
        }

        if (id is not { } wanted || wanted < 1)
        {
            throw new ArgumentException("Pass conversationId: the number the agent's answer came with.");
        }

        var thread = await tasks.GetThreadAsync(wanted, ct).ConfigureAwait(false);
        return thread is null || (caller.Grant is { } grant && thread.OpenedByAgentId != grant.AgentId)
            ? throw new KeyNotFoundException($"There is no conversation {wanted} you can continue. One is kept {AgentWords.Count(options.ThreadRetentionDays, "day")} after it was last used, and one with a temporary agent ends with it; after that, start a new one with action run and say what the agent needs to know.")
            : thread;
    }

    private async Task<AgentTask> VisibleTaskAsync(AgentToolCaller caller, long? taskId, CancellationToken ct)
    {
        if (taskId is not { } id || id < 1)
        {
            throw new ArgumentException("Pass taskId: the number run or tasks gave you.");
        }

        var task = await tasks.GetAsync(id, ct).ConfigureAwait(false);
        if (task is null || (caller.Grant is { } grant && task.RequestedByAgentId != grant.AgentId))
        {
            // An agent is not told whether a task it did not ask for exists.
            throw new KeyNotFoundException($"There is no task #{id} that you asked for. A temporary agent's tasks are deleted with it. agents(action='tasks') lists yours.");
        }

        return task;
    }

    // A task that cannot start now (a spent budget, a missing key) is reported at once with the reason: waiting in this call would not help.
    private async Task<string> ReportAsync(AgentCallChain? chain, AgentTask task, int waitSeconds, CancellationToken ct)
    {
        // Before any wait, so Home can show what the agent does while the call waits for it.
        CallFacts.AddAgentTask(task.Id);
        string? note = null;
        var held = await HeldAsync(task, ct).ConfigureAwait(false);
        if (waitSeconds > 0 && task.IsOpen && held is null)
        {
            (task, note) = await WaitAsync(chain, task, TimeSpan.FromSeconds(waitSeconds), ct).ConfigureAwait(false);
            held = await HeldAsync(task, ct).ConfigureAwait(false);
        }

        var ahead = task.Status == AgentTaskStatus.Queued ? await tasks.AheadOfAsync(task.Id, ct).ConfigureAwait(false) : null;
        return AgentToolText.Task(task, ahead, time.GetUtcNow(), note, held, options.MaxTurnsPerThread, await SavedTurnAsync(task, ct).ConfigureAwait(false));
    }

    // Only asked for a turn that did not succeed: one that did is always kept.
    private async Task<int?> SavedTurnAsync(AgentTask task, CancellationToken ct) =>
        task is { ThreadId: { } threadId, Status: AgentTaskStatus.Failed or AgentTaskStatus.Cancelled } ? (await tasks.GetThreadAsync(threadId, ct).ConfigureAwait(false))?.SavedTurn : null;

    private async Task<string?> HeldAsync(AgentTask task, CancellationToken ct)
    {
        if (task.Status != AgentTaskStatus.Queued || await agents.GetAsync(task.AgentId, ct).ConfigureAwait(false) is not { } agent)
        {
            return null;
        }

        var tokensToday = await tasks.TokensSinceAsync(agent.Id, AgentWorker.StartOfDay(time.GetUtcNow()), ct).ConfigureAwait(false);
        return await readiness.WaitReasonAsync(agent, tokensToday, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the task ends or the time is up, whichever comes first, and returns it as it is then. An agent's wait is refused (with a note,
    /// and no wait) when it could never end; while it waits, its run does not count against the worker's limit.
    /// </summary>
    private async Task<(AgentTask Task, string? Note)> WaitAsync(AgentCallChain? chain, AgentTask task, TimeSpan wait, CancellationToken ct)
    {
        IDisposable? waiting = null;
        if (chain is not null)
        {
            waiting = runs.TryBeginWait(chain.TaskId, chain.AgentId, task.AgentId);
            if (waiting is null)
            {
                return (task, $"Not waiting: {task.AgentName} is busy with work that waits for you, so the wait would never end. Go on without it, finish your task, and check later with status.");
            }

            // The worker may start more work now that this run waits.
            signal.Notify();
        }

        using (waiting)
        {
            // Renewed before each read, so a change after the read always wakes the wait. Nothing here is disposed: an event may still arrive
            // while this call returns.
            var changed = NewSignal();
            using var subscription = events.Subscribe<AgentTaskChanged>(change =>
            {
                if (change.TaskId == task.Id)
                {
                    Volatile.Read(ref changed).TrySetResult();
                }

                return ValueTask.CompletedTask;
            });

            var started = time.GetTimestamp();
            var latest = task;
            while (true)
            {
                var next = NewSignal();
                Volatile.Write(ref changed, next);
                latest = await tasks.GetAsync(task.Id, ct).ConfigureAwait(false) ?? latest;
                var left = wait - time.GetElapsedTime(started);
                if (latest.IsFinished || left <= TimeSpan.Zero)
                {
                    return (latest, null);
                }

                await Task.WhenAny(next.Task, Task.Delay(left < PollInterval ? left : PollInterval, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The workspace of delegated work. An agent limited to some workspaces passes on work only inside them: the pipeline already refused any other
    /// it named, and when it names none, its one workspace is used, or it must choose among several. Others pass what they named (or nothing).
    /// </summary>
    public static string? WorkspaceFor(AgentToolCaller caller, string? workspace)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var named = string.IsNullOrWhiteSpace(workspace) ? null : workspace.Trim();
        if (named is not null || caller.Grant?.Workspaces is not { Count: > 0 } limited)
        {
            return named;
        }

        return limited.Count == 1
            ? limited.First()
            : throw new ArgumentException($"Name the workspace for this work: one of yours, {string.Join(", ", limited.Order(StringComparer.OrdinalIgnoreCase))}.");
    }

    private static InvalidOperationException Gone() =>
        new("Your agent or its task no longer exists in Waymark; finish without calling other agents.");
}
