using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

/// <summary>
/// The trail in SQLite. A run gets its number from a trigger on agent_tasks (migration 045), so no way a task can end is missed; whether it was
/// quiet and the points it left are written with its ending (<see cref="AgentTaskStore.CompleteAsync"/>).
/// </summary>
public sealed class AgentTrailStore(ISqliteConnectionFactory connections, IWriteQueue writes) : IAgentTrailStore
{
    /// <summary>A list shows the beginning of an answer; the whole one can be fifty thousand characters.</summary>
    public const int MaxSummaryChars = 2_000;

    public const int MaxPromptChars = 400;
    public const int MaxAtOnce = 500;

    // A note is only looked at for how it begins, and a memory call for what it did to memory; every other text stays in the database.
    private const int NoteChars = 20;
    private const int CutCallChars = 400;

    private const string SelectRun =
        "SELECT r.no, r.quiet, t.id, t.agent_id, a.name AS agent_name, substr(t.prompt, 1, @promptChars) AS prompt, t.workspace, t.source, t.priority, t.status, t.attempts, " +
        "t.created_utc, t.started_utc, t.finished_utc, substr(t.summary, 1, @summaryChars) AS summary, t.error, t.input_tokens, t.output_tokens, t.cache_read_tokens, " +
        "t.cache_write_tokens, t.turns, t.tool_calls, t.model, t.parent_task_id, t.requested_by, t.depth, t.job_id, t.end_reason, t.thread_id, t.thread_turn " +
        "FROM agent_trail r JOIN agent_tasks t ON t.id = r.task_id JOIN agents a ON a.id = t.agent_id ";

    private const string SelectPoint =
        "SELECT p.id, p.agent_id, a.name AS agent_name, p.workspace, p.task_id, p.text, p.status, p.answer, p.answer_task_id, p.created_utc, p.seen_utc, p.settled_utc " +
        "FROM agent_points p JOIN agents a ON a.id = p.agent_id ";

    public async Task<IReadOnlyList<AgentTrailRun>> ListAsync(long after, long? before, int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunRow>(new CommandDefinition(
            SelectRun + "WHERE r.no > @after AND (@before IS NULL OR r.no < @before) ORDER BY r.no DESC LIMIT @limit",
            new { after, before, limit = Math.Clamp(limit, 1, MaxAtOnce), promptChars = MaxPromptChars, summaryChars = MaxSummaryChars },
            cancellationToken: ct));
        return [.. rows.Reverse().Select(ToRun)];
    }

