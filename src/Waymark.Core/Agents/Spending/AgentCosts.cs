namespace Waymark.Core.Agents;

/// <summary>A cost in billionths of a US dollar, by the kind of token that was paid for.</summary>
public sealed record AgentCostParts(long Input, long Output, long CacheRead, long CacheWrite)
{
    public static AgentCostParts Zero { get; } = new(0, 0, 0, 0);

    public long Total => Input + Output + CacheRead + CacheWrite;

    public AgentCostParts Add(AgentCostParts other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new AgentCostParts(Input + other.Input, Output + other.Output, CacheRead + other.CacheRead, CacheWrite + other.CacheWrite);
    }
}

/// <summary>What a piece of work cost so far.</summary>
/// <param name="Nanos">Billionths of a US dollar, of everything that could be priced.</param>
/// <param name="Estimated">Some of it ran before its price was known, and was priced later.</param>
/// <param name="Unpriced">Some of it ran on a model whose price nobody knows, and is not in the figure.</param>
public sealed record AgentCost(long Nanos, bool Estimated = false, bool Unpriced = false);

/// <summary>Where the price of a stored cost comes from.</summary>
public enum AgentCostState
{
    /// <summary>Priced when it ran, request by request.</summary>
    Live,

    /// <summary>Priced afterwards: what was known of the run is its tokens and its model.</summary>
    Estimate,

    /// <summary>No price is known for its model yet.</summary>
    None
}

/// <summary>What came of the run that was paid for.</summary>
public enum AgentCostResult
{
    /// <summary>It has not ended.</summary>
    Open,

    /// <summary>It did or found something.</summary>
    Useful,

    /// <summary>It started by itself and found nothing new.</summary>
    Quiet,

    /// <summary>It failed or was cancelled.</summary>
    Failed
}

/// <summary>What a running task just spent: the requests of one reply, already added up.</summary>
/// <param name="StartedUtc">When this start of the task began; a task that was interrupted and started again has a cost for each.</param>
public sealed record NewAgentCost(
    long TaskId,
    DateTimeOffset StartedUtc,
    long AgentId,
    string AgentName,
    string Provider,
    string Model,
    AgentCostState State,
    AgentUsage Usage,
    AgentCostParts Cost,
    int Requests);

/// <summary>What one start of a task cost on one model. It stays when the task is removed or its agent deleted.</summary>
/// <param name="AgentName">What the agent is called now, or was when it was deleted.</param>
/// <param name="AgentGone">The agent was deleted since.</param>
public sealed record AgentCostEntry(
    long TaskId,
    DateTimeOffset StartedUtc,
    long AgentId,
    string AgentName,
    bool AgentGone,
    string Provider,
    string Model,
    AgentCostState State,
    AgentCostResult Result,
    AgentUsage Usage,
    AgentCostParts Cost,
    int Requests);

/// <summary>A model of a provider.</summary>
public sealed record AgentModelKey(string Provider, string Model);

/// <summary>What the agents cost. Only the stores and migration 051 write here; how a run ended is filled in by triggers on the tables of the runs.</summary>
public interface IAgentCostStore
{
    Task AddAsync(NewAgentCost cost, DateTimeOffset now, CancellationToken ct);

    /// <summary>Everything that started in a stretch of time, for one agent or for all, oldest first.</summary>
    /// <param name="until">Not included; null for no end.</param>
    Task<IReadOnlyList<AgentCostEntry>> ListAsync(DateTimeOffset since, DateTimeOffset? until, long? agentId, CancellationToken ct);

    Task<IReadOnlyList<AgentCostEntry>> ListByTaskAsync(long taskId, CancellationToken ct);

    /// <summary>The models with runs nobody could price yet.</summary>
    Task<IReadOnlyList<AgentModelKey>> UnpricedAsync(CancellationToken ct);

    /// <summary>Prices what ran on a model without a price, as an estimate; the number of costs it priced.</summary>
    Task<int> EstimateAsync(AgentModelKey model, ModelRates rates, DateTimeOffset now, CancellationToken ct);
}
