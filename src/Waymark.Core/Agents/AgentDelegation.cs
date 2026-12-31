namespace Waymark.Core.Agents;

/// <summary>
/// The caller's own place in a chain of delegated work, when the caller is an agent: its running task, how deep that task is, and the agents of
/// the tasks above it (its parent, the parent's parent, ...), nearest first.
/// </summary>
public sealed record AgentCallChain(long TaskId, long AgentId, int Depth, IReadOnlyList<long> AncestorAgentIds);

/// <summary>
/// The rules for giving work to an agent through the agents tool, and for waiting on it. Pure, so every case is tested on its own.
/// <para>
/// An MCP client (Claude Code, an orchestrator) may give work to any agent that is switched on. An agent may give work only to the agents the
/// owner listed as its delegates, never to itself, never to an agent already above it in the chain (A → B → A), and at most as many levels deep as
/// the owner allows (<see cref="DefaultMaxDepth"/> unless configured). Open work is bounded per task and per client, so a loop in a prompt cannot
/// flood the queue. Asking again in a conversation follows the same rules; its turns are not levels.
/// </para>
/// </summary>
public static class AgentDelegation
{
    public const int DefaultMaxDepth = 3;

    /// <summary>The deepest limit the owner can set: the store keeps levels 0 to 8.</summary>
    public const int HighestMaxDepth = 8;

    public const int MaxOpenPerTask = 10;
    public const int MaxOpenPerClient = 50;

    /// <summary>The longest a single call waits for a task to finish: inside the time a client gives one tool call. Call status again to wait longer.</summary>
    public const int MaxWaitSeconds = 45;

    // A wait-for chain longer than this is treated as a loop; agents never nest deeper than HighestMaxDepth, so this is only a guard.
    private const int MaxWalk = 64;

    /// <summary>Null when the caller may queue work for <paramref name="target"/>; otherwise the reason, worded for the model that asked.</summary>
    /// <param name="callerAgent">The calling agent, or null when an MCP client calls.</param>
    /// <param name="chain">The calling agent's place in the chain; null when an MCP client calls.</param>
    /// <param name="openRequested">Tasks the caller asked for that are still queued or running (per task for an agent, per client otherwise).</param>
    /// <param name="nameOf">An agent's name by id, for the list of agents the caller may call; null for an id that no longer exists.</param>
    /// <param name="maxDepth">How many levels deep agents may hand on work; 0 lets no agent hand on any.</param>
    public static string? RunRefusal(
        AgentDefinition? callerAgent,
        AgentCallChain? chain,
        AgentDefinition target,
        int openRequested,
        Func<long, string?> nameOf,
        int maxDepth = DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(nameOf);
        if (!target.Settings.Enabled)
        {
            return $"The agent '{target.Name}' is switched off. The owner switches it on in Waymark, under Base camp.";
        }

        if (callerAgent is null)
        {
            return openRequested >= MaxOpenPerClient
                ? $"You already have {openRequested} agent tasks queued or running, the most one client may have. Wait for some to finish (action status) or cancel some."
                : null;
        }

        if (maxDepth <= 0)
        {
            return "Agents may not give work to other agents in this Waymark (Waymark:Agents:MaxDepth is 0). Do the work yourself, or say in your answer what another agent should do.";
        }

        if (target.Id == callerAgent.Id)
        {
            return "An agent cannot give work to itself: it runs one task at a time, so the new task would wait behind the one asking for it. Do the work yourself.";
        }

        // An agent the caller made itself needs no place on the owner's list: the owner allowed the making.
        if (!MayCall(callerAgent, target))
        {
            var allowed = callerAgent.Settings.Delegates.Select(nameOf).OfType<string>().Order(StringComparer.Ordinal).ToList();
            return allowed.Count == 0
                ? $"The agent '{callerAgent.Name}' may not give work to other agents. The owner chooses which agents it may call, on its page."
                : $"The agent '{callerAgent.Name}' may not call '{target.Name}'. It may call: {string.Join(", ", allowed)}.";
        }

        if (chain is not null)
        {
            if (chain.AncestorAgentIds.Contains(target.Id))
            {
                return $"'{target.Name}' is already working on the task that led to yours, so calling it back would loop. Finish with what you have; your answer goes back to it.";
            }

            if (chain.Depth + 1 > maxDepth)
            {
                return $"Work is passed on at most {maxDepth} levels deep, and this task is already at level {chain.Depth}. Do the work yourself.";
            }
        }

        return openRequested >= MaxOpenPerTask
            ? $"This task already has {openRequested} agent tasks queued or running, the most one task may have. Wait for some to finish (action status) first."
            : null;
    }

    /// <summary>Whether an agent may give another one work at all: the owner listed it, or the caller made it.</summary>
    public static bool MayCall(AgentDefinition caller, AgentDefinition target)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(target);
        return caller.Id != target.Id && (caller.Settings.Delegates.Contains(target.Id) || target.MadeByAgentId == caller.Id);
    }

    /// <summary>
    /// Whether an agent waiting for a task of another agent would wait forever. Each agent runs one task at a time, so the awaited task can only
    /// start once its agent's current task ends; if that task waits (directly or through others) on a task of the waiting agent, nobody moves.
    /// The walk follows: awaited agent → its running task → the agent of the task that one waits for → ... and reports a deadlock when it comes
    /// back to the waiting agent.
    /// </summary>
    /// <param name="runningTaskOf">The task an agent is running now, or null when it is idle.</param>
    /// <param name="agentAwaitedBy">The agent of the task a running task is waiting for, or null when it waits for nothing.</param>
    public static bool WouldDeadlock(long waiterAgentId, long awaitedAgentId, Func<long, long?> runningTaskOf, Func<long, long?> agentAwaitedBy)
    {
        ArgumentNullException.ThrowIfNull(runningTaskOf);
        ArgumentNullException.ThrowIfNull(agentAwaitedBy);
        var agent = awaitedAgentId;
        for (var step = 0; step < MaxWalk; step++)
        {
            if (agent == waiterAgentId)
            {
                return true;
            }

            if (runningTaskOf(agent) is not { } running || agentAwaitedBy(running) is not { } next)
            {
                return false;
            }

            agent = next;
        }

        return true;
    }

    /// <summary>The priority of delegated work: "high" goes ahead of normal requests; anything else is normal.</summary>
    public static int PriorityOf(string? priority) =>
        string.Equals(priority?.Trim(), "high", StringComparison.OrdinalIgnoreCase) ? AgentPriorities.High : AgentPriorities.Normal;

    /// <summary>A wait in seconds clamped to 0 (do not wait) .. <see cref="MaxWaitSeconds"/>.</summary>
    public static int WaitSecondsOf(int? seconds) => Math.Clamp(seconds ?? 0, 0, MaxWaitSeconds);
}
