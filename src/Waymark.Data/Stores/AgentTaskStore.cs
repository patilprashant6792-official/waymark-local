using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Core.Security;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

/// <summary>
/// The queue, its history and the conversations in SQLite. With a <paramref name="protector"/> (Waymark always gives one) a conversation's messages
/// are encrypted: they hold everything the agent read, and a copied database or backup should not.
/// </summary>
public sealed class AgentTaskStore(ISqliteConnectionFactory connections, IWriteQueue writes, IFieldProtector? protector = null) : IAgentTaskStore
{
    /// <summary>A transcript stops growing here; the audit trail still has every call.</summary>
    public const int MaxStepsPerTask = 2_000;

    public const int MaxStepChars = 8_000;
    public const int MaxSummaryChars = AgentRules.MaxAnswerChars;
    public const int MaxErrorChars = 2_000;
    public const int MaxIntentChars = 200;

    private const string ProtectedPrefix = "p1:";

    private const string SelectStart =
        "SELECT t.id, t.agent_id, a.name AS agent_name, t.prompt, t.workspace, t.source, t.dedupe_key, t.priority, t.status, t.attempts, " +
        "t.created_utc, t.started_utc, t.finished_utc, ";

    /// <summary>What a task spent and cost, also in runs that were interrupted: the row itself counts only its current run.</summary>
    internal const string SpentColumns =
        "t.input_tokens + COALESCE((SELECT SUM(x.input_tokens) FROM agent_task_attempts x WHERE x.task_id = t.id), 0) AS input_tokens, " +
        "t.output_tokens + COALESCE((SELECT SUM(x.output_tokens) FROM agent_task_attempts x WHERE x.task_id = t.id), 0) AS output_tokens, " +
        "t.cache_read_tokens + COALESCE((SELECT SUM(x.cache_read_tokens) FROM agent_task_attempts x WHERE x.task_id = t.id), 0) AS cache_read_tokens, " +
        "t.cache_write_tokens + COALESCE((SELECT SUM(x.cache_write_tokens) FROM agent_task_attempts x WHERE x.task_id = t.id), 0) AS cache_write_tokens, " +
        "(SELECT SUM(c.input_cost + c.output_cost + c.cache_read_cost + c.cache_write_cost) FROM agent_costs c WHERE c.task_id = t.id AND c.state <> 'none') AS cost, " +
        "EXISTS (SELECT 1 FROM agent_costs c WHERE c.task_id = t.id AND c.state = 'estimate') AS cost_estimated, " +
        "EXISTS (SELECT 1 FROM agent_costs c WHERE c.task_id = t.id AND c.state = 'none') AS cost_unpriced";

    private const string SelectEnd =
        ", t.error, " + SpentColumns + ", " +
        "t.turns, t.tool_calls, t.model, t.parent_task_id, t.requested_by, t.requested_by_agent_id, t.depth, t.job_id, t.end_reason, t.thread_id, t.thread_turn " +
        "FROM agent_tasks t JOIN agents a ON a.id = t.agent_id";

    private const string Select = SelectStart + "t.summary" + SelectEnd;

    /// <summary>The same without the answers, which can be long.</summary>
    private const string SelectBrief = SelectStart + "NULL AS summary" + SelectEnd;

    /// <summary>How far the walk below a task goes: past the deepest chain agents may build, so a damaged parent link cannot loop.</summary>
    private const int MaxDescendantDepth = 16;

    // A run that is interrupted starts from nothing: what it spent is kept with the day it started, and its counters begin again.
    private const string KeepSpent =
        "INSERT INTO agent_task_attempts (task_id, started_utc, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens) " +
        "SELECT id, started_utc, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens FROM agent_tasks " +
        "WHERE status = 'running' AND started_utc IS NOT NULL AND input_tokens + output_tokens + cache_read_tokens + cache_write_tokens > 0 AND ";

    private const string KeepSpentTwice =
        " ON CONFLICT (task_id, started_utc) DO UPDATE SET input_tokens = input_tokens + excluded.input_tokens, output_tokens = output_tokens + excluded.output_tokens, " +
        "cache_read_tokens = cache_read_tokens + excluded.cache_read_tokens, cache_write_tokens = cache_write_tokens + excluded.cache_write_tokens";

