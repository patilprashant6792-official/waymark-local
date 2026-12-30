using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

/// <summary>What is special about agents made through the agents tool: how a temporary one stays or ends, who may make agents, and earlier settings.</summary>
public sealed partial class AgentStore
{
    /// <summary>How settings are kept as text: names instead of numbers for the choices, so a later order of them changes nothing.</summary>
    internal static readonly JsonSerializerOptions SettingsJson = new() { Converters = { new JsonStringEnumConverter() } };

    public Task<bool> SetMayCreateAsync(long id, bool allowed, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agents SET may_create = @allowed WHERE id = @id", new { id, allowed = allowed ? 1 : 0 }, tx, cancellationToken: k)) > 0,
            ct);

    public Task<AgentDefinition?> KeepAsync(long id, string name, long dailyTokenBudget, string changedBy, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(changedBy);
        return writes.ExecuteAsync<AgentDefinition?>(async (connection, tx, k) =>
        {
            if (await NameTakenAsync(connection, tx, name, id, k))
            {
                return null;
            }

            var before = await ReadAsync(connection, tx, id, k);
            var kept = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agents SET idle_minutes = NULL, name = @name, daily_token_budget = @dailyTokenBudget, updated_utc = @now, changed_by = @changedBy WHERE id = @id AND idle_minutes IS NOT NULL",
                new { id, name, dailyTokenBudget, now = Timestamp.Format(now), changedBy }, tx, cancellationToken: k));
            if (kept == 0 || before is null || await ReadAsync(connection, tx, id, k) is not { } after)
            {
                return null;
            }

            await RecordVersionsAsync(connection, tx, before, after, k);
            return after;
        }, ct);
    }

    public Task<IReadOnlyList<(long Id, string Name)>> DeleteIdleAsync(DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<IReadOnlyList<(long Id, string Name)>>(async (connection, tx, k) =>
        {
            var idle = await connection.QueryAsync<IdleRow>(new CommandDefinition(
                "SELECT a.id, a.name, a.created_utc, a.idle_minutes, (SELECT MAX(e.finished_utc) FROM agent_tasks e WHERE e.agent_id = a.id) AS last_finished_utc " +
                "FROM agents a WHERE a.idle_minutes IS NOT NULL " +
                "AND NOT EXISTS (SELECT 1 FROM agent_tasks t WHERE t.agent_id = a.id AND t.status IN ('queued', 'running')) ORDER BY a.id",
                transaction: tx, cancellationToken: k));
            var ended = idle
                .Where(row => AgentCreationRules.EndsAt(Timestamp.Parse(row.CreatedUtc), Timestamp.ParseNullable(row.LastFinishedUtc), (int)row.IdleMinutes) <= now)
                .Select(row => (row.Id, row.Name))
                .ToList();
            foreach (var (id, _) in ended)
            {
                await connection.ExecuteAsync(new CommandDefinition("DELETE FROM agents WHERE id = @id", new { id }, tx, cancellationToken: k));
            }

            return ended;
        }, ct);

    public async Task<long> TemporaryTokensAsync(DateTimeOffset startOfDay, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COALESCE((SELECT SUM(u.tokens) FROM agent_temporary_usage u WHERE u.day >= @day), 0) + " +
            "COALESCE((SELECT SUM(s.tokens) FROM agent_spending s JOIN agents a ON a.id = s.agent_id WHERE a.idle_minutes IS NOT NULL AND s.started_utc >= @since), 0)",
            new { day = Timestamp.Format(startOfDay)[..10], since = Timestamp.Format(startOfDay) },
            cancellationToken: ct));
    }

    public async Task<long> DeletedTokensAsync(DateTimeOffset startOfDay, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COALESCE(SUM(tokens + other_tokens), 0) FROM agent_temporary_usage WHERE day >= @day",
            new { day = Timestamp.Format(startOfDay)[..10] },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AgentVersion>> ListVersionsAsync(long agentId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<VersionRow>(new CommandDefinition(
            "SELECT id, agent_id, settings_json, changed_by, created_utc FROM agent_versions WHERE agent_id = @agentId ORDER BY id DESC", new { agentId }, cancellationToken: ct));
        return
        [
            .. rows.Select(row => (Row: row, Settings: ReadSettings(row.SettingsJson)))
                .Where(entry => entry.Settings is not null)
                .Select(entry => new AgentVersion(entry.Row.Id, entry.Row.AgentId, entry.Settings!, entry.Row.ChangedBy, Timestamp.Parse(entry.Row.CreatedUtc))),
        ];
    }

    internal static Task SetOriginAsync(SqliteConnection connection, SqliteTransaction tx, long id, AgentOrigin origin, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(
            "UPDATE agents SET made_by = @MadeBy, made_by_agent_id = @MadeByAgentId, idle_minutes = @IdleMinutes WHERE id = @id",
            new { id, origin.MadeBy, origin.MadeByAgentId, origin.IdleMinutes }, tx, cancellationToken: ct));

    // The state before is kept as well when the newest version is another one: the first change, or one after an update of Waymark.
    private static async Task RecordVersionsAsync(SqliteConnection connection, SqliteTransaction tx, AgentDefinition before, AgentDefinition after, CancellationToken ct)
    {
        var was = JsonSerializer.Serialize(before.Settings with { Enabled = true }, SettingsJson);
        var now = JsonSerializer.Serialize(after.Settings with { Enabled = true }, SettingsJson);
        if (string.Equals(was, now, StringComparison.Ordinal))
        {
            return;
        }

        var newest = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT settings_json FROM agent_versions WHERE agent_id = @Id ORDER BY id DESC LIMIT 1", new { after.Id }, tx, cancellationToken: ct));
        if (!string.Equals(newest, was, StringComparison.Ordinal))
        {
            await AddVersionAsync(connection, tx, before, was, ct);
        }

        await AddVersionAsync(connection, tx, after, now, ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM agent_versions WHERE agent_id = @Id AND id NOT IN (SELECT id FROM agent_versions WHERE agent_id = @Id ORDER BY id DESC LIMIT @kept)",
            new { after.Id, kept = AgentCreationRules.MaxVersions }, tx, cancellationToken: ct));
    }

    private static Task AddVersionAsync(SqliteConnection connection, SqliteTransaction tx, AgentDefinition agent, string settings, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO agent_versions (agent_id, settings_json, changed_by, created_utc) VALUES (@Id, @settings, @ChangedBy, @at)",
            new { agent.Id, settings, agent.ChangedBy, at = Timestamp.Format(agent.UpdatedUtc) }, tx, cancellationToken: ct));

    // A version a later Waymark can no longer read is left out rather than failing the page.
    private static AgentSettings? ReadSettings(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AgentSettings>(json, SettingsJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class IdleRow
    {
        public long Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string CreatedUtc { get; set; } = string.Empty;

        public long IdleMinutes { get; set; }

        public string? LastFinishedUtc { get; set; }
    }

    private sealed class VersionRow
    {
        public long Id { get; set; }

        public long AgentId { get; set; }

        public string SettingsJson { get; set; } = "{}";

        public string ChangedBy { get; set; } = string.Empty;

        public string CreatedUtc { get; set; } = string.Empty;
    }
}
