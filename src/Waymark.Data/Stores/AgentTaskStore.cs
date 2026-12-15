using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

public sealed class AgentTaskStore(ISqliteConnectionFactory connections, IWriteQueue writes) : IAgentTaskStore
{
    /// <summary>A transcript stops growing here; the audit trail still has every call.</summary>
    public const int MaxStepsPerTask = 2_000;

    public const int MaxStepChars = 8_000;
    public const int MaxSummaryChars = 8_000;
    public const int MaxErrorChars = 2_000;

    private const string Select =
        "SELECT t.id, t.agent_id, a.name AS agent_name, t.prompt, t.workspace, t.source, t.dedupe_key, t.priority, t.status, t.attempts, " +
        "t.created_utc, t.started_utc, t.finished_utc, t.summary, t.error, t.input_tokens, t.output_tokens, t.cache_read_tokens, " +
        "t.cache_write_tokens, t.turns, t.tool_calls, t.model, t.parent_task_id, t.requested_by, t.depth, t.job_id, t.end_reason " +
        "FROM agent_tasks t JOIN agents a ON a.id = t.agent_id";

    /// <summary>How far the walk below a task goes: past the deepest chain agents may build, so a damaged parent link cannot loop.</summary>
    private const int MaxDescendantDepth = 16;

    // What a daily budget counts: fresh input, output and cache writes. Cache reads cost about a tenth and would swamp the figure.
    private const string BudgetTokens = "input_tokens + output_tokens + cache_write_tokens";

    private const string Ended = "('succeeded', 'failed', 'cancelled')";