    private const string BackInTheQueue =
        "UPDATE agent_tasks SET status = 'queued', started_utc = NULL, input_tokens = 0, output_tokens = 0, cache_read_tokens = 0, cache_write_tokens = 0 WHERE status = 'running' AND ";

    private const string Ended = "('succeeded', 'failed', 'cancelled')";

    /// <summary>The id of a new task: never one a task had before, because ids are kept in other places (a task's parent, audit rows).</summary>
    private const string NextId =
        "(SELECT MAX(COALESCE((SELECT MAX(id) FROM agent_tasks), 0), COALESCE((SELECT last_id FROM agent_id_floors WHERE name = 'agent_tasks'), 0)) + 1)";

    public Task<(AgentTask Task, bool Duplicate)> EnqueueAsync(NewAgentTask task, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        return writes.ExecuteAsync<(AgentTask, bool)>((connection, tx, k) => EnqueueAsync(connection, tx, task, now, k), ct);
    }

    /// <summary>Queues the task inside a write that may do more.</summary>
    internal static async Task<(AgentTask Task, bool Duplicate)> EnqueueAsync(SqliteConnection connection, SqliteTransaction tx, NewAgentTask task, DateTimeOffset now, CancellationToken k)
    {
        // Deleted since the caller looked: a temporary agent whose time was over, or the owner did it.
        if (await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*) FROM agents WHERE id = @AgentId", new { task.AgentId }, tx, cancellationToken: k)) == 0)
        {
            throw new KeyNotFoundException("That agent no longer exists.");
        }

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

        if (task.Answers is { } answered)
        {
            var question = await connection.QuerySingleOrDefaultAsync<AnswerRow>(new CommandDefinition(
                "SELECT status, answer_task_id FROM wall_questions WHERE id = @QuestionId", new { answered.QuestionId }, tx, cancellationToken: k))
                ?? throw new InvalidOperationException("That question is no longer kept.");
            if (question.Status != EnumText.ToDb(WallQuestionStatus.Open))
            {
                // Pressed twice, or in two tabs: the first answer is on its way, or did its work.
                var first = question.AnswerTaskId is { } taskId ? await ReadAsync(connection, tx, taskId, k) : null;
                return (first ?? throw new InvalidOperationException("That question is no longer open."), true);
            }
        }

        long? threadId = null;
        long threadTurn = 0;
        if (task.ThreadId is { } continued)
        {
            var open = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                "SELECT id FROM agent_tasks WHERE thread_id = @continued AND status IN ('queued', 'running') LIMIT 1",
                new { continued },
                tx,
                cancellationToken: k));
            if (open is { } busy)
            {
                return ((await ReadAsync(connection, tx, busy, k))!, true);
            }

