using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Core.Security;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

public sealed class ConnectorStore(ISqliteConnectionFactory connections, IWriteQueue writes, IFieldProtector protector) : IConnectorStore
{
    private const string Columns = "id, slug, source, name, does, changes, address, sign_in, state, state_detail, tools_read_utc, created_utc, updated_utc, show_window";

    public async Task<IReadOnlyList<Connector>> ListAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<ConnectorRow>(new CommandDefinition($"SELECT {Columns} FROM connectors ORDER BY name", cancellationToken: ct));
        return [.. rows.Select(ToConnector)];
    }

    public async Task<Connector?> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<ConnectorRow>(new CommandDefinition($"SELECT {Columns} FROM connectors WHERE id = @id", new { id }, cancellationToken: ct));
        return row is null ? null : ToConnector(row);
    }

    public async Task<Connector?> GetBySlugAsync(string slug, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(slug);
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<ConnectorRow>(new CommandDefinition($"SELECT {Columns} FROM connectors WHERE slug = @slug", new { slug }, cancellationToken: ct));
        return row is null ? null : ToConnector(row);
    }

    public async Task<IReadOnlyList<ConnectorTool>> ListToolsAsync(long agentId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<ToolRow>(new CommandDefinition(
            "SELECT t.connector_id, t.remote_name, t.name, t.label, t.description, t.schema_json, t.fingerprint, t.kind, c.enabled, c.asks_first, c.review " +
            "FROM agents a JOIN connector_tools t ON t.connector_id = a.connector_id JOIN connector_agent_tools c ON c.agent_id = a.id AND c.remote_name = t.remote_name " +
            "WHERE a.id = @agentId ORDER BY t.remote_name",
            new { agentId }, cancellationToken: ct));
        return [.. rows.Select(ToTool)];
    }

    public Task<Connector?> ConnectAsync(NewConnection connection, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        // Encrypted before the write queue is entered: a key ring that cannot be opened must not hold up the single writer.
        var secrets = connection.Secrets.Select(secret => new { kind = secret.Key, value = protector.Protect(secret.Value) }).ToList();
        return writes.ExecuteAsync<Connector?>(async (db, tx, k) =>
        {
            var existing = await db.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT id FROM connectors WHERE slug = @Slug", new { connection.Slug }, tx, cancellationToken: k));
            var agentId = existing is null
                ? null
                : await db.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT id FROM agents WHERE connector_id = @existing AND connector_main = 1", new { existing }, tx, cancellationToken: k));
            var taken = await db.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM agents WHERE name = @name AND (@agentId IS NULL OR id <> @agentId)", new { name = connection.Agent.Name, agentId }, tx, cancellationToken: k));
            if (taken > 0)
            {
                return null;
            }

            var stamp = Timestamp.Format(now);
            var row = new
            {
                connection.Slug,
                source = EnumText.ToDb(connection.Source),
                connection.Name,
                connection.Does,
                connection.Changes,
                connection.Address,
                signIn = EnumText.ToDb(connection.SignIn),
                now = stamp,
            };
            var id = await db.ExecuteScalarAsync<long>(new CommandDefinition(
                "INSERT INTO connectors (slug, source, name, does, changes, address, sign_in, state, state_detail, tools_read_utc, created_utc, updated_utc) " +
                "VALUES (@Slug, @source, @Name, @Does, @Changes, @Address, @signIn, 'connected', NULL, @now, @now, @now) " +
                "ON CONFLICT (slug) DO UPDATE SET source = excluded.source, name = excluded.name, does = excluded.does, changes = excluded.changes, address = excluded.address, " +
                "sign_in = excluded.sign_in, state = 'connected', state_detail = NULL, tools_read_utc = excluded.tools_read_utc, updated_utc = excluded.updated_utc " +
                "RETURNING id",
                row, tx, cancellationToken: k));

            await db.ExecuteAsync(new CommandDefinition("DELETE FROM connector_secrets WHERE connector_id = @id", new { id }, tx, cancellationToken: k));
            foreach (var secret in secrets)
            {
                await db.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO connector_secrets (connector_id, kind, value, updated_utc) VALUES (@id, @kind, @value, @now)", new { id, secret.kind, secret.value, now = stamp }, tx, cancellationToken: k));
            }

            var main = await SaveMainAgentAsync(db, tx, id, agentId, connection.Agent, connection.Access, changedBy, stamp, k);
            var byAgent = new Dictionary<long, IReadOnlyList<ConnectorTool>> { [main] = connection.Tools };
            foreach (var (other, tools) in connection.Others ?? new Dictionary<long, IReadOnlyList<ConnectorTool>>())
            {
                byAgent.TryAdd(other, tools);
            }

            await ReplaceToolsAsync(db, tx, id, byAgent, k);
            return ToConnector(await db.QuerySingleAsync<ConnectorRow>(new CommandDefinition($"SELECT {Columns} FROM connectors WHERE id = @id", new { id }, tx, cancellationToken: k)));
        }, ct);
    }

    public Task<long?> AddAgentAsync(
        long connectorId, AgentSettings settings, ConnectorAccess access, IReadOnlyList<ConnectorTool> tools, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<long?>(async (db, tx, k) =>
        {
            var free = await db.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM connectors WHERE id = @connectorId AND state <> 'disconnected' AND NOT EXISTS (SELECT 1 FROM agents WHERE name = @name)",
                new { connectorId, name = settings.Name }, tx, cancellationToken: k)) > 0;
            if (!free)
            {
                return null;
            }

            var id = await InsertAgentAsync(db, tx, connectorId, settings, access, false, changedBy, Timestamp.Format(now), k);
            await ReplaceChoicesAsync(db, tx, connectorId, id, tools, k);
            return id;
        }, ct);
    }

    /// <summary>Adds an agent for an app inside a write that may do more; the caller has checked that the name is free.</summary>
    /// <exception cref="AgentCreationException">The app is no longer connected, or has as many agents as it may have.</exception>
    internal static async Task<long> InsertForAsync(
        SqliteConnection db, SqliteTransaction tx, long connectorId, AgentSettings settings, ConnectorAccess access, IReadOnlyList<ConnectorTool> tools, int maxAgents, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM connectors WHERE id = @connectorId AND state <> 'disconnected'", new { connectorId }, tx, cancellationToken: ct)) == 0)
        {
            throw new AgentCreationException("The app this agent works in is no longer connected.");
        }

        if (await db.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*) FROM agents WHERE connector_id = @connectorId", new { connectorId }, tx, cancellationToken: ct)) >= maxAgents)
        {
            throw new AgentCreationException($"An app can have at most {maxAgents} agents.");
        }

        var id = await InsertAgentAsync(db, tx, connectorId, settings, access, false, changedBy, Timestamp.Format(now), ct);
        await ReplaceChoicesAsync(db, tx, connectorId, id, tools, ct);
        return id;
    }

    public Task<bool> SaveToolsAsync(long connectorId, IReadOnlyDictionary<long, IReadOnlyList<ConnectorTool>> byAgent, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(byAgent);
        return writes.ExecuteAsync<bool>(async (db, tx, k) =>
        {
            var found = await db.ExecuteAsync(new CommandDefinition(
                "UPDATE connectors SET tools_read_utc = @now WHERE id = @connectorId AND state <> 'disconnected'", new { connectorId, now = Timestamp.Format(now) }, tx, cancellationToken: k)) > 0;
            if (found)
            {
                await ReplaceToolsAsync(db, tx, connectorId, byAgent, k);
            }

            return found;
        }, ct);
    }

    public Task<bool> SetToolAsync(long agentId, string remoteName, bool enabled, bool asksFirst, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (db, tx, k) =>
            await db.ExecuteAsync(new CommandDefinition(
                "UPDATE connector_agent_tools SET enabled = @enabled, asks_first = @asks, review = 'none' WHERE agent_id = @agentId AND remote_name = @remoteName",
                new { agentId, remoteName, enabled = enabled ? 1 : 0, asks = asksFirst ? 1 : 0 }, tx, cancellationToken: k)) > 0, ct);

    public Task<bool> SetAccessAsync(long agentId, ConnectorAccess access, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (db, tx, k) =>
            await db.ExecuteAsync(new CommandDefinition(
                "UPDATE agents SET connector_access = @access WHERE id = @agentId AND connector_id IS NOT NULL", new { agentId, access = EnumText.ToDb(access) }, tx, cancellationToken: k)) > 0, ct);

    public Task<bool> SavePermissionsAsync(long agentId, ConnectorAccess access, IReadOnlyList<ConnectorChoice> choices, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(choices);
        return writes.ExecuteAsync<bool>(async (db, tx, k) =>
        {
            var found = await db.ExecuteAsync(new CommandDefinition(
                "UPDATE agents SET connector_access = @access WHERE id = @agentId AND connector_id IS NOT NULL", new { agentId, access = EnumText.ToDb(access) }, tx, cancellationToken: k));
            if (found == 0)
            {
                return false;
            }

            foreach (var choice in choices)
            {
                // A tool the app dropped meanwhile has no row any more; the other choices still count.
                await db.ExecuteAsync(new CommandDefinition(
                    "UPDATE connector_agent_tools SET enabled = @enabled, asks_first = @asks, review = 'none' WHERE agent_id = @agentId AND remote_name = @remoteName",
                    new { agentId, remoteName = choice.RemoteName, enabled = choice.Enabled ? 1 : 0, asks = choice.AsksFirst ? 1 : 0 }, tx, cancellationToken: k));
            }

            return true;
        }, ct);
    }

    public Task<bool> SetStateAsync(long id, ConnectorState state, string? detail, DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (db, tx, k) =>
            await db.ExecuteAsync(new CommandDefinition(
                "UPDATE connectors SET state = @state, state_detail = @detail, updated_utc = @now WHERE id = @id AND state <> 'disconnected' AND state <> @state",
                new { id, state = EnumText.ToDb(state), detail, now = Timestamp.Format(now) }, tx, cancellationToken: k)) > 0, ct);

    public Task<bool> SetWindowAsync(long id, bool shown, DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (db, tx, k) =>
            await db.ExecuteAsync(new CommandDefinition(
                "UPDATE connectors SET show_window = @shown, updated_utc = @now WHERE id = @id AND state <> 'disconnected'",
                new { id, shown = shown ? 1 : 0, now = Timestamp.Format(now) }, tx, cancellationToken: k)) > 0, ct);
    public Task<bool> DisconnectAsync(long id, bool remove, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<bool>(async (db, tx, k) =>
        {
            var parameters = new { id, now = Timestamp.Format(now), changedBy };
            await db.ExecuteAsync(new CommandDefinition("DELETE FROM connector_secrets WHERE connector_id = @id", parameters, tx, cancellationToken: k));
            await db.ExecuteAsync(new CommandDefinition("DELETE FROM connector_agent_tools WHERE agent_id IN (SELECT id FROM agents WHERE connector_id = @id)", parameters, tx, cancellationToken: k));
            await db.ExecuteAsync(new CommandDefinition("DELETE FROM connector_tools WHERE connector_id = @id", parameters, tx, cancellationToken: k));
            if (remove)
            {
                await db.ExecuteAsync(new CommandDefinition("DELETE FROM agents WHERE connector_id = @id", parameters, tx, cancellationToken: k));
                return await db.ExecuteAsync(new CommandDefinition("DELETE FROM connectors WHERE id = @id", parameters, tx, cancellationToken: k)) > 0;
            }

            await db.ExecuteAsync(new CommandDefinition("UPDATE agents SET enabled = 0, updated_utc = @now, changed_by = @changedBy WHERE connector_id = @id", parameters, tx, cancellationToken: k));
            return await db.ExecuteAsync(new CommandDefinition(
                "UPDATE connectors SET state = 'disconnected', state_detail = NULL, show_window = 0, updated_utc = @now WHERE id = @id AND state <> 'disconnected'", parameters, tx, cancellationToken: k)) > 0;
        }, ct);
    }

    public async Task<string?> ReadSecretAsync(long connectorId, string kind, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var stored = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT value FROM connector_secrets WHERE connector_id = @connectorId AND kind = @kind", new { connectorId, kind }, cancellationToken: ct));
        return stored is null ? null : protector.Unprotect(stored);
    }

    public Task WriteSecretAsync(long connectorId, string kind, string value, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(value);
        var stored = protector.Protect(value);
        return writes.RunAsync(async (db, tx, k) =>
            await db.ExecuteAsync(new CommandDefinition(
                "INSERT INTO connector_secrets (connector_id, kind, value, updated_utc) " +
                "SELECT @connectorId, @kind, @stored, @now WHERE EXISTS (SELECT 1 FROM connectors WHERE id = @connectorId AND state <> 'disconnected') " +
                "ON CONFLICT (connector_id, kind) DO UPDATE SET value = excluded.value, updated_utc = excluded.updated_utc",
                new { connectorId, kind, stored, now = Timestamp.Format(now) }, tx, cancellationToken: k)), ct);
    }

    // The shared list, then each agent's choices for it. Both are replaced whole: a tool the app dropped must not leave a choice behind.
    private static async Task ReplaceToolsAsync(
        SqliteConnection db, SqliteTransaction tx, long connectorId, IReadOnlyDictionary<long, IReadOnlyList<ConnectorTool>> byAgent, CancellationToken ct)
    {
        await db.ExecuteAsync(new CommandDefinition("DELETE FROM connector_tools WHERE connector_id = @connectorId", new { connectorId }, tx, cancellationToken: ct));
        foreach (var tool in byAgent.Values.FirstOrDefault() ?? [])
        {
            await db.ExecuteAsync(new CommandDefinition(
                "INSERT INTO connector_tools (connector_id, remote_name, name, label, description, schema_json, fingerprint, kind) " +
                "VALUES (@connectorId, @RemoteName, @Name, @Label, @Description, @SchemaJson, @Fingerprint, @kind)",
                new { connectorId, tool.RemoteName, tool.Name, tool.Label, tool.Description, tool.SchemaJson, tool.Fingerprint, kind = EnumText.ToDb(tool.Kind) },
                tx,
                cancellationToken: ct));
        }

        foreach (var (agentId, tools) in byAgent)
        {
            await ReplaceChoicesAsync(db, tx, connectorId, agentId, tools, ct);
        }
    }

    // Only for an agent that still belongs to this connector: one deleted while the app's list was read is skipped.
    private static async Task ReplaceChoicesAsync(SqliteConnection db, SqliteTransaction tx, long connectorId, long agentId, IReadOnlyList<ConnectorTool> tools, CancellationToken ct)
    {
        await db.ExecuteAsync(new CommandDefinition("DELETE FROM connector_agent_tools WHERE agent_id = @agentId", new { agentId }, tx, cancellationToken: ct));
        foreach (var tool in tools)
        {
            await db.ExecuteAsync(new CommandDefinition(
                "INSERT INTO connector_agent_tools (agent_id, remote_name, enabled, asks_first, review) " +
                "SELECT id, @RemoteName, @enabled, @asks, @review FROM agents WHERE id = @agentId AND connector_id = @connectorId",
                new { agentId, connectorId, tool.RemoteName, enabled = tool.Enabled ? 1 : 0, asks = tool.AsksFirst ? 1 : 0, review = EnumText.ToDb(tool.Review) },
                tx,
                cancellationToken: ct));
        }
    }

    // The main agent. A new one takes every setting; one that is there keeps the owner's provider, model and limits. Connecting always switches it on.
    private static async Task<long> SaveMainAgentAsync(
        SqliteConnection db, SqliteTransaction tx, long connectorId, long? agentId, AgentSettings agent, ConnectorAccess access, string changedBy, string now, CancellationToken ct)
    {
        if (agentId is not { } id)
        {
            return await InsertAgentAsync(db, tx, connectorId, agent, access, true, changedBy, now, ct);
        }

        await db.ExecuteAsync(new CommandDefinition(
            "UPDATE agents SET name = @name, description = @description, instructions = @instructions, tools_json = @tools, workspaces_json = @workspaces, approval_mode = @mode, " +
            "delegates_json = @delegates, enabled = 1, kind = @kind, updated_utc = @now, changed_by = @changedBy, connector_access = @access WHERE id = @id",
            new
            {
                id,
                name = agent.Name,
                description = agent.Description,
                instructions = agent.Instructions,
                tools = JsonSerializer.Serialize(agent.Tools),
                workspaces = JsonSerializer.Serialize(agent.Workspaces),
                mode = EnumText.ToDb(agent.ApprovalMode),
                delegates = JsonSerializer.Serialize(agent.Delegates),
                kind = EnumText.ToDb(agent.Kind),
                access = EnumText.ToDb(access),
                now,
                changedBy,
            },
            tx,
            cancellationToken: ct));
        return id;
    }

    private static Task<long> InsertAgentAsync(
        SqliteConnection db, SqliteTransaction tx, long connectorId, AgentSettings agent, ConnectorAccess access, bool main, string changedBy, string now, CancellationToken ct) =>
        db.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO agents (id, name, description, provider, model, instructions, tools_json, workspaces_json, approval_mode, max_turns, " +
            "task_timeout_seconds, daily_token_budget, delegates_json, enabled, kind, news, created_utc, updated_utc, changed_by, connector_id, connector_access, connector_main) " +
            $"VALUES ({AgentStore.NextId}, @name, @description, @provider, @model, @instructions, @tools, @workspaces, @mode, @maxTurns, @timeout, @budget, @delegates, @enabled, @kind, " +
            "@news, @now, @now, @changedBy, @connectorId, @access, @main) RETURNING id",
            new
            {
                connectorId,
                name = agent.Name,
                description = agent.Description,
                provider = agent.Provider,
                model = agent.Model,
                instructions = agent.Instructions,
                tools = JsonSerializer.Serialize(agent.Tools),
                workspaces = JsonSerializer.Serialize(agent.Workspaces),
                mode = EnumText.ToDb(agent.ApprovalMode),
                maxTurns = agent.Limits.MaxTurns,
                timeout = agent.Limits.TaskTimeoutSeconds,
                budget = agent.Limits.DailyTokenBudget,
                delegates = JsonSerializer.Serialize(agent.Delegates),
                enabled = agent.Enabled ? 1 : 0,
                kind = EnumText.ToDb(agent.Kind),
                news = agent.News,
                access = EnumText.ToDb(access),
                main = main ? 1 : 0,
                now,
                changedBy,
            },
            tx,
            cancellationToken: ct));

    private static Connector ToConnector(ConnectorRow row) => new(
        row.Id,
        row.Slug,
        EnumText.FromDb<ConnectorSource>(row.Source),
        row.Name,
        row.Does,
        row.Changes,
        row.Address,
        EnumText.FromDb<ConnectorSignIn>(row.SignIn),
        EnumText.FromDb<ConnectorState>(row.State),
        row.StateDetail,
        row.ToolsReadUtc is { } read ? Timestamp.Parse(read) : null,
        Timestamp.Parse(row.CreatedUtc),
        Timestamp.Parse(row.UpdatedUtc),
        row.ShowWindow != 0);

    private static ConnectorTool ToTool(ToolRow row) => new(
        row.ConnectorId,
        row.RemoteName,
        row.Name,
        row.Label,
        row.Description,
        row.SchemaJson,
        row.Fingerprint,
        EnumText.FromDb<ConnectorToolKind>(row.Kind),
        row.Enabled != 0,
        row.AsksFirst != 0,
        EnumText.FromDb<ConnectorToolReview>(row.Review));

    private sealed class ConnectorRow
    {
        public long Id { get; set; }

        public string Slug { get; set; } = string.Empty;

        public string Source { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Does { get; set; } = string.Empty;

        public string Changes { get; set; } = string.Empty;

        public string Address { get; set; } = string.Empty;

        public string SignIn { get; set; } = string.Empty;

        public string State { get; set; } = string.Empty;

        public string? StateDetail { get; set; }

        public string? ToolsReadUtc { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;

        public string UpdatedUtc { get; set; } = string.Empty;

        public long ShowWindow { get; set; }
    }

    private sealed class ToolRow
    {
        public long ConnectorId { get; set; }

        public string RemoteName { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public string SchemaJson { get; set; } = "{}";

        public string Fingerprint { get; set; } = string.Empty;

        public string Kind { get; set; } = string.Empty;

        public long Enabled { get; set; }

        public long AsksFirst { get; set; }

        public string Review { get; set; } = string.Empty;
    }
}