    public Task<(AgentTask Task, bool Duplicate)> EnqueueAsync(NewAgentTask task, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        return writes.ExecuteAsync<(AgentTask, bool)>(async (connection, tx, k) =>
        {
            if (task.DedupeKey is { } key)
            {
                var waiting = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT id FROM agent_tasks WHERE agent_id = @agentId AND dedupe_key = @key AND status IN ('queued', 'running') ORDER BY id LIMIT 1",
                    new { agentId = task.AgentId, key },
                    tx,
                    cancellationToken: k));
                if (waiting is { } existing)
                {
                    return ((await ReadAsync(connection, tx, existing, k))!, true);
                }
            }

            var id = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "INSERT INTO agent_tasks (agent_id, prompt, workspace, source, dedupe_key, priority, status, created_utc, parent_task_id, requested_by, depth, job_id) " +
                "VALUES (@agentId, @prompt, @workspace, @source, @dedupeKey, @priority, 'queued', @now, @parentTaskId, @requestedBy, @depth, @jobId) RETURNING id",
                new
                {
                    agentId = task.AgentId,
                    prompt = task.Prompt,
                    workspace = task.Workspace,
                    source = task.Source,
                    dedupeKey = task.DedupeKey,
                    priority = task.Priority,
                    now = Timestamp.Format(now),
                    parentTaskId = task.ParentTaskId,
                    requestedBy = task.RequestedBy,
                    depth = task.Depth,
                    jobId = task.JobId,
                },
                tx,
                cancellationToken: k));
            return ((await ReadAsync(connection, tx, id, k))!, false);
        }, ct);
    }

    public Task<AgentTask?> ClaimNextAsync(IReadOnlyCollection<long> excludedAgentIds, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(excludedAgentIds);
        var excluded = excludedAgentIds.Distinct().ToArray();
        return writes.ExecuteAsync<AgentTask?>(async (connection, tx, k) =>
        {
            var sql =
                "SELECT t.id FROM agent_tasks t JOIN agents a ON a.id = t.agent_id " +
                "WHERE t.status = 'queued' AND a.enabled = 1 " +
                "AND NOT EXISTS (SELECT 1 FROM agent_tasks r WHERE r.agent_id = t.agent_id AND r.status = 'running') " +
                (excluded.Length == 0 ? string.Empty : "AND t.agent_id NOT IN @excluded ") +
                "ORDER BY t.priority DESC, t.id LIMIT 1";
            var next = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(sql, new { excluded }, tx, cancellationToken: k));
            if (next is not { } id)
            {
                return null;
            }

            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_tasks SET status = 'running', started_utc = @now, finished_utc = NULL, error = NULL, attempts = attempts + 1 " +
                "WHERE id = @id AND status = 'queued'",
                new { id, now = Timestamp.Format(now) },
                tx,
                cancellationToken: k));
            return await ReadAsync(connection, tx, id, k);
        }, ct);
    }

    public Task<bool> CompleteAsync(long taskId, AgentTaskOutcome outcome, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Status is AgentTaskStatus.Queued or AgentTaskStatus.Running)
        {
            throw new ArgumentException("A task can only end as succeeded, failed or cancelled.", nameof(outcome));
        }

        return writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_tasks SET status = @status, finished_utc = @now, summary = @summary, error = @error, input_tokens = @input, " +
                "output_tokens = @output, cache_read_tokens = @cacheRead, cache_write_tokens = @cacheWrite, turns = @turns, tool_calls = @toolCalls, " +
                "model = @model, end_reason = @endReason WHERE id = @taskId AND status = 'running'",
                new
                {
                    taskId,
                    status = EnumText.ToDb(outcome.Status),
                    now = Timestamp.Format(now),
                    summary = Cut(outcome.Summary, MaxSummaryChars),
                    error = Cut(outcome.Error, MaxErrorChars),
                    input = outcome.Usage.InputTokens,
                    output = outcome.Usage.OutputTokens,
                    cacheRead = outcome.Usage.CacheReadTokens,
                    cacheWrite = outcome.Usage.CacheWriteTokens,
                    turns = outcome.Turns,
                    toolCalls = outcome.ToolCalls,
                    model = outcome.Model,
                    endReason = outcome.EndReason is { } reason ? EnumText.ToDb(reason) : null,
                },
                tx,
                cancellationToken: k)) > 0,
            ct);
    }

    public Task<bool> RequeueAsync(long taskId, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_tasks SET status = 'queued', started_utc = NULL WHERE id = @taskId AND status = 'running'",
                new { taskId },
                tx,
                cancellationToken: k)) > 0,
            ct);

    public Task<bool> CancelQueuedAsync(long taskId, DateTimeOffset now, CancellationToken ct, AgentEndReason reason = AgentEndReason.CancelledByOwner) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_tasks SET status = 'cancelled', finished_utc = @now, error = @error, end_reason = @reason WHERE id = @taskId AND status = 'queued'",
                new
                {
                    taskId,
                    now = Timestamp.Format(now),
                    error = reason == AgentEndReason.CancelledWithParent ? "Cancelled with the task that handed it on, before it started." : "Cancelled before it started.",
                    reason = EnumText.ToDb(reason),
                },
                tx,
                cancellationToken: k)) > 0,
            ct);

    public Task<int> RecoverInterruptedAsync(int maxAttempts, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        return writes.ExecuteAsync<int>(async (connection, tx, k) =>
        {
            var requeued = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_tasks SET status = 'queued', started_utc = NULL WHERE status = 'running' AND attempts < @maxAttempts",
                new { maxAttempts },
                tx,
                cancellationToken: k));
            var failed = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_tasks SET status = 'failed', finished_utc = @now, error = 'Waymark stopped while this task ran, more than once; it was not started again.', " +
                "end_reason = @reason WHERE status = 'running'",
                new { now = Timestamp.Format(now), reason = EnumText.ToDb(AgentEndReason.Interrupted) },
                tx,
                cancellationToken: k));
            return requeued + failed;
        }, ct);
    }

    public Task UpdateProgressAsync(long taskId, AgentUsage usage, int turns, int toolCalls, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return writes.RunAsync(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_tasks SET input_tokens = @input, output_tokens = @output, cache_read_tokens = @cacheRead, cache_write_tokens = @cacheWrite, " +
                "turns = @turns, tool_calls = @toolCalls WHERE id = @taskId AND status = 'running'",
                new { taskId, input = usage.InputTokens, output = usage.OutputTokens, cacheRead = usage.CacheReadTokens, cacheWrite = usage.CacheWriteTokens, turns, toolCalls },
                tx,
                cancellationToken: k)),
            ct);
    }

    public async Task<AgentTask?> GetAsync(long taskId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<TaskRow>(new CommandDefinition(Select + " WHERE t.id = @taskId", new { taskId }, cancellationToken: ct));
        return row is null ? null : ToTask(row);
    }

    public async Task<IReadOnlyList<AgentTask>> ListAsync(AgentTaskQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit, 1, 500);
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<TaskRow>(new CommandDefinition(
            Select +
            " WHERE (@agentId IS NULL OR t.agent_id = @agentId) AND (@status IS NULL OR t.status = @status) AND (@beforeId IS NULL OR t.id < @beforeId)" +
            " AND (@requestedBy IS NULL OR t.requested_by = @requestedBy) AND (@parentTaskId IS NULL OR t.parent_task_id = @parentTaskId)" +
            " AND (@source IS NULL OR t.source = @source) AND (@openOnly = 0 OR t.status IN ('queued', 'running')) AND (@jobId IS NULL OR t.job_id = @jobId)" +
            " ORDER BY t.id DESC LIMIT @limit",
            new
            {
                agentId = query.AgentId,
                status = query.Status is { } s ? EnumText.ToDb(s) : null,
                beforeId = query.BeforeId,
                limit,
                requestedBy = query.RequestedBy,
                parentTaskId = query.ParentTaskId,
                source = query.Source,
                openOnly = query.OpenOnly ? 1 : 0,
                jobId = query.JobId,
            },
            cancellationToken: ct));
        return [.. rows.Select(ToTask)];
    }

    public async Task<IReadOnlyList<AgentTaskSummary>> SummarizeAsync(DateTimeOffset tokensSince, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<SummaryRow>(new CommandDefinition(
            "SELECT a.id AS agent_id, " +
            "(SELECT COUNT(*) FROM agent_tasks q WHERE q.agent_id = a.id AND q.status = 'queued') AS queued, " +
            "(SELECT COUNT(*) FROM agent_tasks r WHERE r.agent_id = a.id AND r.status = 'running') AS running, " +
            $"(SELECT f.status FROM agent_tasks f WHERE f.agent_id = a.id AND f.status IN {Ended} ORDER BY f.finished_utc DESC, f.id DESC LIMIT 1) AS last_status, " +
            $"(SELECT MAX(e.finished_utc) FROM agent_tasks e WHERE e.agent_id = a.id AND e.status IN {Ended}) AS last_finished_utc, " +
            $"(SELECT COALESCE(SUM({BudgetTokens}), 0) FROM agent_tasks s WHERE s.agent_id = a.id AND s.started_utc >= @since) AS tokens_today " +
            "FROM agents a ORDER BY a.id",
            new { since = Timestamp.Format(tokensSince) },
            cancellationToken: ct));
        return
        [
            .. rows.Select(row => new AgentTaskSummary(
                row.AgentId,
                (int)row.Queued,
                (int)row.Running,
                row.LastStatus is null ? null : EnumText.FromDb<AgentTaskStatus>(row.LastStatus),
                Timestamp.ParseNullable(row.LastFinishedUtc),
                row.TokensToday)),
        ];
    }

    public async Task<long> TokensSinceAsync(long agentId, DateTimeOffset since, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COALESCE(SUM({BudgetTokens}), 0) FROM agent_tasks WHERE agent_id = @agentId AND started_utc >= @since",
            new { agentId, since = Timestamp.Format(since) },
            cancellationToken: ct));
    }

    public Task AppendStepAsync(long taskId, AgentStep step, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        return writes.RunAsync(async (connection, tx, k) =>
        {
            var last = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COALESCE(MAX(seq), 0) FROM agent_task_steps WHERE task_id = @taskId",
                new { taskId },
                tx,
                cancellationToken: k));
            if (last >= MaxStepsPerTask)
            {
                return;
            }

            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO agent_task_steps (task_id, seq, kind, tool, text, is_error, created_utc) " +
                "SELECT @taskId, @seq, @kind, @tool, @text, @isError, @now WHERE EXISTS (SELECT 1 FROM agent_tasks WHERE id = @taskId)",
                new
                {
                    taskId,
                    seq = last + 1,
                    kind = EnumText.ToDb(step.Kind),
                    tool = step.Tool,
                    text = Cut(step.Text, MaxStepChars) ?? string.Empty,
                    isError = step.IsError ? 1 : 0,
                    now = Timestamp.Format(now),
                },
                tx,
                cancellationToken: k));
        }, ct);
    }

    public async Task<IReadOnlyList<StoredAgentStep>> ListStepsAsync(long taskId, int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<StepRow>(new CommandDefinition(
            "SELECT id, task_id, seq, kind, tool, text, is_error, created_utc FROM agent_task_steps WHERE task_id = @taskId ORDER BY seq LIMIT @limit",
            new { taskId, limit = Math.Clamp(limit, 1, MaxStepsPerTask) },
            cancellationToken: ct));
        return
        [
            .. rows.Select(row => new StoredAgentStep(
                row.Id,
                row.TaskId,
                (int)row.Seq,
                new AgentStep(EnumText.FromDb<AgentStepKind>(row.Kind), row.Text, row.Tool, row.IsError != 0),
                Timestamp.Parse(row.CreatedUtc))),
        ];
    }

    public Task<int> PruneAsync(DateTimeOffset endedBefore, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                $"DELETE FROM agent_tasks WHERE status IN {Ended} AND finished_utc < @before",
                new { before = Timestamp.Format(endedBefore) },
                tx,
                cancellationToken: k)),
            ct);

    public async Task<int> CountOpenAsync(string? requestedBy, long? parentTaskId, CancellationToken ct)
    {
        if (requestedBy is null && parentTaskId is null)
        {
            throw new ArgumentException("Count the open tasks of a client or of a parent task.");
        }

        await using var connection = await connections.OpenAsync(ct);
        return (int)await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM agent_tasks WHERE status IN ('queued', 'running') " +
            "AND (@requestedBy IS NULL OR requested_by = @requestedBy) AND (@parentTaskId IS NULL OR parent_task_id = @parentTaskId)",
            new { requestedBy, parentTaskId },
            cancellationToken: ct));
    }

    public async Task<int?> AheadOfAsync(long taskId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var ahead = await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            "SELECT (SELECT COUNT(*) FROM agent_tasks o WHERE o.agent_id = me.agent_id AND o.status = 'queued' AND o.id <> me.id " +
            "AND (o.priority > me.priority OR (o.priority = me.priority AND o.id < me.id))) " +
            "FROM agent_tasks me WHERE me.id = @taskId AND me.status = 'queued'",
            new { taskId },
            cancellationToken: ct));
        return ahead is { } count ? (int)count : null;
    }

    public async Task<IReadOnlyList<AgentTask>> ListOpenDescendantsAsync(long taskId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<TaskRow>(new CommandDefinition(
            "WITH RECURSIVE below(id, level) AS (" +
            "SELECT id, 1 FROM agent_tasks WHERE parent_task_id = @taskId AND id <> @taskId " +
            "UNION SELECT c.id, b.level + 1 FROM agent_tasks c JOIN below b ON c.parent_task_id = b.id WHERE b.level < @maxDepth AND c.id <> @taskId) " +
            Select + " JOIN below ON below.id = t.id WHERE t.status IN ('queued', 'running') ORDER BY below.level, t.id",
            new { taskId, maxDepth = MaxDescendantDepth },
            cancellationToken: ct));
        return [.. rows.DistinctBy(row => row.Id).Select(ToTask)];
    }

    public async Task<IReadOnlyList<string>> RecentPromptsAsync(long agentId, int count, CancellationToken ct)
    {
        var limit = Math.Clamp(count, 1, 20);
        await using var connection = await connections.OpenAsync(ct);
        var prompts = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT prompt FROM agent_tasks WHERE agent_id = @agentId AND source = @source GROUP BY prompt ORDER BY MAX(id) DESC LIMIT @limit",
            new { agentId, source = AgentTaskSources.Manual, limit },
            cancellationToken: ct));
        return [.. prompts];
    }

    private static async Task<AgentTask?> ReadAsync(SqliteConnection connection, SqliteTransaction tx, long id, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<TaskRow>(new CommandDefinition(Select + " WHERE t.id = @id", new { id }, tx, cancellationToken: ct));
        return row is null ? null : ToTask(row);
    }

    private static string? Cut(string? text, int max) => text is null || text.Length <= max ? text : text[..max];

    private static AgentTask ToTask(TaskRow row) => new(
        row.Id,
        row.AgentId,
        row.AgentName,
        row.Prompt,
        row.Workspace,
        row.Source,
        row.DedupeKey,
        (int)row.Priority,
        EnumText.FromDb<AgentTaskStatus>(row.Status),
        (int)row.Attempts,
        Timestamp.Parse(row.CreatedUtc),
        Timestamp.ParseNullable(row.StartedUtc),
        Timestamp.ParseNullable(row.FinishedUtc),
        row.Summary,
        row.Error,
        new AgentUsage(row.InputTokens, row.OutputTokens, row.CacheReadTokens, row.CacheWriteTokens),
        (int)row.Turns,
        (int)row.ToolCalls,
        row.Model,
        row.ParentTaskId,
        row.RequestedBy,
        (int)row.Depth,
        row.JobId,
        ReasonOf(row.EndReason));

    /// <summary>A reason this version does not know (written by a newer one) reads as none.</summary>
    private static AgentEndReason? ReasonOf(string? text) =>
        text is not null && Enum.TryParse<AgentEndReason>(text, ignoreCase: true, out var reason) && Enum.IsDefined(reason) ? reason : null;

    private sealed class TaskRow
    {
        public long Id { get; set; }

        public long AgentId { get; set; }

        public string AgentName { get; set; } = string.Empty;

        public string Prompt { get; set; } = string.Empty;

        public string? Workspace { get; set; }

        public string Source { get; set; } = string.Empty;

        public string? DedupeKey { get; set; }

        public long Priority { get; set; }

        public string Status { get; set; } = string.Empty;

        public long Attempts { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;

        public string? StartedUtc { get; set; }

        public string? FinishedUtc { get; set; }

        public string? Summary { get; set; }

        public string? Error { get; set; }

        public long InputTokens { get; set; }

        public long OutputTokens { get; set; }

        public long CacheReadTokens { get; set; }

        public long CacheWriteTokens { get; set; }

        public long Turns { get; set; }

        public long ToolCalls { get; set; }

        public string? Model { get; set; }

        public long? ParentTaskId { get; set; }

        public string? RequestedBy { get; set; }

        public long Depth { get; set; }

        public long? JobId { get; set; }

        public string? EndReason { get; set; }
    }

    private sealed class SummaryRow
    {
        public long AgentId { get; set; }

        public long Queued { get; set; }

        public long Running { get; set; }

        public string? LastStatus { get; set; }

        public string? LastFinishedUtc { get; set; }

        public long TokensToday { get; set; }
    }

    private sealed class StepRow
    {
        public long Id { get; set; }

        public long TaskId { get; set; }

        public long Seq { get; set; }

        public string Kind { get; set; } = string.Empty;

        public string? Tool { get; set; }

        public string Text { get; set; } = string.Empty;

        public long IsError { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;
    }
}
