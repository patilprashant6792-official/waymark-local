using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

/// <summary>
/// The wall in SQLite: what the owner reads and does. What agents ask and what becomes of it is in WallStore.Asks.cs. An answer and a comment are written
/// with their task (<see cref="AgentTaskStore"/>), and what the end of that task means for them by a trigger (migration 048), so no way to end is missed.
/// </summary>
public sealed partial class WallStore(ISqliteConnectionFactory connections, IWriteQueue writes) : IWallStore
{
    public const int MaxAtOnce = 500;
    private const int EventTextChars = 200;
    private const string Live = "('open', 'answered', 'muted')";

    /// <summary>A post can be judged once the run behind it ended well, or is no longer kept.</summary>
    private const string PostIsReady = "p.status = 'pending' AND (p.task_id IS NULL OR EXISTS (SELECT 1 FROM agent_tasks t WHERE t.id = p.task_id AND t.status = 'succeeded'))";

    private const string SelectQuestion =
        "SELECT q.id, q.workspace, q.text, q.text_key, q.status, q.blocking, q.options, q.times_asked, q.hidden_asks, q.answer, q.answered_utc, q.answer_task_id, q.answer_failed, " +
        "q.snooze_until_utc, q.post_id, q.created_utc, q.last_asked_utc, q.closed_utc FROM wall_questions q ";

    private const string SelectPost =
        "SELECT p.id, p.workspace, p.agent_id, p.agent_name, p.task_id, p.kind, p.title, p.body, p.status, p.reason, p.joined_to, p.owner_verdict, p.repeats, p.submitted_utc, " +
        "p.published_utc, p.activity_utc, p.label FROM wall_posts p ";

    private const string SelectAsk =
        "SELECT k.id, k.question_id, k.workspace, k.agent_id, k.agent_name, k.task_id, k.text, k.text_key, k.source, k.blocking, k.options, k.verdict, k.reason, k.asked_utc FROM wall_asks k ";

    public Task<long> PostAsync(NewWallPost post, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(post);
        return writes.ExecuteAsync<long>((connection, tx, k) => PostAsync(connection, tx, post, now, k), ct);
    }

