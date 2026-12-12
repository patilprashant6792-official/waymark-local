using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Agents;

/// <summary>
/// The single way into the queue, whoever asks (the Agents page, a schedule, later events or an orchestrator): it checks the prompt, the agent,
/// the source and the workspace, skips a duplicate of a waiting task, stores the task and wakes the worker.
/// </summary>
public sealed class AgentQueueService(
    IAgentStore agents,
    IAgentTaskStore tasks,
    IWorkspaceStore workspaces,
    AgentRuns runs,
    AgentWorkSignal signal,
    IEventBus events,
    TimeProvider time) : IAgentQueue
{
    public const int MaxPriority = 100;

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

        var workspace = string.IsNullOrWhiteSpace(task.Workspace) ? null : task.Workspace.Trim();
        if (workspace is not null)
        {
            if (!AgentRules.AllowsWorkspace(agent.Settings.Workspaces, workspace))
            {
                return new EnqueueOutcome(EnqueueResult.WorkspaceNotAllowed, null, $"The agent '{agent.Name}' may not work in '{workspace}'.");
            }

            var found = await workspaces.GetByNameAsync(workspace, ct).ConfigureAwait(false);
            if (found is null || !found.Enabled)
            {
                return new EnqueueOutcome(EnqueueResult.Invalid, null, $"There is no workspace named '{workspace}' that is switched on.");
            }

            workspace = found.Name;
        }

        var clean = task with
        {
            Prompt = task.Prompt.Trim(),
            Workspace = workspace,
            DedupeKey = string.IsNullOrWhiteSpace(task.DedupeKey) ? null : task.DedupeKey.Trim(),
            Priority = Math.Clamp(task.Priority, -MaxPriority, MaxPriority),
        };
        var (stored, duplicate) = await tasks.EnqueueAsync(clean, time.GetUtcNow(), ct).ConfigureAwait(false);
        if (duplicate)
        {
            return new EnqueueOutcome(EnqueueResult.Duplicate, stored, $"Task #{stored.Id} of '{agent.Name}' with the same key is still {stored.Status.ToString().ToLowerInvariant()}.");
        }

        await events.PublishAsync(new AgentTaskChanged(stored.Id, stored.AgentId, stored.Status)).ConfigureAwait(false);
        signal.Notify();
        return new EnqueueOutcome(EnqueueResult.Queued, stored, $"Task #{stored.Id} queued for '{agent.Name}'.");
    }

    public async Task<bool> CancelAsync(long taskId, CancellationToken ct)
    {
        if (await tasks.CancelQueuedAsync(taskId, time.GetUtcNow(), ct).ConfigureAwait(false))
        {
            var task = await tasks.GetAsync(taskId, ct).ConfigureAwait(false);
            if (task is not null)
            {
                await events.PublishAsync(new AgentTaskChanged(task.Id, task.AgentId, task.Status)).ConfigureAwait(false);
            }

            return true;
        }

        return runs.Cancel(taskId);
    }
}
