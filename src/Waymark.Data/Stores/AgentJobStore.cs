using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

public sealed class AgentJobStore(ISqliteConnectionFactory connections, IWriteQueue writes) : IAgentJobStore
{
    private const string Columns =
        "id, agent_id, name, cron, every_minutes, time_zone, prompt, workspace, enabled, last_run_utc, next_run_utc, created_utc, updated_utc, changed_by, builtin";

    public async Task<IReadOnlyList<AgentJob>> ListAsync(long? agentId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<JobRow>(new CommandDefinition(
            $"SELECT {Columns} FROM agent_jobs WHERE (@agentId IS NULL OR agent_id = @agentId) ORDER BY agent_id, name, id",
            new { agentId },
            cancellationToken: ct));
        return [.. rows.Select(ToJob)];
    }

    public async Task<AgentJob?> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<JobRow>(new CommandDefinition($"SELECT {Columns} FROM agent_jobs WHERE id = @id", new { id }, cancellationToken: ct));
        return row is null ? null : ToJob(row);
    }

    public Task<AgentJob?> CreateAsync(long agentId, AgentJobSettings settings, DateTimeOffset? nextRunUtc, string changedBy, DateTimeOffset now, CancellationToken ct) =>
        InsertAsync(agentId, settings, nextRunUtc, changedBy, now, builtIn: false, ct);

    public Task<AgentJob?> CreateBuiltInAsync(long agentId, AgentJobSettings settings, DateTimeOffset? nextRunUtc, string changedBy, DateTimeOffset now, CancellationToken ct) =>
        InsertAsync(agentId, settings, nextRunUtc, changedBy, now, builtIn: true, ct);

    private Task<AgentJob?> InsertAsync(long agentId, AgentJobSettings settings, DateTimeOffset? nextRunUtc, string changedBy, DateTimeOffset now, bool builtIn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<AgentJob?>(async (connection, tx, k) =>
        {
            var exists = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*) FROM agents WHERE id = @agentId", new { agentId }, tx, cancellationToken: k));
            if (exists == 0)
            {
                return null;
            }

            var parameters = new DynamicParameters(Parameters(settings, nextRunUtc, changedBy, now));
            parameters.Add("agentId", agentId);
            parameters.Add("builtin", builtIn ? 1 : 0);
            var id = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "INSERT INTO agent_jobs (agent_id, name, cron, every_minutes, time_zone, prompt, workspace, enabled, next_run_utc, created_utc, updated_utc, changed_by, builtin) " +
                "VALUES (@agentId, @name, @cron, @every, @zone, @prompt, @workspace, @enabled, @next, @now, @now, @changedBy, @builtin) RETURNING id",
                parameters,
                tx,
                cancellationToken: k));
            return await ReadAsync(connection, tx, id, k);
        }, ct);
    }

    public Task<AgentJob?> UpdateAsync(long id, AgentJobSettings settings, DateTimeOffset? nextRunUtc, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<AgentJob?>(async (connection, tx, k) =>
        {
            var parameters = new DynamicParameters(Parameters(settings, nextRunUtc, changedBy, now));
            parameters.Add("id", id);
            var changed = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_jobs SET name = @name, cron = @cron, every_minutes = @every, time_zone = @zone, prompt = @prompt, workspace = @workspace, " +
                "enabled = @enabled, next_run_utc = @next, updated_utc = @now, changed_by = @changedBy WHERE id = @id",
                parameters,
                tx,
                cancellationToken: k));
            return changed == 0 ? null : await ReadAsync(connection, tx, id, k);
        }, ct);
    }

    public Task<bool> DeleteAsync(long id, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM agent_jobs WHERE id = @id", new { id }, tx, cancellationToken: k)) > 0,
            ct);

    public async Task<IReadOnlyList<AgentJob>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<JobRow>(new CommandDefinition(
            $"SELECT {Columns} FROM agent_jobs WHERE enabled = 1 AND next_run_utc IS NOT NULL AND next_run_utc <= @now ORDER BY next_run_utc, id LIMIT @limit",
            new { now = Timestamp.Format(now), limit },
            cancellationToken: ct));
        return [.. rows.Select(ToJob)];
    }

    public Task<bool> MarkRunAsync(long id, DateTimeOffset ranUtc, DateTimeOffset? nextRunUtc, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_jobs SET last_run_utc = @ran, next_run_utc = @next WHERE id = @id",
                new { id, ran = Timestamp.Format(ranUtc), next = nextRunUtc is { } next ? Timestamp.Format(next) : null },
                tx,
                cancellationToken: k)) > 0,
            ct);

    private static async Task<AgentJob?> ReadAsync(SqliteConnection connection, SqliteTransaction tx, long id, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<JobRow>(new CommandDefinition($"SELECT {Columns} FROM agent_jobs WHERE id = @id", new { id }, tx, cancellationToken: ct));
        return row is null ? null : ToJob(row);
    }

    private static object Parameters(AgentJobSettings settings, DateTimeOffset? nextRunUtc, string changedBy, DateTimeOffset now) => new
    {
        name = settings.Name,
        cron = settings.Cron,
        every = settings.EveryMinutes,
        zone = settings.TimeZone,
        prompt = settings.Prompt,
        workspace = settings.Workspace,
        enabled = settings.Enabled ? 1 : 0,
        next = nextRunUtc is { } next ? Timestamp.Format(next) : null,
        now = Timestamp.Format(now),
        changedBy,
    };

    private static AgentJob ToJob(JobRow row) => new(
        row.Id,
        row.AgentId,
        new AgentJobSettings(row.Name, row.Cron, row.EveryMinutes is { } every ? (int)every : null, row.TimeZone, row.Prompt, row.Workspace, row.Enabled != 0),
        Timestamp.ParseNullable(row.LastRunUtc),
        Timestamp.ParseNullable(row.NextRunUtc),
        Timestamp.Parse(row.CreatedUtc),
        Timestamp.Parse(row.UpdatedUtc),
        row.ChangedBy,
        row.Builtin != 0);

    private sealed class JobRow
    {
        public long Id { get; set; }

        public long AgentId { get; set; }

        public string Name { get; set; } = string.Empty;

        public string? Cron { get; set; }

        public long? EveryMinutes { get; set; }

        public string TimeZone { get; set; } = string.Empty;

        public string Prompt { get; set; } = string.Empty;

        public string? Workspace { get; set; }

        public long Enabled { get; set; }

        public string? LastRunUtc { get; set; }

        public string? NextRunUtc { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;

        public string UpdatedUtc { get; set; } = string.Empty;

        public string ChangedBy { get; set; } = string.Empty;

        public long Builtin { get; set; }
    }
}