            threadId = continued;
            threadTurn = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                "UPDATE agent_threads SET turns = turns + 1, last_used_utc = @now WHERE id = @continued AND agent_id = @agentId RETURNING turns",
                new { continued, agentId = task.AgentId, now = Timestamp.Format(now) },
                tx,
                cancellationToken: k)) ?? throw new InvalidOperationException($"Conversation {continued} no longer exists.");
        }
        else if (task.OpensThread)
        {
            threadTurn = 1;
            threadId = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "INSERT INTO agent_threads (agent_id, workspace, opened_by, opened_by_agent_id, turns, created_utc, last_used_utc) " +
                "VALUES (@agentId, @workspace, @openedBy, @openedByAgentId, 1, @now, @now) RETURNING id",
                new { agentId = task.AgentId, workspace = task.Workspace, openedBy = task.RequestedBy, openedByAgentId = task.RequestedByAgentId, now = Timestamp.Format(now) },
                tx,
                cancellationToken: k));
        }

        var id = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO agent_tasks (id, agent_id, prompt, workspace, source, dedupe_key, priority, status, created_utc, parent_task_id, requested_by, requested_by_agent_id, depth, job_id, thread_id, thread_turn) " +
            $"VALUES ({NextId}, @agentId, @prompt, @workspace, @source, @dedupeKey, @priority, 'queued', @now, @parentTaskId, @requestedBy, @requestedByAgentId, @depth, @jobId, @threadId, @threadTurn) RETURNING id",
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
                requestedByAgentId = task.RequestedByAgentId,
                depth = task.Depth,
                jobId = task.JobId,
                threadId,
                threadTurn,
            },
            tx,
            cancellationToken: k));
        // In the same write as the task: an answer or a comment never stands without the work that acts on it, nor the other way round.
        if (task.Answers is { } answer)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE wall_questions SET status = 'answered', answer = @Text, answered_utc = @now, answer_task_id = @id, answer_failed = NULL, reasked = 0, snooze_until_utc = NULL WHERE id = @QuestionId",
                new { id, now = Timestamp.Format(now), answer.Text, answer.QuestionId },
                tx,
                cancellationToken: k));
        }
        else if (task.Comments is { } comment)
        {
            var written = await connection.ExecuteAsync(new CommandDefinition(
                comment.Retry is null
                    ? "INSERT INTO wall_comments (post_id, author, text, task_id, created_utc) SELECT id, 'owner', @Text, @id, @now FROM wall_posts WHERE id = @PostId"
                    : "UPDATE wall_comments SET task_id = @id, status = 'sent', error = NULL WHERE id = @Retry AND post_id = @PostId AND author = 'owner' AND status = 'failed'",
                new { id, now = Timestamp.Format(now), comment.Text, comment.PostId, comment.Retry },
                tx,
                cancellationToken: k));
            if (written == 0)
            {
                // Thrown inside the write, so the task goes with it.
                throw new InvalidOperationException(comment.Retry is null ? "That post is no longer kept." : "That comment is on its way already.");
            }
        }

        return ((await ReadAsync(connection, tx, id, k))!, false);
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
        {
            var ended = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_tasks SET status = @status, finished_utc = @now, summary = @summary, error = @error, input_tokens = @input, " +
                "output_tokens = @output, cache_read_tokens = @cacheRead, cache_write_tokens = @cacheWrite, turns = @turns, tool_calls = @toolCalls, " +
                "model = @model, end_reason = @endReason WHERE id = @taskId AND status = 'running'",
                new
                {
                    taskId,
                    status = EnumText.ToDb(outcome.Status),
                    now = Timestamp.Format(now),
                    summary = CutAnswer(outcome.Summary),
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
                cancellationToken: k)) > 0;
            if (!ended)
            {
                return false;
            }

            if (outcome.Report is { } report)
            {
                await AgentTrailStore.SaveReportAsync(connection, tx, taskId, report, now, k);
            }

            // The conversation moves on in the same write as its turn, so the two can never disagree.
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE agent_threads SET last_used_utc = @now WHERE id = (SELECT thread_id FROM agent_tasks WHERE id = @taskId)",
                new { taskId, now = Timestamp.Format(now) },
                tx,
                cancellationToken: k));
            if (outcome.Thread is { } thread)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE agent_threads SET history = @history, saved_turn = @turn WHERE id = @threadId AND id = (SELECT thread_id FROM agent_tasks WHERE id = @taskId)",
                    new { taskId, threadId = thread.ThreadId, turn = thread.Turn, history = Protect(thread.HistoryJson) },
                    tx,
                    cancellationToken: k));
            }

            return true;
        }, ct);
    }

    public Task<bool> RequeueAsync(long taskId, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) =>
        {
            await connection.ExecuteAsync(new CommandDefinition(KeepSpent + "id = @taskId" + KeepSpentTwice, new { taskId }, tx, cancellationToken: k));
            return await connection.ExecuteAsync(new CommandDefinition(BackInTheQueue + "id = @taskId", new { taskId }, tx, cancellationToken: k)) > 0;
        },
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
            await connection.ExecuteAsync(new CommandDefinition(KeepSpent + "attempts < @maxAttempts" + KeepSpentTwice, new { maxAttempts }, tx, cancellationToken: k));
            var requeued = await connection.ExecuteAsync(new CommandDefinition(BackInTheQueue + "attempts < @maxAttempts", new { maxAttempts }, tx, cancellationToken: k));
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
            " AND (@threadId IS NULL OR t.thread_id = @threadId) AND (@requestedByAgentId IS NULL OR t.requested_by_agent_id = @requestedByAgentId)" +
            " AND (@askedOnly = 0 OR (t.thread_id IS NULL AND t.source IN ('manual', 'api', 'agent')))" +
            " AND (@text IS NULL OR t.prompt LIKE @text ESCAPE '\\' OR t.summary LIKE @text ESCAPE '\\' OR t.error LIKE @text ESCAPE '\\')" +
            " ORDER BY t.id DESC LIMIT @limit",
            new
            {
                agentId = query.AgentId,
                status = query.Status is { } s ? EnumText.ToDb(s) : null,
                beforeId = query.BeforeId,
                limit,
                requestedBy = query.RequestedBy,
                requestedByAgentId = query.RequestedByAgentId,
                parentTaskId = query.ParentTaskId,
                source = query.Source,
                openOnly = query.OpenOnly ? 1 : 0,
                jobId = query.JobId,
                threadId = query.ThreadId,
                askedOnly = query.AskedOnly ? 1 : 0,
                text = string.IsNullOrWhiteSpace(query.Text) ? null : Contains(query.Text.Trim()),
            },
            cancellationToken: ct));
        return [.. rows.Select(ToTask)];
    }

    public async Task<IReadOnlyList<AgentTask>> ListByIdsAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(taskIds);
        if (taskIds.Count > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(taskIds), "At most 500 tasks at a time.");
        }

        if (taskIds.Count == 0)
        {
            return [];
        }

        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<TaskRow>(new CommandDefinition(Select + " WHERE t.id IN @ids", new { ids = taskIds.Distinct().ToArray() }, cancellationToken: ct));
        return [.. rows.Select(ToTask)];
    }

    public async Task<IReadOnlyList<AgentTask>> ListWorkAsync(AgentWorkQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await connections.OpenAsync(ct);
        // A client's work: it gave a turn of it, or a call of its own that went through was about one. Those calls have no line on Home, this work has.
        static string Clients(string task) =>
            $"({task}.source = @client OR EXISTS (SELECT 1 FROM audit_entries a WHERE a.agent_task_id = {task}.id AND a.category = 'tool' AND a.outcome = 'ok' " +
            "AND (a.actor IS NULL OR substr(a.actor, 1, length(@agents)) <> @agents)))";
        var rows = await connection.QueryAsync<TaskRow>(new CommandDefinition(
            SelectBrief +
            " WHERE " + (query.Open ? "t.status IN ('queued', 'running')" : $"t.status IN {Ended}") +
            " AND (t.thread_id IS NULL OR NOT EXISTS (SELECT 1 FROM agent_tasks n WHERE n.thread_id = t.thread_id AND n.id > t.id))" +
            $" AND (@clientsOnly = 0 OR {Clients("t")} OR EXISTS (SELECT 1 FROM agent_tasks c WHERE c.thread_id = t.thread_id AND {Clients("c")}))" +
            " ORDER BY COALESCE(t.finished_utc, t.created_utc) DESC, t.id DESC LIMIT @limit",
            new { clientsOnly = query.ClientsOnly ? 1 : 0, client = AgentTaskSources.Api, agents = AgentRules.ClientPrefix, limit = Math.Clamp(query.Limit, 1, 1_000) },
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
            "(SELECT COALESCE(SUM(s.tokens), 0) FROM agent_spending s WHERE s.agent_id = a.id AND s.started_utc >= @since) AS tokens_today " +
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
            "SELECT COALESCE(SUM(tokens), 0) FROM agent_spending WHERE agent_id = @agentId AND started_utc >= @since",
            new { agentId, since = Timestamp.Format(since) },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<AgentDayTokens>> TokensByDayAsync(long agentId, DateTimeOffset since, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        // A time is stored as UTC in ISO 8601, so its first ten characters are its day.
        var rows = await connection.QueryAsync<DayRow>(new CommandDefinition(
            "SELECT substr(started_utc, 1, 10) AS day, SUM(tokens) AS tokens FROM agent_spending WHERE agent_id = @agentId AND started_utc >= @since GROUP BY day ORDER BY day",
            new { agentId, since = Timestamp.Format(since) },
            cancellationToken: ct));
        return [.. rows.Select(row => new AgentDayTokens(DateOnly.ParseExact(row.Day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), row.Tokens))];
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
                "INSERT INTO agent_task_steps (task_id, seq, kind, tool, text, is_error, call_id, intent, created_utc) " +
                "SELECT @taskId, @seq, @kind, @tool, @text, @isError, @callId, @intent, @now WHERE EXISTS (SELECT 1 FROM agent_tasks WHERE id = @taskId)",
                new
                {
                    taskId,
                    seq = last + 1,
                    kind = EnumText.ToDb(step.Kind),
                    tool = step.Tool,
                    text = Cut(step.Text, MaxStepChars) ?? string.Empty,
                    isError = step.IsError ? 1 : 0,
                    callId = step.CallId,
                    intent = Cut(step.Intent, MaxIntentChars),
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
            "SELECT id, task_id, seq, kind, tool, text, is_error, call_id, intent, created_utc FROM agent_task_steps WHERE task_id = @taskId ORDER BY seq LIMIT @limit",
            new { taskId, limit = Math.Clamp(limit, 1, MaxStepsPerTask) },
            cancellationToken: ct));
        return
        [
            .. rows.Select(row => new StoredAgentStep(
                row.Id,
                row.TaskId,
                (int)row.Seq,
                new AgentStep(EnumText.FromDb<AgentStepKind>(row.Kind), row.Text, row.Tool, row.IsError != 0, row.CallId, row.Intent),
                Timestamp.Parse(row.CreatedUtc))),
        ];
    }

    public Task<int> PruneAsync(DateTimeOffset endedBefore, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                $"DELETE FROM agent_tasks WHERE status IN {Ended} AND finished_utc < @before " +
                "AND NOT EXISTS (SELECT 1 FROM agent_threads h WHERE h.id = agent_tasks.thread_id)",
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

    public async Task<IReadOnlyList<AgentConversationSummary>> ListConversationsAsync(long agentId, int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<ConversationRow>(new CommandDefinition(
            "SELECT g.thread_id, g.turns, first.prompt AS first_prompt, last.id AS last_task_id, last.status AS last_status, " +
            "COALESCE(last.finished_utc, last.started_utc, last.created_utc) AS last_at_utc, " +
            "EXISTS (SELECT 1 FROM agent_threads h WHERE h.id = g.thread_id) AS kept " +
            "FROM (SELECT thread_id, COUNT(*) AS turns, MIN(id) AS first_id, MAX(id) AS last_id FROM agent_tasks " +
            "WHERE agent_id = @agentId AND thread_id IS NOT NULL GROUP BY thread_id ORDER BY MAX(id) DESC LIMIT @limit) g " +
            "JOIN agent_tasks first ON first.id = g.first_id JOIN agent_tasks last ON last.id = g.last_id ORDER BY last.id DESC",
            new { agentId, limit = Math.Clamp(limit, 1, 200) },
            cancellationToken: ct));
        var list = rows.ToList();
        if (list.Count == 0)
        {
            return [];
        }

        // Who took part, in the order they first asked.
        var askers = (await connection.QueryAsync<AskerRow>(new CommandDefinition(
            "SELECT thread_id, source, requested_by FROM agent_tasks WHERE thread_id IN @threads GROUP BY thread_id, source, requested_by ORDER BY MIN(id)",
            new { threads = list.Select(row => row.ThreadId).ToArray() },
            cancellationToken: ct))).ToLookup(row => row.ThreadId, row => new AgentAsker(row.Source, row.RequestedBy));
        return
        [
            .. list.Select(row => new AgentConversationSummary(
                row.ThreadId,
                row.FirstPrompt,
                (int)row.Turns,
                [.. askers[row.ThreadId]],
                row.LastTaskId,
                EnumText.FromDb<AgentTaskStatus>(row.LastStatus),
                Timestamp.Parse(row.LastAtUtc),
                row.Kept != 0)),
        ];
    }

    public async Task<IReadOnlyList<AgentRoutine>> ListRoutinesAsync(long agentId, DateTimeOffset since, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<RoutineRow>(new CommandDefinition(
            "SELECT g.source, g.job_id, g.today, g.failed_today, last.id AS last_task_id, last.status AS last_status, " +
            "COALESCE(last.finished_utc, last.started_utc, last.created_utc) AS last_at_utc " +
            "FROM (SELECT source, job_id, MAX(id) AS last_id, SUM(CASE WHEN created_utc >= @since THEN 1 ELSE 0 END) AS today, " +
            "SUM(CASE WHEN created_utc >= @since AND status = 'failed' THEN 1 ELSE 0 END) AS failed_today " +
            "FROM agent_tasks WHERE agent_id = @agentId AND source IN ('schedule', 'event') GROUP BY source, job_id) g " +
            "JOIN agent_tasks last ON last.id = g.last_id ORDER BY last.id DESC",
            new { agentId, since = Timestamp.Format(since) },
            cancellationToken: ct));
        return
        [
            .. rows.Select(row => new AgentRoutine(
                row.Source,
                row.JobId,
                (int)row.Today,
                (int)row.FailedToday,
                row.LastTaskId,
                EnumText.FromDb<AgentTaskStatus>(row.LastStatus),
                Timestamp.Parse(row.LastAtUtc))),
        ];
    }

    public async Task<IReadOnlyList<AgentNow>> ListNowAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<NowRow>(new CommandDefinition(
            "SELECT t.agent_id, t.id AS task_id, t.prompt, t.workspace, s.tool, s.intent FROM agent_tasks t " +
            "LEFT JOIN agent_task_steps s ON s.task_id = t.id AND s.seq = " +
            "(SELECT MAX(c.seq) FROM agent_task_steps c WHERE c.task_id = t.id AND c.kind = 'toolcall') " +
            "WHERE t.status = 'running' ORDER BY t.id",
            cancellationToken: ct));
        return [.. rows.Select(row => new AgentNow(row.AgentId, row.TaskId, row.Prompt, row.Tool, row.Intent, row.Workspace))];
    }
    public async Task<AgentThread?> GetThreadAsync(long threadId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<ThreadRow>(new CommandDefinition(
            "SELECT id, agent_id, workspace, opened_by, opened_by_agent_id, turns, saved_turn, created_utc, last_used_utc FROM agent_threads WHERE id = @threadId",
            new { threadId },
            cancellationToken: ct));
        return row is null
            ? null
            : new AgentThread(row.Id, row.AgentId, row.Workspace, row.OpenedBy, (int)row.Turns, (int)row.SavedTurn, Timestamp.Parse(row.CreatedUtc), Timestamp.Parse(row.LastUsedUtc), row.OpenedByAgentId);
    }

    public async Task<AgentThreadHistory> ReadThreadHistoryAsync(long threadId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var stored = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT history FROM agent_threads WHERE id = @threadId",
            new { threadId },
            cancellationToken: ct));
        if (stored is null || !stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
        {
            return new AgentThreadHistory(stored, false);
        }

        var json = protector?.Unprotect(stored[ProtectedPrefix.Length..]);
        return new AgentThreadHistory(json, json is null);
    }

    public Task<int> PruneThreadsAsync(DateTimeOffset lastUsedBefore, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM agent_threads WHERE last_used_utc < @before " +
                "AND NOT EXISTS (SELECT 1 FROM agent_tasks t WHERE t.thread_id = agent_threads.id AND t.status IN ('queued', 'running'))",
                new { before = Timestamp.Format(lastUsedBefore) },
                tx,
                cancellationToken: k)),
            ct);

    private string Protect(string json) => protector is null ? json : ProtectedPrefix + protector.Protect(json);

    private static async Task<AgentTask?> ReadAsync(SqliteConnection connection, SqliteTransaction tx, long id, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<TaskRow>(new CommandDefinition(Select + " WHERE t.id = @id", new { id }, tx, cancellationToken: ct));
        return row is null ? null : ToTask(row);
    }

    /// <summary>A LIKE pattern for text anywhere in a value; % and _ in it stand for themselves.</summary>
    private static string Contains(string text) =>
        "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
    private static string? Cut(string? text, int max) => text is null || text.Length <= max ? text : text[..max];

    /// <summary>An answer goes back to whoever asked: one that is cut says so, or they would take a part for the whole.</summary>
    private static string? CutAnswer(string? text) => text is null ? null : AgentConversation.Cut(text, MaxSummaryChars);

    internal static AgentTask ToTask(TaskRow row) => new(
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
        ReasonOf(row.EndReason),
        row.ThreadId,
        (int)row.ThreadTurn,
        row.RequestedByAgentId,
        row.Cost is null && row.CostUnpriced == 0 ? null : new AgentCost(row.Cost ?? 0, row.CostEstimated != 0, row.CostUnpriced != 0));

    /// <summary>A reason this version does not know (written by a newer one) reads as none.</summary>
    private static AgentEndReason? ReasonOf(string? text) =>
        text is not null && Enum.TryParse<AgentEndReason>(text, ignoreCase: true, out var reason) && Enum.IsDefined(reason) ? reason : null;

    private sealed class AnswerRow
    {
        public string Status { get; set; } = string.Empty;

        public long? AnswerTaskId { get; set; }
    }

    /// <summary>A task as the queries read it; the trail reads the same columns with its number beside them.</summary>
    internal class TaskRow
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

        public long? Cost { get; set; }

        public long CostEstimated { get; set; }

        public long CostUnpriced { get; set; }

        public long Turns { get; set; }

        public long ToolCalls { get; set; }

        public string? Model { get; set; }

        public long? ParentTaskId { get; set; }

        public string? RequestedBy { get; set; }

        public long? RequestedByAgentId { get; set; }

        public long Depth { get; set; }

        public long? JobId { get; set; }

        public string? EndReason { get; set; }

        public long? ThreadId { get; set; }

        public long ThreadTurn { get; set; }
    }

    private sealed class ThreadRow
    {
        public long Id { get; set; }

        public long AgentId { get; set; }

        public string? Workspace { get; set; }

        public string? OpenedBy { get; set; }

        public long? OpenedByAgentId { get; set; }

        public long Turns { get; set; }

        public long SavedTurn { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;

        public string LastUsedUtc { get; set; } = string.Empty;
    }

    private sealed class ConversationRow
    {
        public long ThreadId { get; set; }

        public long Turns { get; set; }

        public string FirstPrompt { get; set; } = string.Empty;

        public long LastTaskId { get; set; }

        public string LastStatus { get; set; } = string.Empty;

        public string LastAtUtc { get; set; } = string.Empty;

        public long Kept { get; set; }
    }

    private sealed class AskerRow
    {
        public long ThreadId { get; set; }

        public string Source { get; set; } = string.Empty;

        public string? RequestedBy { get; set; }
    }

    private sealed class RoutineRow
    {
        public string Source { get; set; } = string.Empty;

        public long? JobId { get; set; }

        public long Today { get; set; }

        public long FailedToday { get; set; }

        public long LastTaskId { get; set; }

        public string LastStatus { get; set; } = string.Empty;

        public string LastAtUtc { get; set; } = string.Empty;
    }

    private sealed class NowRow
    {
        public long AgentId { get; set; }

        public long TaskId { get; set; }

        public string Prompt { get; set; } = string.Empty;

        public string? Tool { get; set; }

        public string? Intent { get; set; }

        public string? Workspace { get; set; }
    }

    private sealed class DayRow
    {
        public string Day { get; set; } = string.Empty;

        public long Tokens { get; set; }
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

        public long? CallId { get; set; }

        public string? Intent { get; set; }
        public string CreatedUtc { get; set; } = string.Empty;
    }
}