    public async Task<IReadOnlyList<AgentTrailRun>> ListByTasksAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct)
    {
        var ids = Checked(taskIds);
        if (ids.Length == 0)
        {
            return [];
        }

        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunRow>(new CommandDefinition(
            SelectRun + "WHERE r.task_id IN @ids ORDER BY r.no",
            new { ids, promptChars = MaxPromptChars, summaryChars = MaxSummaryChars },
            cancellationToken: ct));
        return [.. rows.Select(ToRun)];
    }

    public async Task<AgentTrailCount> CountAsync(long after, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleAsync<CountRow>(new CommandDefinition(
            "SELECT COUNT(*) AS runs, COALESCE(SUM(r.quiet), 0) AS quiet, COUNT(DISTINCT t.agent_id) AS agents " +
            "FROM agent_trail r JOIN agent_tasks t ON t.id = r.task_id WHERE r.no > @after",
            new { after },
            cancellationToken: ct));
        return new AgentTrailCount((int)row.Runs, (int)row.Quiet, (int)row.Agents);
    }

    public async Task<long> BeforeAsync(DateTimeOffset since, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COALESCE((SELECT MIN(r.no) - 1 FROM agent_trail r JOIN agent_tasks t ON t.id = r.task_id WHERE t.finished_utc >= @since), " +
            "(SELECT MAX(no) FROM agent_trail), 0)",
            new { since = Timestamp.Format(since) },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AgentTrailRun>> RecentByAgentAsync(DateTimeOffset since, int perAgent, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<RunRow>(new CommandDefinition(
            SelectRun +
            "WHERE r.no IN (SELECT no FROM (SELECT n.no, ROW_NUMBER() OVER (PARTITION BY m.agent_id ORDER BY n.no DESC) AS place " +
            "FROM agent_trail n JOIN agent_tasks m ON m.id = n.task_id WHERE m.finished_utc >= @since) WHERE place <= @perAgent) ORDER BY r.no",
            new { since = Timestamp.Format(since), perAgent = Math.Clamp(perAgent, 1, 50), promptChars = MaxPromptChars, summaryChars = MaxSummaryChars },
            cancellationToken: ct));
        return [.. rows.Select(ToRun)];
    }

    public async Task<IReadOnlyDictionary<long, IReadOnlyList<StoredAgentStep>>> OutlinesAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct)
    {
        var ids = Checked(taskIds);
        if (ids.Length == 0)
        {
            return new Dictionary<long, IReadOnlyList<StoredAgentStep>>();
        }

        await using var connection = await connections.OpenAsync(ct);
        // A memory call's arguments can be long: only its action is kept, or its start where the stored text was cut and is no JSON any more.
        var rows = await connection.QueryAsync<OutlineRow>(new CommandDefinition(
            "SELECT s.id, s.task_id, s.seq, s.kind, s.tool, s.is_error, s.created_utc, CASE " +
            "WHEN s.kind = 'toolcall' AND s.tool = 'memory_save' THEN CASE WHEN json_valid(s.text) THEN json_object('action', json_extract(s.text, '$.action')) ELSE substr(s.text, 1, @cutCall) END " +
            "WHEN s.kind = 'note' THEN substr(s.text, 1, @note) ELSE '' END AS text " +
            "FROM agent_task_steps s WHERE s.task_id IN @ids ORDER BY s.task_id, s.seq",
            new { ids, cutCall = CutCallChars, note = NoteChars },
            cancellationToken: ct));
        return rows.GroupBy(row => row.TaskId).ToDictionary(
            group => group.Key,
            group => (IReadOnlyList<StoredAgentStep>)
            [
                .. group.Select(row => new StoredAgentStep(
                    row.Id,
                    row.TaskId,
                    (int)row.Seq,
                    new AgentStep(EnumText.FromDb<AgentStepKind>(row.Kind), row.Text ?? string.Empty, row.Tool, row.IsError != 0),
                    Timestamp.Parse(row.CreatedUtc))),
            ]);
    }

    public async Task<AgentTrailPlace?> PlaceAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PlaceRow>(new CommandDefinition("SELECT no, at_utc, previous_no, previous_utc FROM agent_trail_place WHERE id = 1", cancellationToken: ct));
        return row is null ? null : new AgentTrailPlace(row.No, Timestamp.Parse(row.AtUtc), row.PreviousNo, Timestamp.ParseNullable(row.PreviousUtc));
    }

    public Task<bool> MoveForwardAsync(long no, DateTimeOffset now, DateTimeOffset visitStart, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO agent_trail_place (id, no, at_utc) VALUES (1, @no, @now) ON CONFLICT (id) DO UPDATE SET " +
                "previous_no = CASE WHEN agent_trail_place.at_utc >= @visitStart THEN agent_trail_place.previous_no ELSE agent_trail_place.no END, " +
                "previous_utc = CASE WHEN agent_trail_place.at_utc >= @visitStart THEN agent_trail_place.previous_utc ELSE agent_trail_place.at_utc END, " +
                "no = excluded.no, at_utc = excluded.at_utc WHERE excluded.no > agent_trail_place.no",
                new { no, now = Timestamp.Format(now), visitStart = Timestamp.Format(visitStart) },
                tx,
                cancellationToken: k)) > 0,
            ct);

    public Task<bool> PutBackAsync(CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_trail_place SET no = previous_no, at_utc = previous_utc, previous_no = NULL, previous_utc = NULL " +
                "WHERE id = 1 AND previous_no IS NOT NULL AND previous_utc IS NOT NULL",
                transaction: tx,
                cancellationToken: k)) > 0,
            ct);

    public async Task<IReadOnlyList<AgentPoint>> OpenPointsAsync(long? agentId, string? workspace, int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<PointRow>(new CommandDefinition(
            SelectPoint + "WHERE p.status = 'open' AND (@agentId IS NULL OR p.agent_id = @agentId) AND (@workspace IS NULL OR p.workspace = @workspace) " +
            "ORDER BY p.seen_utc DESC, p.id DESC LIMIT @limit",
            new { agentId, workspace, limit = Math.Clamp(limit, 1, MaxAtOnce) },
            cancellationToken: ct));
        return [.. rows.Select(ToPoint)];
    }

    public async Task<int> CountOpenPointsAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return (int)await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*) FROM agent_points WHERE status = 'open'", cancellationToken: ct));
    }

    public async Task<AgentPoint?> GetPointAsync(long pointId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PointRow>(new CommandDefinition(SelectPoint + "WHERE p.id = @pointId", new { pointId }, cancellationToken: ct));
        return row is null ? null : ToPoint(row);
    }

    public Task<bool> SettlePointAsync(long pointId, DateTimeOffset now, CancellationToken ct) =>
        ChangePointAsync("UPDATE agent_points SET status = 'settled', settled_utc = @now WHERE id = @pointId AND status = 'open'", new { pointId, now = Timestamp.Format(now) }, ct);

    public Task<bool> ReopenPointAsync(long pointId, CancellationToken ct) =>
        ChangePointAsync("UPDATE agent_points SET status = 'open', settled_utc = NULL WHERE id = @pointId AND status = 'settled'", new { pointId }, ct);

    // Left again since it was settled: while an agent still says it, the row is what keeps it settled.
    public Task<int> PrunePointsAsync(DateTimeOffset settledBefore, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM agent_points WHERE status = 'settled' AND settled_utc < @before AND seen_utc < @before",
                new { before = Timestamp.Format(settledBefore) },
                tx,
                cancellationToken: k)),
            ct);

    /// <summary>Keeps what a finished run's answer holds for the trail, in the write that ends the run.</summary>
    internal static async Task SaveReportAsync(SqliteConnection connection, SqliteTransaction tx, long taskId, AgentReport report, DateTimeOffset now, CancellationToken ct)
    {
        if (report.Quiet)
        {
            await connection.ExecuteAsync(new CommandDefinition("UPDATE agent_trail SET quiet = 1 WHERE task_id = @taskId", new { taskId }, tx, cancellationToken: ct));
        }

        foreach (var text in report.Points.Take(AgentReportRules.MaxPointsPerRun))
        {
            // The same words again: one point, with its newest run. Settled stays settled, unless this very run was to act on the owner's answer.
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO agent_points (agent_id, workspace, task_id, text, text_key, created_utc, seen_utc) " +
                "SELECT agent_id, COALESCE(workspace, ''), id, @text, @key, @now, @now FROM agent_tasks WHERE id = @taskId " +
                "ON CONFLICT (agent_id, workspace, text_key) DO UPDATE SET task_id = excluded.task_id, seen_utc = excluded.seen_utc, " +
                "status = CASE WHEN agent_points.answer_task_id = excluded.task_id THEN 'open' ELSE agent_points.status END, " +
                "settled_utc = CASE WHEN agent_points.answer_task_id = excluded.task_id THEN NULL ELSE agent_points.settled_utc END",
                new { taskId, text = text.Length > AgentReportRules.MaxPointChars ? text[..AgentReportRules.MaxPointChars] : text, key = AgentReportRules.KeyOf(text), now = Timestamp.Format(now) },
                tx,
                cancellationToken: ct));
        }
    }

    private static long[] Checked(IReadOnlyCollection<long> taskIds)
    {
        ArgumentNullException.ThrowIfNull(taskIds);
        return taskIds.Count > MaxAtOnce ? throw new ArgumentOutOfRangeException(nameof(taskIds), $"At most {MaxAtOnce} tasks at a time.") : [.. taskIds.Distinct()];
    }

    private Task<bool> ChangePointAsync(string sql, object parameters, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) => await connection.ExecuteAsync(new CommandDefinition(sql, parameters, tx, cancellationToken: k)) > 0, ct);

    private static AgentTrailRun ToRun(RunRow row) => new(row.No, row.Quiet != 0, AgentTaskStore.ToTask(row));

    private static AgentPoint ToPoint(PointRow row) => new(
        row.Id,
        row.AgentId,
        row.AgentName,
        row.Workspace.Length == 0 ? null : row.Workspace,
        row.TaskId,
        row.Text,
        EnumText.FromDb<AgentPointStatus>(row.Status),
        row.Answer,
        row.AnswerTaskId,
        Timestamp.Parse(row.CreatedUtc),
        Timestamp.Parse(row.SeenUtc),
        Timestamp.ParseNullable(row.SettledUtc));

    private sealed class RunRow : AgentTaskStore.TaskRow
    {
        public long No { get; set; }

        public long Quiet { get; set; }
    }

    private sealed class CountRow
    {
        public long Runs { get; set; }

        public long Quiet { get; set; }

        public long Agents { get; set; }
    }

    private sealed class PlaceRow
    {
        public long No { get; set; }

        public string AtUtc { get; set; } = string.Empty;

        public long? PreviousNo { get; set; }

        public string? PreviousUtc { get; set; }
    }

    private sealed class OutlineRow
    {
        public long Id { get; set; }

        public long TaskId { get; set; }

        public long Seq { get; set; }

        public string Kind { get; set; } = string.Empty;

        public string? Tool { get; set; }

        public long IsError { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;

        public string? Text { get; set; }
    }

    private sealed class PointRow
    {
        public long Id { get; set; }

        public long AgentId { get; set; }

        public string AgentName { get; set; } = string.Empty;

        public string Workspace { get; set; } = string.Empty;

        public long? TaskId { get; set; }

        public string Text { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public string? Answer { get; set; }

        public long? AnswerTaskId { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;

        public string SeenUtc { get; set; } = string.Empty;

        public string? SettledUtc { get; set; }
    }
}
