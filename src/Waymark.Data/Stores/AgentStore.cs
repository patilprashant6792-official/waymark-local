using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

public sealed partial class AgentStore(ISqliteConnectionFactory connections, IWriteQueue writes) : IAgentStore
{
    /// <summary>The id of a new agent: never one an agent had before, because ids are kept in other places (whom an agent may call, audit rows).</summary>
    internal const string NextId =
        "(SELECT MAX(COALESCE((SELECT MAX(id) FROM agents), 0), COALESCE((SELECT last_id FROM agent_id_floors WHERE name = 'agents'), 0)) + 1)";

    private const string Columns =
        "id, name, description, provider, model, instructions, tools_json, workspaces_json, approval_mode, max_turns, " +
        "task_timeout_seconds, daily_token_budget, delegates_json, enabled, kind, created_utc, updated_utc, changed_by, builtin_id, builtin_version, builtin_retired, " +
        "connector_id, connector_access, connector_main, made_by, made_by_agent_id, idle_minutes, may_create, news";

    public async Task<IReadOnlyList<AgentDefinition>> ListAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<AgentRow>(new CommandDefinition($"SELECT {Columns} FROM agents ORDER BY name", cancellationToken: ct));
        return [.. rows.Select(ToAgent)];
    }

    public async Task<AgentDefinition?> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition($"SELECT {Columns} FROM agents WHERE id = @id", new { id }, cancellationToken: ct));
        return row is null ? null : ToAgent(row);
    }

    public async Task<AgentDefinition?> GetByNameAsync(string name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition($"SELECT {Columns} FROM agents WHERE name = @name", new { name }, cancellationToken: ct));
        return row is null ? null : ToAgent(row);
    }

    public Task<AgentDefinition?> CreateAsync(AgentSettings settings, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<AgentDefinition?>(async (connection, tx, k) =>
        {
            if (await NameTakenAsync(connection, tx, settings.Name, null, k))
            {
                return null;
            }

            var id = await InsertAsync(connection, tx, settings, changedBy, now, k);
            return await ReadAsync(connection, tx, id, k);
        }, ct);
    }

    /// <summary>Adds the agent inside a write that may do more; the caller has checked that the name is free.</summary>
    internal static Task<long> InsertAsync(SqliteConnection connection, SqliteTransaction tx, AgentSettings settings, string changedBy, DateTimeOffset now, CancellationToken ct) =>
        connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO agents (id, name, description, provider, model, instructions, tools_json, workspaces_json, approval_mode, max_turns, " +
            "task_timeout_seconds, daily_token_budget, delegates_json, enabled, kind, news, created_utc, updated_utc, changed_by) " +
            $"VALUES ({NextId}, @name, @description, @provider, @model, @instructions, @tools, @workspaces, @mode, @maxTurns, @timeout, " +
            "@budget, @delegates, @enabled, @kind, @news, @now, @now, @changedBy) RETURNING id",
            Parameters(settings, changedBy, now),
            tx,
            cancellationToken: ct));

    public Task<AgentDefinition?> UpdateAsync(long id, AgentSettings settings, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<AgentDefinition?>(async (connection, tx, k) =>
        {
            if (await NameTakenAsync(connection, tx, settings.Name, id, k))
            {
                return null;
            }

            var before = await ReadAsync(connection, tx, id, k);
            var parameters = new DynamicParameters(Parameters(settings, changedBy, now));
            parameters.Add("id", id);
            var changed = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agents SET name = @name, description = @description, provider = @provider, model = @model, instructions = @instructions, " +
                "tools_json = @tools, workspaces_json = @workspaces, approval_mode = @mode, max_turns = @maxTurns, " +
                "task_timeout_seconds = @timeout, daily_token_budget = @budget, delegates_json = @delegates, enabled = @enabled, kind = @kind, news = @news, updated_utc = @now, " +
                "changed_by = @changedBy WHERE id = @id",
                parameters,
                tx,
                cancellationToken: k));
            var after = changed == 0 ? null : await ReadAsync(connection, tx, id, k);
            if (before is not null && after is not null)
            {
                await RecordVersionsAsync(connection, tx, before, after, k);
            }

            return after;
        }, ct);
    }

    public Task<bool> SetEnabledAsync(long id, bool enabled, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agents SET enabled = @enabled, updated_utc = @now, changed_by = @changedBy WHERE id = @id",
                new { id, enabled = enabled ? 1 : 0, now = Timestamp.Format(now), changedBy },
                tx,
                cancellationToken: k)) > 0,
            ct);
    }

    public Task<bool> DeleteAsync(long id, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM agents WHERE id = @id", new { id }, tx, cancellationToken: k)) > 0,
            ct);

    public Task<AgentDefinition?> SaveBuiltInAsync(long? id, AgentSettings settings, BuiltInAgentInfo info, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<AgentDefinition?>(async (connection, tx, k) =>
        {
            if (await NameTakenAsync(connection, tx, settings.Name, id, k))
            {
                return null;
            }

            var parameters = new DynamicParameters(Parameters(settings, changedBy, now));
            parameters.Add("builtinId", info.Id);
            parameters.Add("builtinVersion", info.Version);
            parameters.Add("builtinRetired", info.Retired ? 1 : 0);
            long target;
            if (id is { } existing)
            {
                parameters.Add("id", existing);
                var changed = await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE agents SET name = @name, description = @description, provider = @provider, model = @model, instructions = @instructions, " +
                    "tools_json = @tools, workspaces_json = @workspaces, approval_mode = @mode, max_turns = @maxTurns, " +
                    "task_timeout_seconds = @timeout, daily_token_budget = @budget, delegates_json = @delegates, enabled = @enabled, kind = @kind, news = @news, updated_utc = @now, " +
                    "changed_by = @changedBy, builtin_id = @builtinId, builtin_version = @builtinVersion, builtin_retired = @builtinRetired WHERE id = @id",
                    parameters,
                    tx,
                    cancellationToken: k));
                if (changed == 0)
                {
                    return null;
                }

                target = existing;
            }
            else
            {
                target = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                    "INSERT INTO agents (id, name, description, provider, model, instructions, tools_json, workspaces_json, approval_mode, max_turns, " +
                    "task_timeout_seconds, daily_token_budget, delegates_json, enabled, kind, news, created_utc, updated_utc, changed_by, " +
                    "builtin_id, builtin_version, builtin_retired) " +
                    $"VALUES ({NextId}, @name, @description, @provider, @model, @instructions, @tools, @workspaces, @mode, @maxTurns, @timeout, " +
                    "@budget, @delegates, @enabled, @kind, @news, @now, @now, @changedBy, @builtinId, @builtinVersion, @builtinRetired) " +
                    "RETURNING id",
                    parameters,
                    tx,
                    cancellationToken: k));
            }

            return await ReadAsync(connection, tx, target, k);
        }, ct);
    }

    internal static async Task<bool> NameTakenAsync(SqliteConnection connection, SqliteTransaction tx, string name, long? exceptId, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM agents WHERE name = @name AND (@exceptId IS NULL OR id <> @exceptId)",
            new { name, exceptId },
            tx,
            cancellationToken: ct)) > 0;

    private static async Task<AgentDefinition?> ReadAsync(SqliteConnection connection, SqliteTransaction tx, long id, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<AgentRow>(new CommandDefinition($"SELECT {Columns} FROM agents WHERE id = @id", new { id }, tx, cancellationToken: ct));
        return row is null ? null : ToAgent(row);
    }

    private static object Parameters(AgentSettings settings, string changedBy, DateTimeOffset now) => new
    {
        name = settings.Name,
        description = settings.Description,
        provider = settings.Provider,
        model = settings.Model,
        instructions = settings.Instructions,
        tools = JsonSerializer.Serialize(settings.Tools),
        workspaces = JsonSerializer.Serialize(settings.Workspaces),
        mode = EnumText.ToDb(settings.ApprovalMode),
        maxTurns = settings.Limits.MaxTurns,
        timeout = settings.Limits.TaskTimeoutSeconds,
        budget = settings.Limits.DailyTokenBudget,
        delegates = JsonSerializer.Serialize(settings.Delegates),
        enabled = settings.Enabled ? 1 : 0,
        kind = EnumText.ToDb(settings.Kind),
        news = settings.News,
        now = Timestamp.Format(now),
        changedBy,
    };

    private static AgentDefinition ToAgent(AgentRow row)
    {
        var settings = new AgentSettings(
            row.Name,
            row.Description,
            row.Provider,
            row.Model,
            row.Instructions,
            ReadList<string>(row.ToolsJson),
            ReadList<string>(row.WorkspacesJson),
            EnumText.FromDb<AgentApprovalMode>(row.ApprovalMode),
            new AgentLimits((int)row.MaxTurns, (int)row.TaskTimeoutSeconds, row.DailyTokenBudget),
            ReadList<long>(row.DelegatesJson),
            row.Enabled != 0,
            EnumText.FromDb<AgentKind>(row.Kind),
            row.News);
        var builtIn = row.BuiltinId is { Length: > 0 } builtInId ? new BuiltInAgentInfo(builtInId, (int)(row.BuiltinVersion ?? 0), row.BuiltinRetired != 0) : null;
        var access = row.ConnectorAccess is { Length: > 0 } stored ? EnumText.FromDb<ConnectorAccess>(stored) : ConnectorAccess.Look;
        return new AgentDefinition(
            row.Id, settings, Timestamp.Parse(row.CreatedUtc), Timestamp.Parse(row.UpdatedUtc), row.ChangedBy, builtIn, row.ConnectorId, access, row.ConnectorMain != 0,
            row.MadeBy, row.MadeByAgentId, (int?)row.IdleMinutes, row.MayCreate != 0);
    }

    // A list that cannot be read is empty rather than an exception: the editor shows it and the owner saves it again.
    private static IReadOnlyList<T> ReadList<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class AgentRow
    {
        public long Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public string Provider { get; set; } = string.Empty;

        public string Model { get; set; } = string.Empty;

        public string Instructions { get; set; } = string.Empty;

        public string ToolsJson { get; set; } = "[]";

        public string WorkspacesJson { get; set; } = "[]";

        public string ApprovalMode { get; set; } = "auto";

        public long MaxTurns { get; set; }

        public long TaskTimeoutSeconds { get; set; }

        public long DailyTokenBudget { get; set; }

        public string DelegatesJson { get; set; } = "[]";

        public long Enabled { get; set; }

        public string Kind { get; set; } = "task";
        public string CreatedUtc { get; set; } = string.Empty;

        public string UpdatedUtc { get; set; } = string.Empty;

        public string ChangedBy { get; set; } = string.Empty;

        public string? BuiltinId { get; set; }

        public long? BuiltinVersion { get; set; }

        public long BuiltinRetired { get; set; }

        public long? ConnectorId { get; set; }

        public string? ConnectorAccess { get; set; }

        public long ConnectorMain { get; set; }

        public string? MadeBy { get; set; }

        public long? MadeByAgentId { get; set; }

        public long? IdleMinutes { get; set; }

        public long MayCreate { get; set; }

        public string News { get; set; } = string.Empty;
    }
}