    /// <summary>The same inside a write that is under way: the end of a run hands in its update with it.</summary>
    internal static Task<long> PostAsync(SqliteConnection connection, SqliteTransaction tx, NewWallPost post, DateTimeOffset now, CancellationToken ct) =>
        connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO wall_posts (workspace, agent_id, agent_name, task_id, kind, title, body, label, submitted_utc, activity_utc) " +
            "VALUES (@workspace, @AgentId, @AgentName, @TaskId, @kind, @title, @body, @label, @at, @at) RETURNING id",
            new
            {
                workspace = post.Workspace ?? string.Empty,
                post.AgentId,
                post.AgentName,
                post.TaskId,
                kind = EnumText.ToDb(post.Kind),
                title = WallRules.Cut(post.Title, WallRules.MaxTitleChars),
                body = WallRules.Cut(post.Body, WallRules.MaxBodyChars),
                label = post.Label is { } label ? EnumText.ToDb(label) : null,
                at = Timestamp.Format(now),
            },
            tx,
            cancellationToken: ct));

    public Task<string?> DecidePostAsync(long postId, WallPostStatus status, long? joinTo, string? reason, DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<string?>(async (connection, tx, k) =>
        {
            if (status == WallPostStatus.Joined)
            {
                var fits = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COUNT(*) FROM wall_posts other JOIN wall_posts p ON p.id = @postId WHERE other.id = @joinTo AND other.id <> p.id AND other.status = 'published' AND other.workspace = p.workspace",
                    new { postId, joinTo },
                    tx,
                    cancellationToken: k));
                if (fits == 0)
                {
                    return "A report can only join another one of its workspace that is on the wall.";
                }
            }

            var published = status == WallPostStatus.Published;
            var changed = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE wall_posts AS p SET status = @status, reason = @reason, joined_to = @joinTo, published_utc = CASE WHEN @published THEN @at END, " +
                $"activity_utc = CASE WHEN @published THEN @at ELSE p.activity_utc END WHERE p.id = @postId AND {PostIsReady}",
                new { postId, status = EnumText.ToDb(status), reason = published ? null : reason, joinTo = status == WallPostStatus.Joined ? joinTo : null, published, at = Timestamp.Format(now) },
                tx,
                cancellationToken: k));
            if (changed == 0)
            {
                return $"Report {postId} does not wait for a verdict.";
            }

            if (published)
            {
                await EventAsync(connection, tx, WallEventKind.Post, postId, null, now, k);
            }

            return null;
        }, ct);

    public async Task<IReadOnlyList<WallPost>> PostsAsync(WallPostQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<PostRow>(new CommandDefinition(
            SelectPost +
            "WHERE p.status IN @statuses AND (@Workspace IS NULL OR p.workspace = @Workspace) AND (@AgentId IS NULL OR p.agent_id = @AgentId) " +
            "AND (@text IS NULL OR instr(lower(p.title || char(10) || p.body || char(10) || p.agent_name), @text) > 0) ORDER BY p.activity_utc DESC, p.id DESC LIMIT @limit",
            new { statuses = Names(query.Statuses), query.Workspace, query.AgentId, text = Wanted(query.Text), limit = Math.Clamp(query.Limit, 1, MaxAtOnce) },
            cancellationToken: ct));
        return [.. rows.Select(ToPost)];
    }

    public async Task<int> CountPostsAsync(IReadOnlyList<WallPostStatus> statuses, DateTimeOffset since, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return (int)await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM wall_posts WHERE status IN @statuses AND submitted_utc >= @since",
            new { statuses = Names(statuses), since = Timestamp.Format(since) },
            cancellationToken: ct));
    }

    public async Task<WallPost?> GetPostAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PostRow>(new CommandDefinition(SelectPost + "WHERE p.id = @id", new { id }, cancellationToken: ct));
        return row is null ? null : ToPost(row);
    }

    public async Task<IReadOnlyList<WallComment>> CommentsAsync(IReadOnlyCollection<long> postIds, CancellationToken ct)
    {
        var ids = Checked(postIds);
        if (ids.Length == 0)
        {
            return [];
        }

        await using var connection = await connections.OpenAsync(ct);
        // A reply stands under the comment it answers, also when another comment was written meanwhile.
        var rows = await connection.QueryAsync<CommentRow>(new CommandDefinition(
            "SELECT id, post_id, author, text, task_id, reply_to, status, error, created_utc FROM wall_comments WHERE post_id IN @ids ORDER BY post_id, COALESCE(reply_to, id), id",
            new { ids },
            cancellationToken: ct));
        return
        [
            .. rows.Select(row => new WallComment(
                row.Id, row.PostId, row.Author == "owner", row.Text, row.TaskId, row.ReplyTo, EnumText.FromDb<WallCommentStatus>(row.Status), row.Error, Timestamp.Parse(row.CreatedUtc))),
        ];
    }

    public async Task<IReadOnlyList<WallQuestion>> QuestionsAsync(WallQuestionQuery query, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await connections.OpenAsync(ct);
        var rows = (await connection.QueryAsync<QuestionRow>(new CommandDefinition(
            SelectQuestion +
            "WHERE q.status IN @statuses AND (@WithSnoozed OR q.snooze_until_utc IS NULL OR q.snooze_until_utc <= @now) " +
            "AND (@AgentId IS NULL OR EXISTS (SELECT 1 FROM wall_asks k WHERE k.question_id = q.id AND k.agent_id = @AgentId)) " +
            "AND (@text IS NULL OR instr(lower(q.text), @text) > 0 OR EXISTS (SELECT 1 FROM wall_asks k WHERE k.question_id = q.id AND instr(lower(k.agent_name), @text) > 0)) " +
            "ORDER BY q.status = 'answered', q.blocking DESC, q.last_asked_utc DESC, q.id DESC LIMIT @limit",
            new { statuses = Names(query.Statuses), query.WithSnoozed, now = Timestamp.Format(now), query.AgentId, text = Wanted(query.Text), limit = Math.Clamp(query.Limit, 1, MaxAtOnce) },
            cancellationToken: ct))).ToList();
        if (rows.Count == 0)
        {
            return [];
        }

        var askers = await connection.QueryAsync<AskerRow>(new CommandDefinition(
            "SELECT question_id, agent_id, agent_name FROM wall_asks WHERE question_id IN @ids GROUP BY question_id, agent_id, agent_name ORDER BY MAX(asked_utc) DESC, MAX(id) DESC",
            new { ids = rows.Select(row => row.Id).ToArray() },
            cancellationToken: ct));
        var byQuestion = askers.ToLookup(asker => asker.QuestionId, asker => new WallAsker(asker.AgentId, asker.AgentName));
        return [.. rows.Select(row => ToQuestion(row) with { Askers = [.. byQuestion[row.Id]] })];
    }

    public async Task<WallQuestion?> GetQuestionAsync(long id, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<QuestionRow>(new CommandDefinition(SelectQuestion + "WHERE q.id = @id", new { id }, cancellationToken: ct));
        return row is null ? null : ToQuestion(row);
    }

    public async Task<IReadOnlyList<WallAsk>> AsksAsync(long questionId, int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<AskRow>(new CommandDefinition(
            SelectAsk + "WHERE k.question_id = @questionId ORDER BY k.asked_utc DESC, k.id DESC LIMIT @limit",
            new { questionId, limit = Math.Clamp(limit, 1, MaxAtOnce) },
            cancellationToken: ct));
        return [.. rows.Select(ToAsk)];
    }

    public async Task<IReadOnlyDictionary<long, WallRunMarks>> MarksAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct)
    {
        var ids = Checked(taskIds);
        if (ids.Length == 0)
        {
            return new Dictionary<long, WallRunMarks>();
        }

        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<MarkRow>(new CommandDefinition(
            "SELECT task_id, SUM(posted) AS posted, SUM(asked) AS asked, SUM(repeated) AS repeated FROM (" +
            "SELECT task_id, 1 AS posted, 0 AS asked, 0 AS repeated FROM wall_posts WHERE task_id IN @ids AND status = 'published' " +
            "UNION ALL SELECT task_id, 0, verdict IN ('new', 'fallback'), verdict NOT IN ('new', 'fallback') FROM wall_asks WHERE task_id IN @ids AND question_id IS NOT NULL) GROUP BY task_id",
            new { ids },
            cancellationToken: ct));
        return rows.ToDictionary(row => row.TaskId, row => new WallRunMarks(row.Posted > 0, (int)row.Asked, (int)row.Repeated));
    }

    public Task<bool> SetQuestionStatusAsync(long id, IReadOnlyList<WallQuestionStatus> from, WallQuestionStatus to, DateTimeOffset now, CancellationToken ct)
    {
        var closes = to is WallQuestionStatus.Resolved or WallQuestionStatus.Dismissed;
        return writes.ExecuteAsync<bool>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE wall_questions AS q SET status = @to, closed_utc = @closed, snooze_until_utc = NULL WHERE q.id = @id AND q.status IN @from " +
                // Opened again while the same question was asked anew: that one stays.
                $"AND (@closes OR NOT EXISTS (SELECT 1 FROM wall_questions o WHERE o.id <> q.id AND o.workspace = q.workspace AND o.text_key = q.text_key AND o.status IN {Live}))",
                new { id, from = Names(from), to = EnumText.ToDb(to), closes, closed = closes ? Timestamp.Format(now) : null },
                tx,
                cancellationToken: k)) > 0, ct);
    }

    public async Task<int> DismissAsync(IReadOnlyCollection<long> ids, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var all = ids.Distinct().Take(MaxAtOnce).ToArray();
        return all.Length == 0
            ? 0
            : await writes.ExecuteAsync<int>((connection, tx, k) => connection.ExecuteAsync(new CommandDefinition(
                "UPDATE wall_questions SET status = 'dismissed', closed_utc = @closed, snooze_until_utc = NULL WHERE id IN @all AND status = 'open'",
                new { all, closed = Timestamp.Format(now) },
                tx,
                cancellationToken: k)), ct);
    }
    public Task<bool> AnswerWithoutWorkAsync(long id, string answer, DateTimeOffset now, CancellationToken ct) =>
        ChangeAsync(
            "UPDATE wall_questions SET status = 'resolved', answer = @answer, answered_utc = @at, answer_task_id = NULL, answer_failed = NULL, closed_utc = @at, snooze_until_utc = NULL WHERE id = @id AND status = 'open'",
            new { id, answer, at = Timestamp.Format(now) },
            ct);

    public async Task<long?> QuestionOfAskAsync(long askId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT question_id FROM wall_asks WHERE id = @askId", new { askId }, cancellationToken: ct));
    }
    public Task<bool> SnoozeAsync(long id, DateTimeOffset? until, CancellationToken ct) =>
        ChangeAsync("UPDATE wall_questions SET snooze_until_utc = @until WHERE id = @id AND status = 'open'", new { id, until = Timestamp.FormatNullable(until) }, ct);

    public Task<bool> OverruleAsync(long postId, bool post, DateTimeOffset now, CancellationToken ct) =>
        ChangeAsync(
            post
                ? "UPDATE wall_posts SET status = 'published', owner_verdict = 'post', joined_to = NULL, published_utc = @at, activity_utc = @at WHERE id = @postId AND status IN ('held', 'joined', 'unreviewed')"
                : "UPDATE wall_posts SET owner_verdict = 'right' WHERE id = @postId AND status IN ('held', 'joined', 'unreviewed')",
            new { postId, at = Timestamp.Format(now) },
            ct);

    public async Task<IReadOnlyList<WallPost>> OverrulesAsync(int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<PostRow>(new CommandDefinition(
            SelectPost + "WHERE p.owner_verdict IS NOT NULL ORDER BY p.id DESC LIMIT @limit",
            new { limit = Math.Clamp(limit, 1, MaxAtOnce) },
            cancellationToken: ct));
        return [.. rows.Select(ToPost)];
    }

    public Task<int> SystemPostAsync(NewWallPost post, string repeatKey, bool count, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(post);
        return writes.ExecuteAsync<int>(async (connection, tx, k) =>
        {
            var values = new
            {
                repeatKey,
                workspace = post.Workspace ?? string.Empty,
                post.AgentId,
                post.AgentName,
                post.TaskId,
                title = WallRules.Cut(post.Title, WallRules.MaxTitleChars),
                body = WallRules.Cut(post.Body, WallRules.MaxBodyChars),
                at = Timestamp.Format(now),
            };
            if (await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition("SELECT repeats FROM wall_posts WHERE repeat_key = @repeatKey", values, tx, cancellationToken: k)) is { } before)
            {
                if (!count)
                {
                    return (int)before;
                }

                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE wall_posts SET repeats = repeats + 1, title = @title, body = @body, task_id = @TaskId, activity_utc = @at WHERE repeat_key = @repeatKey", values, tx, cancellationToken: k));
                return (int)before + 1;
            }

            var id = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "INSERT INTO wall_posts (workspace, agent_id, agent_name, task_id, kind, title, body, status, repeat_key, submitted_utc, published_utc, activity_utc) " +
                "VALUES (@workspace, @AgentId, @AgentName, @TaskId, 'system', @title, @body, 'published', @repeatKey, @at, @at, @at) RETURNING id",
                values,
                tx,
                cancellationToken: k));
            await EventAsync(connection, tx, WallEventKind.Post, id, null, now, k);
            return 1;
        }, ct);
    }

    public async Task<WallCounts> CountsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var row = await connection.QuerySingleAsync<CountsRow>(new CommandDefinition(
            "SELECT (SELECT COUNT(*) FROM wall_events WHERE no > COALESCE((SELECT no FROM wall_place WHERE id = 1), 0)) AS new_events, " +
            "(SELECT COALESCE(MAX(no), 0) FROM wall_events) AS last_event, " +
            "(SELECT COUNT(*) FROM wall_questions WHERE status = 'open' AND (snooze_until_utc IS NULL OR snooze_until_utc <= @now)) AS open_questions, " +
            $"(SELECT COUNT(*) FROM wall_asks WHERE verdict IS NULL) + (SELECT COUNT(*) FROM wall_posts p WHERE {PostIsReady}) AS waiting, " +
            "(SELECT COUNT(*) FROM wall_asks WHERE verdict IS NULL AND source = 'import') AS imported",
            new { now = Timestamp.Format(now) },
            cancellationToken: ct));
        return new WallCounts((int)row.NewEvents, row.LastEvent, (int)row.OpenQuestions, (int)row.Waiting, (int)row.Imported);
    }

    public async Task<IReadOnlyList<WallEvent>> EventsAsync(long after, int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<EventRow>(new CommandDefinition(
            "SELECT e.no, e.kind, e.post_id, e.question_id, e.at_utc, COALESCE(q.times_asked, 0) AS times_asked, COALESCE(q.blocking, 0) AS blocking, " +
            "COALESCE(p.agent_name, (SELECT k.agent_name FROM wall_asks k WHERE k.question_id = e.question_id ORDER BY k.asked_utc DESC, k.id DESC LIMIT 1), '') AS agent_name, " +
            // A reply is told with its own words, a failed one with the reason.
            "substr(COALESCE(r.text, c.error, q.text, p.title, ''), 1, @chars) AS text " +
            "FROM wall_events e LEFT JOIN wall_posts p ON p.id = e.post_id LEFT JOIN wall_questions q ON q.id = e.question_id LEFT JOIN wall_comments c ON c.id = e.comment_id " +
            "LEFT JOIN wall_comments r ON r.reply_to = e.comment_id AND e.kind = 'reply' WHERE e.no > @after GROUP BY e.no ORDER BY e.no DESC LIMIT @limit",
            new { after, chars = EventTextChars, limit = Math.Clamp(limit, 1, MaxAtOnce) },
            cancellationToken: ct));
        return
        [
            .. rows.Select(row => new WallEvent(
                row.No, EnumText.FromDb<WallEventKind>(row.Kind), row.PostId, row.QuestionId, row.AgentName, row.Text, (int)row.TimesAsked, row.Blocking != 0, Timestamp.Parse(row.AtUtc))),
        ];
    }

    public async Task<long> SeenAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COALESCE((SELECT no FROM wall_place WHERE id = 1), 0)", cancellationToken: ct));
    }

    // Never past the newest event: a number from a page that shows another database's state would hide what comes.
    public Task<bool> MoveSeenAsync(long no, DateTimeOffset now, CancellationToken ct) =>
        ChangeAsync(
            "INSERT INTO wall_place (id, no, at_utc) SELECT 1, MIN(@no, (SELECT COALESCE(MAX(no), 0) FROM wall_events)), @at WHERE true " +
            "ON CONFLICT (id) DO UPDATE SET no = excluded.no, at_utc = excluded.at_utc WHERE excluded.no > wall_place.no",
            new { no, at = Timestamp.Format(now) },
            ct);

    public async Task<IReadOnlyDictionary<long, int>> WaitingByAgentAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<AgentCountRow>(new CommandDefinition(
            "SELECT k.agent_id, COUNT(DISTINCT q.id) AS number FROM wall_questions q JOIN wall_asks k ON k.question_id = q.id " +
            "WHERE q.status = 'open' AND (q.snooze_until_utc IS NULL OR q.snooze_until_utc <= @now) AND k.agent_id IS NOT NULL GROUP BY k.agent_id",
            new { now = Timestamp.Format(now) },
            cancellationToken: ct));
        return rows.ToDictionary(row => row.AgentId, row => (int)row.Number);
    }

    public async Task<IReadOnlyDictionary<long, WallPost>> LastPostsAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var rows = await connection.QueryAsync<PostRow>(new CommandDefinition(
            SelectPost +
            "WHERE p.id IN (SELECT id FROM (SELECT id, ROW_NUMBER() OVER (PARTITION BY agent_id ORDER BY published_utc DESC, id DESC) AS place " +
            "FROM wall_posts WHERE status = 'published' AND kind <> 'system' AND agent_id IS NOT NULL) WHERE place = 1)",
            cancellationToken: ct));
        return rows.ToDictionary(row => row.AgentId!.Value, ToPost);
    }

    public async Task<bool> TouchesAsync(long taskId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM wall_posts WHERE task_id = @taskId) OR EXISTS (SELECT 1 FROM wall_asks WHERE task_id = @taskId) " +
            "OR EXISTS (SELECT 1 FROM wall_comments WHERE task_id = @taskId) OR EXISTS (SELECT 1 FROM wall_questions WHERE answer_task_id = @taskId)",
            new { taskId },
            cancellationToken: ct)) != 0;
    }

    public Task<int> ExpireAsync(DateTimeOffset askedBefore, DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<int>((connection, tx, k) => connection.ExecuteAsync(new CommandDefinition(
            "UPDATE wall_questions SET status = 'dismissed', closed_utc = @at, snooze_until_utc = NULL WHERE status = 'open' AND last_asked_utc < @asked AND (snooze_until_utc IS NULL OR snooze_until_utc <= @at)",
            new { at = Timestamp.Format(now), asked = Timestamp.Format(askedBefore) },
            tx,
            cancellationToken: k)), ct);
    // Muted questions stay: the row is what keeps them quiet. So does what the owner said about a post, for a while as an example.
    public Task<int> PruneAsync(DateTimeOffset closedBefore, DateTimeOffset heldBefore, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM wall_questions WHERE status IN ('resolved', 'dismissed') AND closed_utc < @closed AND last_asked_utc < @closed; " +
                "DELETE FROM wall_asks WHERE verdict = 'notquestion' AND question_id IS NULL AND decided_utc < @held; " +
                "DELETE FROM wall_posts WHERE status IN ('held', 'joined', 'unreviewed') AND submitted_utc < CASE WHEN owner_verdict IS NULL THEN @held ELSE @closed END",
                new { closed = Timestamp.Format(closedBefore), held = Timestamp.Format(heldBefore) },
                tx,
                cancellationToken: k)), ct);

    private Task<bool> ChangeAsync(string sql, object parameters, CancellationToken ct) =>
        writes.ExecuteAsync<bool>(async (connection, tx, k) => await connection.ExecuteAsync(new CommandDefinition(sql, parameters, tx, cancellationToken: k)) > 0, ct);

    private static Task EventAsync(SqliteConnection connection, SqliteTransaction tx, WallEventKind kind, long? postId, long? questionId, DateTimeOffset now, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO wall_events (kind, post_id, question_id, at_utc) VALUES (@kind, @postId, @questionId, @at)",
            new { kind = EnumText.ToDb(kind), postId, questionId, at = Timestamp.Format(now) },
            tx,
            cancellationToken: ct));

    private static long[] Checked(IReadOnlyCollection<long> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return ids.Count > MaxAtOnce ? throw new ArgumentOutOfRangeException(nameof(ids), $"At most {MaxAtOnce} at a time.") : [.. ids.Distinct()];
    }

    private static string[] Names<T>(IEnumerable<T> values) where T : struct, Enum => [.. values.Select(EnumText.ToDb)];

    private static string? Wanted(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim().ToLowerInvariant();

    private static string? Place(string workspace) => workspace.Length == 0 ? null : workspace;

    private static WallQuestion ToQuestion(QuestionRow row) => new(
        row.Id,
        Place(row.Workspace),
        row.Text,
        EnumText.FromDb<WallQuestionStatus>(row.Status),
        row.Blocking != 0,
        row.Options is null ? [] : JsonSerializer.Deserialize<string[]>(row.Options) ?? [],
        (int)row.TimesAsked,
        (int)row.HiddenAsks,
        row.Answer,
        Timestamp.ParseNullable(row.AnsweredUtc),
        row.AnswerTaskId,
        row.AnswerFailed,
        Timestamp.ParseNullable(row.SnoozeUntilUtc),
        row.PostId,
        Timestamp.Parse(row.CreatedUtc),
        Timestamp.Parse(row.LastAskedUtc),
        Timestamp.ParseNullable(row.ClosedUtc));

    private static WallPost ToPost(PostRow row) => new(
        row.Id,
        Place(row.Workspace),
        row.AgentId,
        row.AgentName,
        row.TaskId,
        EnumText.FromDb<WallPostKind>(row.Kind),
        row.Title,
        row.Body,
        EnumText.FromDb<WallPostStatus>(row.Status),
        row.Reason,
        row.JoinedTo,
        row.OwnerVerdict is null ? null : row.OwnerVerdict == "post",
        (int)row.Repeats,
        Timestamp.Parse(row.SubmittedUtc),
        Timestamp.ParseNullable(row.PublishedUtc),
        Timestamp.Parse(row.ActivityUtc),
        row.Label is { } label ? EnumText.FromDb<WallPostLabel>(label) : null);

    private static WallAsk ToAsk(AskRow row) => new(
        row.Id,
        row.QuestionId,
        Place(row.Workspace),
        row.AgentId,
        row.AgentName,
        row.TaskId,
        row.Text,
        EnumText.FromDb<WallAskSource>(row.Source),
        row.Blocking != 0,
        row.Verdict is null ? null : EnumText.FromDb<WallAskVerdict>(row.Verdict),
        row.Reason,
        Timestamp.Parse(row.AskedUtc));

    private sealed class QuestionRow
    {
        public long Id { get; set; }

        public string Workspace { get; set; } = string.Empty;

        public string Text { get; set; } = string.Empty;

        public string TextKey { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public long Blocking { get; set; }

        public string? Options { get; set; }

        public long TimesAsked { get; set; }

        public long HiddenAsks { get; set; }

        public string? Answer { get; set; }

        public string? AnsweredUtc { get; set; }

        public long? AnswerTaskId { get; set; }

        public string? AnswerFailed { get; set; }

        public string? SnoozeUntilUtc { get; set; }

        public long? PostId { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;

        public string LastAskedUtc { get; set; } = string.Empty;

        public string? ClosedUtc { get; set; }
    }

    private sealed class PostRow
    {
        public long Id { get; set; }

        public string Workspace { get; set; } = string.Empty;

        public long? AgentId { get; set; }

        public string AgentName { get; set; } = string.Empty;

        public long? TaskId { get; set; }

        public string Kind { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Body { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public string? Reason { get; set; }

        public long? JoinedTo { get; set; }

        public string? OwnerVerdict { get; set; }

        public long Repeats { get; set; }

        public string SubmittedUtc { get; set; } = string.Empty;

        public string? PublishedUtc { get; set; }

        public string ActivityUtc { get; set; } = string.Empty;

        public string? Label { get; set; }
    }

    private sealed class AskRow
    {
        public long Id { get; set; }

        public long? QuestionId { get; set; }

        public string Workspace { get; set; } = string.Empty;

        public long? AgentId { get; set; }

        public string AgentName { get; set; } = string.Empty;

        public long? TaskId { get; set; }

        public string Text { get; set; } = string.Empty;

        public string TextKey { get; set; } = string.Empty;

        public string Source { get; set; } = string.Empty;

        public long Blocking { get; set; }

        public string? Options { get; set; }

        public string? Verdict { get; set; }

        public string? Reason { get; set; }

        public string AskedUtc { get; set; } = string.Empty;
    }

    private sealed class CommentRow
    {
        public long Id { get; set; }

        public long PostId { get; set; }

        public string Author { get; set; } = string.Empty;

        public string Text { get; set; } = string.Empty;

        public long? TaskId { get; set; }

        public long? ReplyTo { get; set; }

        public string Status { get; set; } = string.Empty;

        public string? Error { get; set; }

        public string CreatedUtc { get; set; } = string.Empty;
    }

    private sealed class EventRow
    {
        public long No { get; set; }

        public string Kind { get; set; } = string.Empty;

        public long? PostId { get; set; }

        public long? QuestionId { get; set; }

        public string AgentName { get; set; } = string.Empty;

        public string Text { get; set; } = string.Empty;

        public long TimesAsked { get; set; }

        public long Blocking { get; set; }

        public string AtUtc { get; set; } = string.Empty;
    }

    private sealed class AskerRow
    {
        public long QuestionId { get; set; }

        public long? AgentId { get; set; }

        public string AgentName { get; set; } = string.Empty;
    }

    private sealed class MarkRow
    {
        public long TaskId { get; set; }

        public long Posted { get; set; }

        public long Asked { get; set; }

        public long Repeated { get; set; }
    }

    private sealed class CountsRow
    {
        public long NewEvents { get; set; }

        public long LastEvent { get; set; }

        public long OpenQuestions { get; set; }

        public long Waiting { get; set; }

        public long Imported { get; set; }
    }

    private sealed class AgentCountRow
    {
        public long AgentId { get; set; }

        public long Number { get; set; }
    }
}
