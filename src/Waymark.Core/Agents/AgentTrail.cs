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

/// <summary>What Waymark reads out of a finished run's answer: whether it was a quiet check, and what it asks the owner.</summary>
/// <param name="Update">Handed to the agent that keeps the wall when the run handed in none itself; null when there is nothing to tell.</param>
public sealed record AgentReport(bool Quiet, IReadOnlyList<string> Points, AgentUpdate? Update = null);

/// <summary>What a run did, for the wall: one line, and the words under it.</summary>
public sealed record AgentUpdate(string Title, string Body);

/// <summary>The trail of the Agents page: the runs in the order they ended, and how far the owner has read.</summary>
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
}
