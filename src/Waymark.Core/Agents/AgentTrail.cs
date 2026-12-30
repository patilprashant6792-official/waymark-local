namespace Waymark.Core.Agents;

/// <summary>One piece of agent work that ended, at its place on the trail.</summary>
/// <param name="No">Counts the endings in the order they were written, whatever the clocks said. A number is never used again.</param>
/// <param name="Quiet">It started by itself and found nothing worth the owner's time.</param>
/// <param name="Task">Its question and answer are shortened: a list of runs shows their beginning.</param>
public sealed record AgentTrailRun(long No, bool Quiet, AgentTask Task);

/// <summary>How many runs ended after a number, how many of them were quiet, and by how many agents.</summary>
public sealed record AgentTrailCount(int Runs, int Quiet, int Agents);

/// <summary>How far the owner has read: every run up to No. Previous is where they stood before the visit that moved it.</summary>
public sealed record AgentTrailPlace(long No, DateTimeOffset AtUtc, long? PreviousNo, DateTimeOffset? PreviousUtc);

public enum AgentPointStatus
{
    /// <summary>Waits for the owner.</summary>
    Open,

    /// <summary>The owner answered, and the task that acts on it has not ended.</summary>
    Answered,

    /// <summary>Done: the owner said so, or the answer's task succeeded.</summary>
    Settled
}

/// <summary>Something an agent could not settle itself and left for the owner.</summary>
/// <param name="Workspace">Where the run worked; null for work in no workspace.</param>
/// <param name="TaskId">The newest run that left it; null once that run is no longer kept.</param>
/// <param name="Answer">What the owner answered last. On an open point: the answer did not settle it.</param>
/// <param name="AnswerTaskId">The task that acted, or acts, on that answer.</param>
public sealed record AgentPoint(
    long Id,
    long AgentId,
    string AgentName,
    string? Workspace,
    long? TaskId,
    string Text,
    AgentPointStatus Status,
    string? Answer,
    long? AnswerTaskId,
    DateTimeOffset CreatedUtc,
    DateTimeOffset SeenUtc,
    DateTimeOffset? SettledUtc);

/// <summary>On a new task: it carries the owner's answer to this point.</summary>
public sealed record AgentPointAnswer(long PointId, string Text);

/// <summary>What Waymark reads out of a finished run's answer: whether it was a quiet check, and what it left for the owner.</summary>
public sealed record AgentReport(bool Quiet, IReadOnlyList<string> Points);

/// <summary>The trail of the Agents page: the runs in the order they ended, how far the owner has read, and the points agents left.</summary>
public interface IAgentTrailStore
{
    /// <summary>The newest runs after one number and, when given, before another, in the order they ended.</summary>
    Task<IReadOnlyList<AgentTrailRun>> ListAsync(long after, long? before, int limit, CancellationToken ct);

    /// <summary>The runs of these tasks, in the order they ended; a task that has not ended has none.</summary>
    Task<IReadOnlyList<AgentTrailRun>> ListByTasksAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct);

    Task<AgentTrailCount> CountAsync(long after, CancellationToken ct);

    /// <summary>The number to start after to see every run that ended at or after a time.</summary>
    Task<long> BeforeAsync(DateTimeOffset since, CancellationToken ct);

    /// <summary>The last runs of every agent that ended since a time, at most this many each, in the order they ended.</summary>
    Task<IReadOnlyList<AgentTrailRun>> RecentByAgentAsync(DateTimeOffset since, int perAgent, CancellationToken ct);

    /// <summary>The transcripts of these tasks without their long texts: what each line is, its tool and whether it failed.</summary>
    Task<IReadOnlyDictionary<long, IReadOnlyList<StoredAgentStep>>> OutlinesAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct);

    Task<AgentTrailPlace?> PlaceAsync(CancellationToken ct);

    /// <summary>
    /// Moves the owner's place forward to a number, never back; false when it was already there. The place before is kept, and moves made since
    /// <paramref name="visitStart"/> are one visit with one place before it.
    /// </summary>
    Task<bool> MoveForwardAsync(long no, DateTimeOffset now, DateTimeOffset visitStart, CancellationToken ct);

    /// <summary>Puts the place back to where it was before the last visit; false when there is nothing to go back to.</summary>
    Task<bool> PutBackAsync(CancellationToken ct);

    /// <summary>The open points, the ones left last first.</summary>
    /// <param name="agentId">Only this agent's.</param>
    /// <param name="workspace">Only the ones of work here; empty for work in no workspace, null for any.</param>
    Task<IReadOnlyList<AgentPoint>> OpenPointsAsync(long? agentId, string? workspace, int limit, CancellationToken ct);

    Task<int> CountOpenPointsAsync(CancellationToken ct);

    Task<AgentPoint?> GetPointAsync(long pointId, CancellationToken ct);

    /// <summary>Marks an open point as done; false when it was not open.</summary>
    Task<bool> SettlePointAsync(long pointId, DateTimeOffset now, CancellationToken ct);

    /// <summary>Takes that back; false when the point was not settled.</summary>
    Task<bool> ReopenPointAsync(long pointId, CancellationToken ct);

    /// <summary>Removes points settled before a time that no run has left again since; open ones stay.</summary>
    Task<int> PrunePointsAsync(DateTimeOffset settledBefore, CancellationToken ct);
}
