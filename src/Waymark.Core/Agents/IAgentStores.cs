namespace Waymark.Core.Agents;

/// <summary>The saved agents. Names are unique, ignoring case.</summary>
public interface IAgentStore
{
    Task<IReadOnlyList<AgentDefinition>> ListAsync(CancellationToken ct);

    Task<AgentDefinition?> GetAsync(long id, CancellationToken ct);

    Task<AgentDefinition?> GetByNameAsync(string name, CancellationToken ct);

    /// <summary>Null when the name is taken.</summary>
    Task<AgentDefinition?> CreateAsync(AgentSettings settings, string changedBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>Null when the agent does not exist or the new name belongs to another agent.</summary>
    Task<AgentDefinition?> UpdateAsync(long id, AgentSettings settings, string changedBy, DateTimeOffset now, CancellationToken ct);

    Task<bool> SetEnabledAsync(long id, bool enabled, string changedBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>Deletes the agent and, with it, its tasks and their transcripts.</summary>
    Task<bool> DeleteAsync(long id, CancellationToken ct);

    /// <summary>
    /// Creates (<paramref name="id"/> null) or replaces a built-in agent with its link to the manifest, in one write. Null when the name belongs to
    /// another agent, or the agent to replace no longer exists.
    /// </summary>
    Task<AgentDefinition?> SaveBuiltInAsync(long? id, AgentSettings settings, BuiltInAgentInfo info, string changedBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>Lets an agent create agents, or no longer. False when it does not exist.</summary>
    Task<bool> SetMayCreateAsync(long id, bool allowed, CancellationToken ct);

    /// <summary>
    /// Makes a temporary agent stay: its time ends, and it gets its own name and daily budget. Null when it is not temporary (any more), does not
    /// exist, or the name belongs to another agent. Of this, new work and its deletion exactly one happens first; the others see the result.
    /// </summary>
    Task<AgentDefinition?> KeepAsync(long id, string name, long dailyTokenBudget, string changedBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>Deletes the temporary agents whose idle time is over and that have no open work, with everything they did. Returns their ids and names.</summary>
    Task<IReadOnlyList<(long Id, string Name)>> DeleteIdleAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>What all temporary agents spent since the start of a UTC day, those already deleted included.</summary>
    Task<long> TemporaryTokensAsync(DateTimeOffset startOfDay, CancellationToken ct);

    /// <summary>What agents that are deleted by now, temporary or not, spent since the start of a UTC day: a day's total does not shrink with them.</summary>
    Task<long> DeletedTokensAsync(DateTimeOffset startOfDay, CancellationToken ct);

    /// <summary>An agent's settings over time, the newest first; empty until it is changed for the first time.</summary>
    Task<IReadOnlyList<AgentVersion>> ListVersionsAsync(long agentId, CancellationToken ct);
}

/// <summary>The queue and history of agent tasks with their transcripts.</summary>
public interface IAgentTaskStore
{
    /// <summary>
    /// Queues the task, or returns the waiting one with the same agent and dedupe key (Duplicate true). A task that opens a conversation creates it;
    /// one that continues a conversation becomes its next turn, or returns the turn still waiting or running (Duplicate true), so a conversation
    /// has one open turn at most. One that carries the owner's answer to a point marks the point as answered in the same write; when the point is no
    /// longer open, the task that already answers it is returned (Duplicate true).
    /// </summary>
    /// <exception cref="InvalidOperationException">The conversation to continue, or the point to answer, is gone.</exception>
    /// <exception cref="KeyNotFoundException">The agent no longer exists.</exception>
    Task<(AgentTask Task, bool Duplicate)> EnqueueAsync(NewAgentTask task, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Marks the next task running and returns it: highest priority, then oldest; only from an enabled agent that has no task running, and not
    /// from the agents left out (a provider without a key, a budget spent). Null when there is nothing to start.
    /// </summary>
    Task<AgentTask?> ClaimNextAsync(IReadOnlyCollection<long> excludedAgentIds, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Writes how a running task ended and, in the same write, the conversation it leaves (<see cref="AgentTaskOutcome.Thread"/>) and what its
    /// answer holds for the trail (<see cref="AgentTaskOutcome.Report"/>). False when it was no longer running; nothing is written then.
    /// </summary>
    Task<bool> CompleteAsync(long taskId, AgentTaskOutcome outcome, DateTimeOffset now, CancellationToken ct);

    /// <summary>Puts a running task back in the queue (Waymark stops while it runs). What it spent stays on record for its day. False when it was not running.</summary>
    Task<bool> RequeueAsync(long taskId, CancellationToken ct);

    /// <summary>Cancels a task that is still queued, recording why. False when it already started or ended.</summary>
    Task<bool> CancelQueuedAsync(long taskId, DateTimeOffset now, CancellationToken ct, AgentEndReason reason = AgentEndReason.CancelledByOwner);

    /// <summary>
    /// After a crash: tasks left running are queued again when they have had fewer than maxAttempts starts, and failed otherwise. Returns how many
    /// were found.
    /// </summary>
    Task<int> RecoverInterruptedAsync(int maxAttempts, DateTimeOffset now, CancellationToken ct);

    Task UpdateProgressAsync(long taskId, AgentUsage usage, int turns, int toolCalls, CancellationToken ct);

    Task<AgentTask?> GetAsync(long taskId, CancellationToken ct);

    Task<IReadOnlyList<AgentTask>> ListAsync(AgentTaskQuery query, CancellationToken ct);

    /// <summary>The chosen tasks, at most 500, in no set order; one that is no longer kept is left out.</summary>
    Task<IReadOnlyList<AgentTask>> ListByIdsAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct);

    /// <summary>The newest task of each piece of work, at most 1,000, without its answer (<see cref="AgentTask.Summary"/> is null): a list does not need it.</summary>
    Task<IReadOnlyList<AgentTask>> ListWorkAsync(AgentWorkQuery query, CancellationToken ct);
    /// <summary>One row per agent with tasks: waiting and running counts, the last end, and the tokens of the tasks started since the given moment.</summary>
    Task<IReadOnlyList<AgentTaskSummary>> SummarizeAsync(DateTimeOffset tokensSince, CancellationToken ct);

    /// <summary>Tokens of the agent's runs started at or after the moment, those of a task that was put back in the queue included.</summary>
    Task<long> TokensSinceAsync(long agentId, DateTimeOffset since, CancellationToken ct);

    /// <summary>The same tokens by the UTC day their run started, the oldest day first; a day without any is left out.</summary>
    Task<IReadOnlyList<AgentDayTokens>> TokensByDayAsync(long agentId, DateTimeOffset since, CancellationToken ct);

    Task AppendStepAsync(long taskId, AgentStep step, DateTimeOffset now, CancellationToken ct);

    /// <summary>In order; at most the given number, the first ones.</summary>
    Task<IReadOnlyList<StoredAgentStep>> ListStepsAsync(long taskId, int limit, CancellationToken ct);

    /// <summary>Deletes ended tasks that ended before the moment, with their transcripts, but no turn of a conversation that is still kept. Returns how many.</summary>
    Task<int> PruneAsync(DateTimeOffset endedBefore, CancellationToken ct);

    /// <summary>Queued or running tasks one client asked for (RequestedBy), or, with a parent, that one task asked for.</summary>
    Task<int> CountOpenAsync(string? requestedBy, long? parentTaskId, CancellationToken ct);

    /// <summary>
    /// Where a queued task stands: how many queued tasks of the same agent start before it (higher priority, or the same and older). Null when the
    /// task is not queued.
    /// </summary>
    Task<int?> AheadOfAsync(long taskId, CancellationToken ct);

    /// <summary>
    /// The queued and running tasks below one task: the work it handed on, the work those handed on, and so on, nearest first. The walk stops at a
    /// fixed depth, so a damaged parent link cannot make it loop.
    /// </summary>
    Task<IReadOnlyList<AgentTask>> ListOpenDescendantsAsync(long taskId, CancellationToken ct);

    /// <summary>The newest distinct prompts the owner gave one agent with Run (source manual), at most <paramref name="count"/>.</summary>
    Task<IReadOnlyList<string>> RecentPromptsAsync(long agentId, int count, CancellationToken ct);

    /// <summary>An agent's conversations, the one used last first, at most <paramref name="limit"/>; also those of which only the turns are left.</summary>
    Task<IReadOnlyList<AgentConversationSummary>> ListConversationsAsync(long agentId, int limit, CancellationToken ct);

    /// <summary>What an agent did on its own (jobs and events), the newest first, with how often since the given moment.</summary>
    Task<IReadOnlyList<AgentRoutine>> ListRoutinesAsync(long agentId, DateTimeOffset since, CancellationToken ct);

    /// <summary>Every running task with its newest call.</summary>
    Task<IReadOnlyList<AgentNow>> ListNowAsync(CancellationToken ct);

    /// <summary>A conversation, or null when there is none (never opened, or deleted after its time).</summary>
    Task<AgentThread?> GetThreadAsync(long threadId, CancellationToken ct);

    /// <summary>The saved messages of a conversation. They are stored encrypted, as they hold what the agent read.</summary>
    Task<AgentThreadHistory> ReadThreadHistoryAsync(long threadId, CancellationToken ct);

    /// <summary>Deletes conversations last used before the moment that have no open turn; their tasks and transcripts stay. Returns how many.</summary>
    Task<int> PruneThreadsAsync(DateTimeOffset lastUsedBefore, CancellationToken ct);
}

/// <param name="Cancelled">True when the task itself was cancelled or asked to stop.</param>
/// <param name="HandedOn">How many open tasks below it (work it had handed on) were cancelled with it.</param>
public sealed record AgentCancelOutcome(bool Cancelled, int HandedOn);

/// <summary>The one way work reaches agents: from the Agents page, a job, an MCP client or another agent.</summary>
public interface IAgentQueue
{
    Task<EnqueueOutcome> EnqueueAsync(NewAgentTask task, CancellationToken ct);

    /// <summary>
    /// The client or agent that asked for a task takes it back: a queued one is cancelled, a running one stopped, and with it every open task it
    /// handed on (they would only wait for an answer no one reads). False when it had already ended.
    /// </summary>
    Task<bool> CancelAsync(long taskId, CancellationToken ct);

    /// <summary>The owner does the same on a page; it also says how many handed-on tasks went with it.</summary>
    Task<AgentCancelOutcome> CancelTreeAsync(long taskId, CancellationToken ct);
}

/// <summary>The agents' jobs: their scheduled work, with when each ran last and runs next.</summary>
public interface IAgentJobStore
{
    /// <summary>Every job, or one agent's, by agent then name.</summary>
    Task<IReadOnlyList<AgentJob>> ListAsync(long? agentId, CancellationToken ct);

    Task<AgentJob?> GetAsync(long id, CancellationToken ct);

    /// <summary>Saves a new job with its first run. Null when the agent does not exist.</summary>
    Task<AgentJob?> CreateAsync(long agentId, AgentJobSettings settings, DateTimeOffset? nextRunUtc, string changedBy, DateTimeOffset now, CancellationToken ct);


    /// <summary>Saves a job that comes from a built-in agent's manifest (marked builtin). Null when the agent does not exist.</summary>
    Task<AgentJob?> CreateBuiltInAsync(long agentId, AgentJobSettings settings, DateTimeOffset? nextRunUtc, string changedBy, DateTimeOffset now, CancellationToken ct);
    /// <summary>Replaces a job's settings and next run. Null when the job does not exist.</summary>
    Task<AgentJob?> UpdateAsync(long id, AgentJobSettings settings, DateTimeOffset? nextRunUtc, string changedBy, DateTimeOffset now, CancellationToken ct);

    Task<bool> DeleteAsync(long id, CancellationToken ct);

    /// <summary>Enabled jobs whose next run has come, oldest due first, at most the limit.</summary>
    Task<IReadOnlyList<AgentJob>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken ct);

    /// <summary>Records that the job queued (or tried to queue) its task at <paramref name="ranUtc"/> and when it runs next.</summary>
    Task<bool> MarkRunAsync(long id, DateTimeOffset ranUtc, DateTimeOffset? nextRunUtc, CancellationToken ct);
}
