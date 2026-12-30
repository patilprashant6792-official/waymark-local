using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

public sealed class AgentRequestStore(ISqliteConnectionFactory connections, IWriteQueue writes) : IAgentRequestStore
{
    private const string Columns =
        "id, kind, status, requested_by, maker_agent_id, maker_task_id, maker_depth, request_key, outcome, created_utc, decided_utc";

    private static readonly string Waiting = EnumText.ToDb(AgentRequestStatus.Waiting);

    /// <summary>What a request says that ended because nobody could read it.</summary>
    public const string Unreadable = "unreadable";

    public Task<AgentRequest> AddAsync(NewAgentRequest request, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return writes.ExecuteAsync<AgentRequest>(async (connection, tx, k) =>
        {
            var id = await InsertAsync(connection, tx, request, AgentRequestStatus.Waiting, now, k);
            return (await ReadAsync(connection, tx, id, k))!;
        }, ct);
    }

    public async Task<AgentRequest?> GetAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await ReadAsync(connection, null, id, ct);
    }

    public async Task<IReadOnlyList<AgentRequest>> ListWaitingAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return [.. (await ReadWaitingAsync(connection, null, ct)).Select(entry => entry.Request).OfType<AgentRequest>()];
    }

    public Task<IReadOnlyList<long>> EndUnreadableAsync(DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<IReadOnlyList<long>>(async (connection, tx, k) =>
        {
            var broken = (await ReadWaitingAsync(connection, tx, k)).Where(entry => entry.Request is null).Select(entry => entry.Id).ToList();
            foreach (var id in broken)
            {
                await EndAsync(connection, tx, id, AgentRequestStatus.Outdated, Unreadable, now, k);
            }

            return broken;
        }, ct);

    public async Task<AgentRequest?> FindMadeAsync(string requestedBy, long? makerAgentId, string key, DateTimeOffset since, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedBy);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using var connection = await connections.OpenAsync(ct);
        var id = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT id FROM agent_requests WHERE status = 'approved' AND requested_by = @requestedBy AND maker_agent_id IS @makerAgentId AND request_key = @key AND decided_utc >= @since " +
            "ORDER BY id DESC LIMIT 1",
            new { requestedBy, makerAgentId, key, since = Timestamp.Format(since) }, cancellationToken: ct));
        return id is { } found ? await ReadAsync(connection, null, found, ct) : null;
    }

    public Task<bool> EndAsync(long id, AgentRequestStatus status, string? outcome, DateTimeOffset now, CancellationToken ct)
    {
        if (status == AgentRequestStatus.Waiting)
        {
            throw new ArgumentException("A request does not end by waiting.", nameof(status));
        }

        return writes.ExecuteAsync<bool>((connection, tx, k) => EndAsync(connection, tx, id, status, outcome, now, k), ct);
    }

    public Task<AgentRequest?> CreateAgentsAsync(
        long? requestId, NewAgentRequest? direct, IReadOnlyList<AgentCreation> agents, int maxAlive, int maxPerConnector, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agents);
        if (requestId is null == direct is null)
        {
            throw new ArgumentException("Name the waiting request, or give a new one, not both.", nameof(requestId));
        }

        return writes.ExecuteAsync<AgentRequest?>(async (connection, tx, k) =>
        {
            var id = requestId ?? await InsertAsync(connection, tx, direct!, AgentRequestStatus.Approved, now, k);
            if (requestId is not null && !await EndAsync(connection, tx, id, AgentRequestStatus.Approved, null, now, k))
            {
                // Decided in another tab, taken back or expired a moment ago.
                return null;
            }

            var request = (await ReadAsync(connection, tx, id, k))!;
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_request_items SET picked = 0 WHERE request_id = @id AND position NOT IN @positions",
                new { id, positions = agents.Select(agent => agent.Position).ToArray() }, tx, cancellationToken: k));

            var adding = agents.Count(agent => agent.Plan.IsTemporary);
            var alive = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM agents WHERE idle_minutes IS NOT NULL", transaction: tx, cancellationToken: k));
            if (adding > 0 && alive + adding > maxAlive)
            {
                throw new AgentCreationException(
                    $"There may be {maxAlive} temporary agents at once: {alive} exist already, and this would add {adding}. Keep or delete one, wait until one ends, or raise the limit under What Claude may do.");
            }

            foreach (var agent in agents)
            {
                await CreateAsync(connection, tx, request, agent, maxPerConnector, now, k);
            }

            return await ReadAsync(connection, tx, id, k);
        }, ct);
    }

    public Task<int> PruneAsync(DateTimeOffset decidedBefore, DateTimeOffset usageBefore, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM agent_temporary_usage WHERE day < @day", new { day = Timestamp.Format(usageBefore)[..10] }, tx, cancellationToken: k));
            return await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM agent_requests WHERE status <> 'waiting' AND decided_utc < @before", new { before = Timestamp.Format(decidedBefore) }, tx, cancellationToken: k));
        }, ct);

    private static async Task CreateAsync(
        SqliteConnection connection, SqliteTransaction tx, AgentRequest request, AgentCreation agent, int maxPerConnector, DateTimeOffset now, CancellationToken ct)
    {
        var plan = agent.Plan;
        var settings = plan.Settings;
        if (plan.IsTemporary)
        {
            settings = settings with { Name = await FreeTemporaryNameAsync(connection, tx, settings.Name, ct) };
        }
        else if (await AgentStore.NameTakenAsync(connection, tx, settings.Name, null, ct))
        {
            throw new AgentCreationException($"An agent named '{settings.Name}' already exists.");
        }

        var agentId = plan.ConnectorId is { } connectorId
            ? await ConnectorStore.InsertForAsync(connection, tx, connectorId, settings, plan.Access, agent.ConnectorTools ?? [], maxPerConnector, request.RequestedBy, now, ct)
            : await AgentStore.InsertAsync(connection, tx, settings, request.RequestedBy, now, ct);
        await AgentStore.SetOriginAsync(connection, tx, agentId, new AgentOrigin(request.RequestedBy, request.MakerAgentId, plan.IdleMinutes), ct);

        long? taskId = null;
        if (plan.Prompt is { } prompt)
        {
            var byAgent = request.MakerAgentId is not null;
            var task = new NewAgentTask(
                agentId,
                prompt,
                plan.Workspace,
                byAgent ? AgentTaskSources.Agent : AgentTaskSources.Api,
                Priority: AgentPriorities.Normal,
                ParentTaskId: request.MakerTaskId,
                RequestedBy: request.RequestedBy,
                RequestedByAgentId: request.MakerAgentId,
                Depth: byAgent ? request.MakerDepth + 1 : 0,
                OpensThread: settings.Kind == AgentKind.Conversation);
            taskId = (await AgentTaskStore.EnqueueAsync(connection, tx, task, now, ct)).Task.Id;
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE agent_request_items SET agent_id = @agentId, task_id = @taskId, plan_json = @plan WHERE request_id = @Id AND position = @Position",
            new { request.Id, agent.Position, agentId, taskId, plan = JsonSerializer.Serialize(plan with { Settings = settings }, AgentStore.SettingsJson) },
            tx, cancellationToken: ct));
    }

    // The name the owner saw, unless an agent took it since.
    private static async Task<string> FreeTemporaryNameAsync(SqliteConnection connection, SqliteTransaction tx, string name, CancellationToken ct)
    {
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var free = AgentCreationRules.TemporaryName(name, tried.Contains);
            if (!await AgentStore.NameTakenAsync(connection, tx, free, null, ct))
            {
                return free;
            }

            tried.Add(free);
        }
    }

    private static async Task<long> InsertAsync(
        SqliteConnection connection, SqliteTransaction tx, NewAgentRequest request, AgentRequestStatus status, DateTimeOffset now, CancellationToken ct)
    {
        var id = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO agent_requests (kind, status, requested_by, maker_agent_id, maker_task_id, maker_depth, request_key, created_utc, decided_utc) " +
            "VALUES (@kind, @status, @RequestedBy, @MakerAgentId, @MakerTaskId, @MakerDepth, @Key, @now, @decided) RETURNING id",
            new
            {
                kind = EnumText.ToDb(request.Kind),
                status = EnumText.ToDb(status),
                request.RequestedBy,
                request.MakerAgentId,
                request.MakerTaskId,
                request.MakerDepth,
                request.Key,
                now = Timestamp.Format(now),
                decided = status == AgentRequestStatus.Waiting ? null : Timestamp.Format(now),
            },
            tx, cancellationToken: ct));
        for (var position = 0; position < request.Plans.Count; position++)
        {
            var plan = request.Plans[position];
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO agent_request_items (request_id, position, plan_json, agent_id) VALUES (@id, @position, @plan, @target)",
                new { id, position, plan = JsonSerializer.Serialize(plan, AgentStore.SettingsJson), target = plan.TargetId }, tx, cancellationToken: ct));
        }

        return id;
    }

    private static async Task<bool> EndAsync(
        SqliteConnection connection, SqliteTransaction tx, long id, AgentRequestStatus status, string? outcome, DateTimeOffset now, CancellationToken ct) =>
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE agent_requests SET status = @status, outcome = @outcome, decided_utc = @now WHERE id = @id AND status = @waiting",
            new { id, status = EnumText.ToDb(status), outcome, now = Timestamp.Format(now), waiting = Waiting }, tx, cancellationToken: ct)) > 0;

    private static async Task<IReadOnlyList<(long Id, AgentRequest? Request)>> ReadWaitingAsync(SqliteConnection connection, SqliteTransaction? tx, CancellationToken ct)
    {
        var rows = (await connection.QueryAsync<RequestRow>(new CommandDefinition(
            $"SELECT {Columns} FROM agent_requests WHERE status = 'waiting' ORDER BY id", transaction: tx, cancellationToken: ct))).ToList();
        if (rows.Count == 0)
        {
            return [];
        }

        var items = (await connection.QueryAsync<ItemRow>(new CommandDefinition(
            "SELECT request_id, position, plan_json, picked, agent_id, task_id FROM agent_request_items WHERE request_id IN @ids ORDER BY request_id, position",
            new { ids = rows.Select(row => row.Id).ToArray() }, tx, cancellationToken: ct))).ToLookup(item => item.RequestId);
        return [.. rows.Select(row => (row.Id, ToRequest(row, items[row.Id])))];
    }

    private static async Task<AgentRequest?> ReadAsync(SqliteConnection connection, SqliteTransaction? tx, long id, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<RequestRow>(new CommandDefinition(
            $"SELECT {Columns} FROM agent_requests WHERE id = @id", new { id }, tx, cancellationToken: ct));
        return row is null
            ? null
            : ToRequest(row, await connection.QueryAsync<ItemRow>(new CommandDefinition(
                "SELECT request_id, position, plan_json, picked, agent_id, task_id FROM agent_request_items WHERE request_id = @id ORDER BY position", new { id }, tx, cancellationToken: ct)));
    }

    // Null when one of its plans cannot be read: the owner must never decide about a part of a request.
    private static AgentRequest? ToRequest(RequestRow row, IEnumerable<ItemRow> rows)
    {
        var items = new List<AgentRequestItem>();
        foreach (var item in rows)
        {
            if (ReadPlan(item.PlanJson) is not { } plan)
            {
                return null;
            }

            items.Add(new AgentRequestItem((int)item.Position, plan, item.Picked != 0, item.AgentId, item.TaskId));
        }

        return new AgentRequest(
            row.Id,
            EnumText.FromDb<AgentRequestKind>(row.Kind),
            EnumText.FromDb<AgentRequestStatus>(row.Status),
            row.RequestedBy,
            row.MakerAgentId,
            row.MakerTaskId,
            (int)row.MakerDepth,
            row.RequestKey,
            row.Outcome,
            Timestamp.Parse(row.CreatedUtc),
            Timestamp.ParseNullable(row.DecidedUtc),
            items);
    }

    private static AgentPlan? ReadPlan(string json)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<AgentPlan>(json, AgentStore.SettingsJson);
            return plan?.Settings is { Name: not null, Description: not null, Model: not null, Instructions: not null, Tools: not null, Workspaces: not null, Delegates: not null, Limits: not null } ? plan : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed class RequestRow
    {
        public long Id { get; set; }

        public string Kind { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public string RequestedBy { get; set; } = string.Empty;

        public long? MakerAgentId { get; set; }

        public long? MakerTaskId { get; set; }

        public long MakerDepth { get; set; }

        public string RequestKey { get; set; } = string.Empty;

        public string? Outcome { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;

        public string? DecidedUtc { get; set; }
    }

    private sealed class ItemRow
    {
        public long RequestId { get; set; }

        public long Position { get; set; }

        public string PlanJson { get; set; } = "{}";

        public long Picked { get; set; }

        public long? AgentId { get; set; }

        public long? TaskId { get; set; }
    }
}
