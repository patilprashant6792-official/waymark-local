using Dapper;
using Waymark.Core.Agents;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

/// <summary>What the agents cost, in SQLite: one row per start of a task, model and way it was priced (migration 051).</summary>
public sealed class AgentCostStore(ISqliteConnectionFactory connections, IWriteQueue writes) : IAgentCostStore
{
    private const string Select =
        "SELECT c.task_id, c.started_utc, c.agent_id, COALESCE(a.name, c.agent_name) AS agent_name, a.id IS NULL AS agent_gone, c.provider, c.model, c.state, c.result, c.requests, " +
        "c.input_tokens, c.output_tokens, c.cache_read_tokens, c.cache_write_tokens, c.input_cost, c.output_cost, c.cache_read_cost, c.cache_write_cost " +
        "FROM agent_costs c LEFT JOIN agents a ON a.id = c.agent_id ";

    private const string AddUp =
        " ON CONFLICT (task_id, started_utc, model, state) DO UPDATE SET requests = requests + excluded.requests, " +
        "input_tokens = input_tokens + excluded.input_tokens, output_tokens = output_tokens + excluded.output_tokens, " +
        "cache_read_tokens = cache_read_tokens + excluded.cache_read_tokens, cache_write_tokens = cache_write_tokens + excluded.cache_write_tokens, " +
        "input_cost = input_cost + excluded.input_cost, output_cost = output_cost + excluded.output_cost, " +
        "cache_read_cost = cache_read_cost + excluded.cache_read_cost, cache_write_cost = cache_write_cost + excluded.cache_write_cost, updated_utc = excluded.updated_utc";

    public Task AddAsync(NewAgentCost cost, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cost);
        return writes.RunAsync(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO agent_costs (task_id, started_utc, model, state, provider, agent_id, agent_name, requests, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, " +
                "input_cost, output_cost, cache_read_cost, cache_write_cost, updated_utc) " +
                "VALUES (@taskId, @started, @model, @state, @provider, @agentId, @agentName, @requests, @input, @output, @cacheRead, @cacheWrite, @inputCost, @outputCost, @readCost, @writeCost, @now)" + AddUp,
                new
                {
                    taskId = cost.TaskId,
                    started = Timestamp.Format(cost.StartedUtc),
                    model = cost.Model,
                    state = EnumText.ToDb(cost.State),
                    provider = cost.Provider,
                    agentId = cost.AgentId,
                    agentName = cost.AgentName,
                    requests = cost.Requests,
                    input = cost.Usage.InputTokens,
                    output = cost.Usage.OutputTokens,
                    cacheRead = cost.Usage.CacheReadTokens,
                    cacheWrite = cost.Usage.CacheWriteTokens,
                    inputCost = cost.Cost.Input,
                    outputCost = cost.Cost.Output,
                    readCost = cost.Cost.CacheRead,
                    writeCost = cost.Cost.CacheWrite,
                    now = Timestamp.Format(now),
                },
                tx,
                cancellationToken: k)),
            ct);
    }

    public async Task<IReadOnlyList<AgentCostEntry>> ListAsync(DateTimeOffset since, DateTimeOffset? until, long? agentId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<CostRow>(new CommandDefinition(
            Select + "WHERE c.started_utc >= @since AND (@until IS NULL OR c.started_utc < @until) AND (@agentId IS NULL OR c.agent_id = @agentId) ORDER BY c.started_utc, c.task_id",
            new { since = Timestamp.Format(since), until = Timestamp.FormatNullable(until), agentId },
            cancellationToken: ct));
        return [.. rows.Select(ToEntry)];
    }

    public async Task<IReadOnlyList<AgentCostEntry>> ListByTaskAsync(long taskId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<CostRow>(new CommandDefinition(Select + "WHERE c.task_id = @taskId ORDER BY c.started_utc, c.model", new { taskId }, cancellationToken: ct));
        return [.. rows.Select(ToEntry)];
    }

    public async Task<IReadOnlyList<AgentModelKey>> UnpricedAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<KeyRow>(new CommandDefinition("SELECT DISTINCT provider, model FROM agent_costs WHERE state = 'none' ORDER BY provider, model", cancellationToken: ct));
        return [.. rows.Select(row => new AgentModelKey(row.Provider, row.Model))];
    }

    public Task<int> EstimateAsync(AgentModelKey model, ModelRates rates, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(rates);
        return writes.ExecuteAsync<int>(async (connection, tx, k) =>
        {
            var key = new { provider = model.Provider, model = model.Model };
            var rows = (await connection.QueryAsync<CostRow>(new CommandDefinition(Select + "WHERE c.state = 'none' AND c.provider = @provider AND c.model = @model", key, tx, cancellationToken: k))).ToList();
            foreach (var row in rows)
            {
                var cost = rates.CostOf(UsageOf(row));
                // A part of the same start may have been priced this way before: both are one estimate.
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO agent_costs (task_id, started_utc, model, state, provider, agent_id, agent_name, result, requests, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, " +
                    "input_cost, output_cost, cache_read_cost, cache_write_cost, updated_utc) " +
                    "SELECT task_id, started_utc, model, 'estimate', provider, agent_id, agent_name, result, requests, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, " +
                    "@input, @output, @read, @write, @now FROM agent_costs WHERE task_id = @taskId AND started_utc = @started AND model = @model AND state = 'none'" + AddUp,
                    new { input = cost.Input, output = cost.Output, read = cost.CacheRead, write = cost.CacheWrite, now = Timestamp.Format(now), taskId = row.TaskId, started = row.StartedUtc, model = model.Model },
                    tx,
                    cancellationToken: k));
            }

            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM agent_costs WHERE state = 'none' AND provider = @provider AND model = @model", key, tx, cancellationToken: k));
            return rows.Count;
        }, ct);
    }

    private static AgentUsage UsageOf(CostRow row) => new(row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheWriteTokens);

    private static AgentCostEntry ToEntry(CostRow row) => new(
        row.TaskId,
        Timestamp.Parse(row.StartedUtc),
        row.AgentId,
        row.AgentName,
        row.AgentGone != 0,
        row.Provider,
        row.Model,
        EnumText.FromDb<AgentCostState>(row.State),
        EnumText.FromDb<AgentCostResult>(row.Result),
        UsageOf(row),
        new AgentCostParts(row.InputCost, row.OutputCost, row.CacheReadCost, row.CacheWriteCost),
        (int)row.Requests);

    private sealed class CostRow
    {
        public long TaskId { get; set; }

        public string StartedUtc { get; set; } = string.Empty;

        public long AgentId { get; set; }

        public string AgentName { get; set; } = string.Empty;

        public long AgentGone { get; set; }

        public string Provider { get; set; } = string.Empty;

        public string Model { get; set; } = string.Empty;

        public string State { get; set; } = string.Empty;

        public string Result { get; set; } = string.Empty;

        public long Requests { get; set; }

        public long InputTokens { get; set; }

        public long OutputTokens { get; set; }

        public long CacheReadTokens { get; set; }

        public long CacheWriteTokens { get; set; }

        public long InputCost { get; set; }

        public long OutputCost { get; set; }

        public long CacheReadCost { get; set; }

        public long CacheWriteCost { get; set; }
    }

    private sealed class KeyRow
    {
        public string Provider { get; set; } = string.Empty;

        public string Model { get; set; } = string.Empty;
    }
}
