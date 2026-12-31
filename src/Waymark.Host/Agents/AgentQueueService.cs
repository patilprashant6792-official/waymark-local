using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Agents;

/// <summary>
/// The single way into the queue, whoever asks (the Agents page, a schedule, later events or an orchestrator): it checks the prompt, the agent,
/// the source and the workspace, skips a duplicate of a waiting task, stores the task and wakes the worker. Work someone gives a conversation agent
/// opens a conversation; a task that names one becomes its next turn, in the conversation's own workspace.
/// </summary>
public sealed class AgentQueueService(
    IAgentStore agents,
    IAgentTaskStore tasks,
    IWorkspaceStore workspaces,
    AgentRuns runs,
    AgentWorkSignal signal,
    IEventBus events,
    TimeProvider time,
    AgentOptions? options = null) : IAgentQueue
{
    public const int MaxPriority = 100;

    private readonly int _maxTurnsPerThread = options?.MaxTurnsPerThread ?? AgentOptions.DefaultMaxTurnsPerThread;

    public async Task<EnqueueOutcome> EnqueueAsync(NewAgentTask task, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (AgentRules.PromptError(task.Prompt) is { } promptError)
        {
            return new EnqueueOutcome(EnqueueResult.Invalid, null, promptError);
        }

        if (!AgentTaskSources.All.Contains(task.Source, StringComparer.Ordinal))
        {
            return new EnqueueOutcome(EnqueueResult.Invalid, null, $"Unknown task source '{task.Source}'.");
        }

        var agent = await agents.GetAsync(task.AgentId, ct).ConfigureAwait(false);
        if (agent is null)
        {
            return new EnqueueOutcome(EnqueueResult.UnknownAgent, null, "That agent no longer exists.");
        }

        if (!agent.Settings.Enabled)
        {
            return new EnqueueOutcome(EnqueueResult.AgentDisabled, null, $"The agent '{agent.Name}' is switched off. Switch it on to give it work.");
        }

        if (task.ThreadId is { } threadId)
        {
            var (thread, closed) = await OpenThreadAsync(threadId, agent, ct).ConfigureAwait(false);
            if (thread is null)
            {
                return new EnqueueOutcome(EnqueueResult.ConversationClosed, null, closed);
            }

            // Where a conversation works was settled when it opened, whatever this request names.
            task = task with { Workspace = thread.Workspace };
        }

        var workspace = string.IsNullOrWhiteSpace(task.Workspace) ? null : task.Workspace.Trim();
        if (workspace is null && agent.IsBuiltIn && !BuiltInAgents.WorksWithoutWorkspace(agent.Name))
        {
            return new EnqueueOutcome(EnqueueResult.WorkspaceNotAllowed, null, BuiltInAgents.NoWorkspaceMessage(agent.Name));
        }

        if (workspace is not null)
        {
            if (!AgentRules.AllowsWorkspace(agent.Settings.Workspaces, workspace))
            {
                return new EnqueueOutcome(EnqueueResult.WorkspaceNotAllowed, null, $"The agent '{agent.Name}' may not work in '{workspace}'. It works in {string.Join(", ", agent.Settings.Workspaces.Order(StringComparer.OrdinalIgnoreCase))}: name one of those, or leave the workspace out.");
            }

            var found = await workspaces.GetByNameAsync(workspace, ct).ConfigureAwait(false);
            if (found is null || !found.Enabled)
            {
                return new EnqueueOutcome(EnqueueResult.Invalid, null, $"There is no workspace named '{workspace}' that is switched on.");
            }

            // The workspace's owner decides whether Waymark's own agents work there; an agent of the owner's is not affected.
            if (agent.IsBuiltIn && !BuiltInAgents.WorksIn(found))
            {
                return new EnqueueOutcome(EnqueueResult.WorkspaceNotAllowed, null, BuiltInAgents.NotAllowedMessage(agent.Name, found.Name));
            }

            workspace = found.Name;
        }

        var clean = task with
        {
            Prompt = task.Prompt.Trim(),
            Workspace = workspace,
            DedupeKey = string.IsNullOrWhiteSpace(task.DedupeKey) ? null : task.DedupeKey.Trim(),
            Priority = Math.Clamp(task.Priority, -MaxPriority, MaxPriority),
            OpensThread = task.ThreadId is null
                && agent.Settings.Kind == AgentKind.Conversation
                && task.Source is AgentTaskSources.Manual or AgentTaskSources.Api or AgentTaskSources.Agent,
        };
        AgentTask stored;
        bool duplicate;
        try
        {
            (stored, duplicate) = await tasks.EnqueueAsync(clean, time.GetUtcNow(), ct).ConfigureAwait(false);
        }
        catch (KeyNotFoundException)
        {
            // Deleted between the check above and the write; a temporary agent can end at any moment.
            return new EnqueueOutcome(EnqueueResult.UnknownAgent, null, $"The agent '{agent.Name}' no longer exists.");
        }
        if (duplicate && clean.ThreadId is { } busy)
        {
            return new EnqueueOutcome(EnqueueResult.ConversationBusy, stored, $"Conversation {busy} still works on turn {stored.ThreadTurn} (task #{stored.Id}, {stored.Status.ToString().ToLowerInvariant()}). Ask again when it has answered.");
        }

        if (duplicate)
        {
            return new EnqueueOutcome(EnqueueResult.Duplicate, stored, $"Task #{stored.Id} of '{agent.Name}' with the same key is still {stored.Status.ToString().ToLowerInvariant()}.");
        }

        await events.PublishAsync(new AgentTaskChanged(stored.Id, stored.AgentId, stored.Status)).ConfigureAwait(false);
        signal.Notify();
        return new EnqueueOutcome(EnqueueResult.Queued, stored, $"Task #{stored.Id} queued for '{agent.Name}'.");
    }

    /// <summary>The conversation when this agent can take another turn of it, otherwise why not, worded for whoever asked.</summary>
    private async Task<(AgentThread? Thread, string Closed)> OpenThreadAsync(long threadId, AgentDefinition agent, CancellationToken ct)
    {
        var thread = await tasks.GetThreadAsync(threadId, ct).ConfigureAwait(false);
        if (thread is null || thread.AgentId != agent.Id)
        {
            return (null, $"Conversation {threadId} is no longer kept. Start a new one with what the agent needs to know.");
        }

        if (agent.Settings.Kind != AgentKind.Conversation)
        {
            return (null, $"The agent '{agent.Name}' no longer holds conversations: it takes single tasks. Give it a new task with everything it needs to know.");
        }

        return thread.Turns >= _maxTurnsPerThread
            ? (null, $"Conversation {threadId} has used its {AgentWords.Count(_maxTurnsPerThread, "turn")}. Start a new one and tell the agent what this one settled.")
            : (thread, string.Empty);
    }

    public async Task<bool> CancelAsync(long taskId, CancellationToken ct) =>
        (await CancelTreeAsync(taskId, AgentEndReason.CancelledByCaller, AgentStopReason.Caller, ct).ConfigureAwait(false)).Cancelled;

    public Task<AgentCancelOutcome> CancelTreeAsync(long taskId, CancellationToken ct) =>
        CancelTreeAsync(taskId, AgentEndReason.CancelledByOwner, AgentStopReason.Owner, ct);

    // Cancels the task (queued: at once; running: its run is asked to stop), then every open task below it: work it handed on, and work those handed
    // on. Each changed task is announced. The tasks below go even when the task itself had already ended, so nothing is left waiting for an answer.
    private async Task<AgentCancelOutcome> CancelTreeAsync(long taskId, AgentEndReason reason, AgentStopReason stop, CancellationToken ct)
    {
        var cancelled = await CancelOneAsync(taskId, reason, stop, ct).ConfigureAwait(false);
        var handedOn = 0;
        foreach (var below in await tasks.ListOpenDescendantsAsync(taskId, ct).ConfigureAwait(false))
        {
            if (await CancelOneAsync(below.Id, AgentEndReason.CancelledWithParent, AgentStopReason.ParentCancelled, ct).ConfigureAwait(false))
            {
                handedOn++;
            }
        }

        return new AgentCancelOutcome(cancelled, handedOn);
    }

    private async Task<bool> CancelOneAsync(long taskId, AgentEndReason reason, AgentStopReason stop, CancellationToken ct)
    {
        if (await tasks.CancelQueuedAsync(taskId, time.GetUtcNow(), ct, reason).ConfigureAwait(false))
        {
            var task = await tasks.GetAsync(taskId, ct).ConfigureAwait(false);
            if (task is not null)
            {
                await events.PublishAsync(new AgentTaskChanged(task.Id, task.AgentId, task.Status)).ConfigureAwait(false);
            }

            return true;
        }

        // A running task records its own ending (with the reason) when its run stops; the executor announces it.
        if (runs.Cancel(taskId, stop))
        {
            return true;
        }

        // Claimed a moment ago: it counts as running, but its run has not begun. The stop waits for it, unless the task has ended meanwhile.
        if (await tasks.GetAsync(taskId, ct).ConfigureAwait(false) is not { Status: AgentTaskStatus.Running })
        {
            return false;
        }

        runs.StopWhenItBegins(taskId, stop);
        return await tasks.GetAsync(taskId, ct).ConfigureAwait(false) is { Status: AgentTaskStatus.Running } || !runs.ForgetStop(taskId);
    }
}
