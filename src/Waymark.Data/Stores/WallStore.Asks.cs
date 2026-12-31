using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Data.Sqlite;

namespace Waymark.Data.Stores;

/// <summary>
/// What agents ask and what becomes of it. The same words are the same question without anyone judging it; other words wait for a verdict. Every ask is kept
/// with the question it belongs to, so its earlier wordings are known too, and the count is always the number of runs that asked.
/// </summary>
public sealed partial class WallStore
{
    private const string AsksAgain = "It asks again.";

    // Nobody judged any of its asks: it was shown as it was asked, and only the same words were counted since.
    private const string IsUnsorted =
        "q.status = 'open' AND q.answer IS NULL AND q.snooze_until_utc IS NULL AND EXISTS (SELECT 1 FROM wall_asks k WHERE k.question_id = q.id AND k.verdict = 'fallback') " +
        "AND NOT EXISTS (SELECT 1 FROM wall_asks k WHERE k.question_id = q.id AND k.verdict NOT IN ('fallback', 'exact'))";

    public Task<WallAskOutcome> AskAsync(NewWallAsk ask, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ask);
        return writes.ExecuteAsync<WallAskOutcome>((connection, tx, k) => AskAsync(connection, tx, ask, now, k), ct);
    }

    /// <summary>The same inside a write that does more: a finished run's answer can ask too.</summary>
    internal static async Task<WallAskOutcome> AskAsync(SqliteConnection connection, SqliteTransaction tx, NewWallAsk ask, DateTimeOffset now, CancellationToken ct)
    {
        var workspace = ask.Workspace ?? string.Empty;
        var key = AgentReportRules.KeyOf(ask.Text);
        var since = Timestamp.Format(now - WallRules.AnswerHolds);
        if (ask is { Replaces: { } replaced, TaskId: not null })
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM wall_asks WHERE id = @replaced AND task_id = @TaskId AND verdict IS NULL", new { replaced, ask.TaskId }, tx, cancellationToken: ct));
        }

        QuestionRow? found;
        if (ask.SameAs is { } named)
        {
            found = await connection.QuerySingleOrDefaultAsync<QuestionRow>(new CommandDefinition(
                SelectQuestion + "WHERE q.id = @named AND q.workspace = @workspace", new { named, workspace }, tx, cancellationToken: ct));
            if (found is null)
            {
                return new WallAskOutcome(WallAskResult.NoSuchQuestion);
            }
        }
        else
        {
            found = await connection.QueryFirstOrDefaultAsync<QuestionRow>(new CommandDefinition(
                SelectQuestion +
                "WHERE q.workspace = @workspace AND (q.text_key = @key OR q.id IN (SELECT k.question_id FROM wall_asks k WHERE k.workspace = @workspace AND k.text_key = @key AND k.verdict <> 'restated')) " +
                $"AND (q.status IN {Live} OR q.closed_utc >= @since) ORDER BY q.status IN {Live} DESC, q.closed_utc DESC, q.id DESC LIMIT 1",
                new { workspace, key, since },
                tx,
                cancellationToken: ct));
            if (found is null && await RestatesAsync(connection, tx, ask, workspace, key, now, ct) is { } restated)
            {
                return restated;
            }
        }

        if (found is not null)
        {
            return await KnownAsync(connection, tx, ask, found, key, since, now, ct);
        }

        var dropped = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM wall_asks WHERE workspace = @workspace AND text_key = @key AND verdict = 'notquestion' AND decided_utc >= @since",
            new { workspace, key, since },
            tx,
            cancellationToken: ct));
        if (dropped > 0)
        {
            return new WallAskOutcome(WallAskResult.NotQuestion);
        }

        var waiting = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT id FROM wall_asks WHERE task_id = @TaskId AND workspace = @workspace AND text_key = @key AND verdict IS NULL LIMIT 1",
            new { ask.TaskId, workspace, key },
            tx,
            cancellationToken: ct));
        return new WallAskOutcome(WallAskResult.Filed, AskId: waiting ?? await InsertAskAsync(connection, tx, ask, workspace, key, now, ct));
    }

    public async Task<(int Asks, int Posts)> CountOfRunAsync(long taskId, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var asks = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*) FROM wall_asks WHERE task_id = @taskId", new { taskId }, cancellationToken: ct));
        var posts = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COUNT(*) FROM wall_posts WHERE task_id = @taskId", new { taskId }, cancellationToken: ct));
        return ((int)asks, (int)posts);
    }

    public async Task<WallBrief> BriefAsync(string? workspace, int open, int answered, DateTimeOffset answeredSince, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var place = workspace ?? string.Empty;
        // Put off is still open: agents need not ask it again.
        var waiting = await connection.QueryAsync<QuestionRow>(new CommandDefinition(
            SelectQuestion + "WHERE q.workspace = @place AND q.status = 'open' ORDER BY q.last_asked_utc DESC, q.id DESC LIMIT @open", new { place, open }, cancellationToken: ct));
        var told = await connection.QueryAsync<QuestionRow>(new CommandDefinition(
            SelectQuestion + "WHERE q.workspace = @place AND q.status IN ('answered', 'resolved') AND q.answer IS NOT NULL AND q.answered_utc >= @since ORDER BY q.answered_utc DESC, q.id DESC LIMIT @answered",
            new { place, since = Timestamp.Format(answeredSince), answered },
            cancellationToken: ct));
        var muted = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM wall_questions WHERE workspace = @place AND status = 'muted'", new { place }, cancellationToken: ct));
        return new WallBrief([.. waiting.Select(ToQuestion)], [.. told.Select(ToQuestion)], (int)muted);
    }

    public async Task<WallReview> WaitingAsync(int limit, CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        var take = Math.Clamp(limit, 1, MaxAtOnce);
        // What an agent asked today goes ahead of what is left from before the wall.
        var asks = await connection.QueryAsync<AskRow>(new CommandDefinition(
            SelectAsk + "WHERE k.verdict IS NULL ORDER BY k.source = 'import', k.asked_utc, k.id LIMIT @take", new { take }, cancellationToken: ct));
        var posts = await connection.QueryAsync<PostRow>(new CommandDefinition(
            SelectPost + $"WHERE {PostIsReady} ORDER BY p.submitted_utc, p.id LIMIT @take", new { take }, cancellationToken: ct));
        return new WallReview([.. asks.Select(ToAsk)], [.. posts.Select(ToPost)]);
    }

    public async Task<int> CountWaitingAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return (int)await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT (SELECT COUNT(*) FROM wall_asks WHERE verdict IS NULL) + (SELECT COUNT(*) FROM wall_posts p WHERE {PostIsReady})", cancellationToken: ct));
    }

    public Task<string?> DecideAskAsync(long askId, WallAskVerdict verdict, IReadOnlyList<long> targets, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return writes.ExecuteAsync<string?>((connection, tx, k) => DecideAskAsync(connection, tx, askId, verdict, targets, reason, now, k), ct);
    }

    public Task<int> FallBackAsync(DateTimeOffset waitingSince, bool imported, DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
        {
            var since = Timestamp.Format(waitingSince);
            var asks = (await connection.QueryAsync<long>(new CommandDefinition(
                "SELECT id FROM wall_asks WHERE verdict IS NULL AND CASE WHEN source = 'import' THEN @imported ELSE asked_utc <= @since END ORDER BY asked_utc, id",
                new { imported, since },
                tx,
                cancellationToken: k))).ToList();
            var changed = 0;
            foreach (var ask in asks)
            {
                // One that was decided with an earlier one of the same words is no longer there to decide.
                changed += await DecideAskAsync(connection, tx, ask, WallAskVerdict.Fallback, [], null, now, k) is null ? 1 : 0;
            }

            return changed + await connection.ExecuteAsync(new CommandDefinition(
                $"UPDATE wall_posts AS p SET status = 'unreviewed', reason = 'It was not reviewed in time.' WHERE {PostIsReady} " +
                "AND COALESCE((SELECT t.finished_utc FROM agent_tasks t WHERE t.id = p.task_id), p.submitted_utc) <= @since",
                new { since },
                tx,
                cancellationToken: k));
        }, ct);

    public async Task<int> CountUnsortedAsync(CancellationToken ct)
    {
        await using var connection = await connections.OpenAsync(ct);
        return (int)await connection.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM wall_questions q WHERE {IsUnsorted}", cancellationToken: ct));
    }

    public Task<int> SortAgainAsync(CancellationToken ct) =>
        writes.ExecuteAsync<int>(async (connection, tx, k) =>
        {
            var ids = (await connection.QueryAsync<long>(new CommandDefinition($"SELECT q.id FROM wall_questions q WHERE {IsUnsorted} ORDER BY q.id LIMIT {MaxAtOnce}", transaction: tx, cancellationToken: k))).ToArray();
            if (ids.Length == 0)
            {
                return 0;
            }

            // The asks first: a question takes its asks with it. As 'import' they are not shown again just because they are old.
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE wall_asks SET question_id = NULL, verdict = NULL, reason = NULL, decided_utc = NULL, source = 'import' WHERE question_id IN @ids", new { ids }, tx, cancellationToken: k));
            return await connection.ExecuteAsync(new CommandDefinition("DELETE FROM wall_questions WHERE id IN @ids", new { ids }, tx, cancellationToken: k));
        }, ct);
    public Task<long?> SplitAsync(long askId, DateTimeOffset now, CancellationToken ct) =>
        writes.ExecuteAsync<long?>(async (connection, tx, k) =>
        {
            var ask = await connection.QuerySingleOrDefaultAsync<AskRow>(new CommandDefinition(SelectAsk + "WHERE k.id = @askId AND k.question_id IS NOT NULL", new { askId }, tx, cancellationToken: k));
            if (ask is null)
            {
                return null;
            }

            var from = await connection.QuerySingleAsync<QuestionRow>(new CommandDefinition(SelectQuestion + "WHERE q.id = @id", new { id = ask.QuestionId }, tx, cancellationToken: k));
            if (from.TextKey == ask.TextKey || await LiveTwinAsync(connection, tx, ask.Workspace, ask.TextKey, k) is not null)
            {
                return null;
            }

            // The same words go with it, or the next run that says them would be counted where they no longer belong.
            var id = await CreateQuestionAsync(connection, tx, ask, k);
            var moved = await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE wall_asks SET question_id = @id, verdict = CASE WHEN id = @askId THEN 'new' ELSE 'exact' END, decided_utc = @at WHERE question_id = @from AND text_key = @TextKey",
                new { id, askId, at = Timestamp.Format(now), from = from.Id, ask.TextKey },
                tx,
                cancellationToken: k));
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE wall_questions SET times_asked = MAX(times_asked - @moved, 0) WHERE id = @from; " +
                "UPDATE wall_questions SET times_asked = @moved, last_asked_utc = (SELECT MAX(asked_utc) FROM wall_asks WHERE question_id = @id) WHERE id = @id",
                new { id, from = from.Id, moved },
                tx,
                cancellationToken: k));
            return id;
        }, ct);

    /// <summary>The words are those of a question the workspace knows, or the agent named it.</summary>
    private static async Task<WallAskOutcome> KnownAsync(
        SqliteConnection connection, SqliteTransaction tx, NewWallAsk ask, QuestionRow found, string key, string since, DateTimeOffset now, CancellationToken ct)
    {
        var verdict = ask.SameAs is null ? WallAskVerdict.Exact : WallAskVerdict.Named;
        var status = EnumText.FromDb<WallQuestionStatus>(found.Status);
        var acting = found.AnswerTaskId is { } acts && acts == ask.TaskId;
        async Task<WallAskOutcome> Told(WallAskResult result) =>
            new(result, ToQuestion(await connection.QuerySingleAsync<QuestionRow>(new CommandDefinition(SelectQuestion + "WHERE q.id = @Id", new { found.Id }, tx, cancellationToken: ct))));

        switch (status)
        {
            case WallQuestionStatus.Muted:
                await connection.ExecuteAsync(new CommandDefinition("UPDATE wall_questions SET hidden_asks = hidden_asks + 1 WHERE id = @Id", new { found.Id }, tx, cancellationToken: ct));
                return await Told(WallAskResult.Muted);

            case WallQuestionStatus.Answered:
                if (acting)
                {
                    // Only with a reason: the run that acts on the answer often says the question once more before it does.
                    if (ask.Why is not null)
                    {
                        await connection.ExecuteAsync(new CommandDefinition("UPDATE wall_questions SET reasked = 1 WHERE id = @Id", new { found.Id }, tx, cancellationToken: ct));
                    }

                    return await Told(WallAskResult.BeingAnswered);
                }

                break;

            // Its run ended and the question closed a moment ago in this same write, and then its answer asks it once more.
            case WallQuestionStatus.Resolved when !acting && ask.Why is null && string.CompareOrdinal(found.ClosedUtc, since) >= 0:
                return await Told(WallAskResult.Settled);

            case WallQuestionStatus.Dismissed when ask.Why is null && string.CompareOrdinal(found.ClosedUtc, since) >= 0:
                return await Told(WallAskResult.Dismissed);

            case WallQuestionStatus.Resolved or WallQuestionStatus.Dismissed:
                if (await LiveTwinAsync(connection, tx, found.Workspace, found.TextKey, ct) is { } twin)
                {
                    found = await connection.QuerySingleAsync<QuestionRow>(new CommandDefinition(SelectQuestion + "WHERE q.id = @twin", new { twin }, tx, cancellationToken: ct));
                    status = WallQuestionStatus.Open;
                    break;
                }

                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE wall_questions SET status = 'open', closed_utc = NULL, snooze_until_utc = NULL, reasked = 0, answer_failed = CASE WHEN answer IS NULL THEN NULL ELSE @why END WHERE id = @Id",
                    new { found.Id, why = ask.Why ?? AsksAgain },
                    tx,
                    cancellationToken: ct));
                await AttachAsync(connection, tx, await InsertAskAsync(connection, tx, ask, found.Workspace, key, now, ct), found.Id, verdict, ask.Why, false, now, ct);
                await EventAsync(connection, tx, WallEventKind.CameBack, null, found.Id, now, ct);
                return await Told(WallAskResult.Reopened);
        }

        await AttachAsync(connection, tx, await InsertAskAsync(connection, tx, ask, found.Workspace, key, now, ct), found.Id, verdict, null, status == WallQuestionStatus.Open, now, ct);
        return await Told(status == WallQuestionStatus.Answered ? WallAskResult.BeingAnswered : WallAskResult.Counted);
    }

    /// <summary>A line that was judged to repeat several questions, said again: each of them that is still open is asked again.</summary>
    private static async Task<WallAskOutcome?> RestatesAsync(SqliteConnection connection, SqliteTransaction tx, NewWallAsk ask, string workspace, string key, DateTimeOffset now, CancellationToken ct)
    {
        var targets = (await connection.QueryAsync<QuestionRow>(new CommandDefinition(
            SelectQuestion + "WHERE q.status = 'open' AND q.id IN (SELECT k.question_id FROM wall_asks k WHERE k.workspace = @workspace AND k.text_key = @key AND k.verdict = 'restated') ORDER BY q.id",
            new { workspace, key },
            tx,
            cancellationToken: ct))).ToList();
        foreach (var target in targets)
        {
            await AttachAsync(connection, tx, await InsertAskAsync(connection, tx, ask, workspace, key, now, ct), target.Id, WallAskVerdict.Restated, null, true, now, ct);
        }

        return targets.Count == 0 ? null : new WallAskOutcome(WallAskResult.Counted, ToQuestion(targets[0]));
    }

    private static async Task<string?> DecideAskAsync(
        SqliteConnection connection, SqliteTransaction tx, long askId, WallAskVerdict verdict, IReadOnlyList<long> targets, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        var ask = await connection.QuerySingleOrDefaultAsync<AskRow>(new CommandDefinition(SelectAsk + "WHERE k.id = @askId AND k.verdict IS NULL", new { askId }, tx, cancellationToken: ct));
        if (ask is null)
        {
            return $"Ask {askId} does not wait for a verdict.";
        }

        // The same words from other runs get the same verdict with it.
        var same = (await connection.QueryAsync<AskRow>(new CommandDefinition(
            SelectAsk + "WHERE k.workspace = @Workspace AND k.text_key = @TextKey AND k.verdict IS NULL AND k.id <> @Id ORDER BY k.asked_utc, k.id", ask, tx, cancellationToken: ct))).ToList();
        switch (verdict)
        {
            case WallAskVerdict.New or WallAskVerdict.Fallback:
                var known = await LiveTwinAsync(connection, tx, ask.Workspace, ask.TextKey, ct);
                var question = known ?? await CreateQuestionAsync(connection, tx, ask, ct);
                await AttachAsync(connection, tx, ask.Id, question, known is null ? verdict : WallAskVerdict.Exact, reason, false, now, ct);
                foreach (var other in same)
                {
                    await AttachAsync(connection, tx, other.Id, question, WallAskVerdict.Exact, null, false, now, ct);
                }

                if (known is null)
                {
                    await EventAsync(connection, tx, WallEventKind.Question, null, question, now, ct);
                }

                return null;

            case WallAskVerdict.Same or WallAskVerdict.Restated:
                var ids = targets.Distinct().Take(WallRules.MaxTargets).ToArray();
                var questions = (await connection.QueryAsync<QuestionRow>(new CommandDefinition(
                    SelectQuestion + "WHERE q.id IN @ids AND q.workspace = @Workspace", new { ids, ask.Workspace }, tx, cancellationToken: ct))).ToDictionary(row => row.Id);
                if (ids.Length == 0 || questions.Count != ids.Length || (verdict == WallAskVerdict.Same && ids.Length != 1))
                {
                    return verdict == WallAskVerdict.Same
                        ? $"Name the one question of the same workspace that ask {askId} is."
                        : $"Name the questions of the same workspace that ask {askId} repeats.";
                }

                foreach (var one in same.Prepend(ask))
                {
                    for (var i = 0; i < ids.Length; i++)
                    {
                        var id = i == 0 ? one.Id : await CopyAskAsync(connection, tx, one.Id, ct);
                        await AttachAsync(connection, tx, id, ids[i], verdict, reason, questions[ids[i]].Status == "open", now, ct);
                        if (questions[ids[i]].Status == "muted")
                        {
                            await connection.ExecuteAsync(new CommandDefinition("UPDATE wall_questions SET hidden_asks = hidden_asks + 1 WHERE id = @id", new { id = ids[i] }, tx, cancellationToken: ct));
                        }
                    }
                }

                return null;

            case WallAskVerdict.NotQuestion:
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE wall_asks SET verdict = 'notquestion', reason = @reason, decided_utc = @at WHERE id IN @ids",
                    new { ids = same.Prepend(ask).Select(one => one.Id).ToArray(), reason, at = Timestamp.Format(now) },
                    tx,
                    cancellationToken: ct));
                return null;

            default:
                throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "Not a verdict on an ask that waits.");
        }
    }

    private static Task<long?> LiveTwinAsync(SqliteConnection connection, SqliteTransaction tx, string workspace, string key, CancellationToken ct) =>
        connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            $"SELECT id FROM wall_questions WHERE workspace = @workspace AND text_key = @key AND status IN {Live}", new { workspace, key }, tx, cancellationToken: ct));

    private static Task<long> CreateQuestionAsync(SqliteConnection connection, SqliteTransaction tx, AskRow ask, CancellationToken ct) =>
        connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO wall_questions (workspace, text, text_key, blocking, options, created_utc, last_asked_utc) VALUES (@Workspace, @Text, @TextKey, @Blocking, @Options, @AskedUtc, @AskedUtc) RETURNING id",
            ask,
            tx,
            cancellationToken: ct));

    private static Task<long> InsertAskAsync(SqliteConnection connection, SqliteTransaction tx, NewWallAsk ask, string workspace, string key, DateTimeOffset now, CancellationToken ct) =>
        connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO wall_asks (workspace, agent_id, agent_name, task_id, text, text_key, source, blocking, options, asked_utc) " +
            "VALUES (@workspace, @AgentId, @AgentName, @TaskId, @text, @key, @source, @blocking, @options, @at) RETURNING id",
            new
            {
                workspace,
                ask.AgentId,
                ask.AgentName,
                ask.TaskId,
                text = ask.Text.Length > AgentReportRules.MaxPointChars ? ask.Text[..AgentReportRules.MaxPointChars] : ask.Text,
                key,
                source = EnumText.ToDb(ask.Source),
                blocking = ask.Blocking ? 1 : 0,
                options = ask.Options is { Count: > 0 } options ? JsonSerializer.Serialize(options) : null,
                at = Timestamp.Format(now),
            },
            tx,
            cancellationToken: ct));

    private static Task<long> CopyAskAsync(SqliteConnection connection, SqliteTransaction tx, long id, CancellationToken ct) =>
        connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO wall_asks (workspace, agent_id, agent_name, task_id, text, text_key, source, blocking, options, asked_utc) " +
            "SELECT workspace, agent_id, agent_name, task_id, text, text_key, source, blocking, options, asked_utc FROM wall_asks WHERE id = @id RETURNING id",
            new { id },
            tx,
            cancellationToken: ct));

    /// <summary>Gives an ask to its question. A run that asked it before is there already: the second row goes, and nothing is counted.</summary>
    /// <param name="tells">Tell the owner again when it was asked often, or now holds up work.</param>
    private static async Task AttachAsync(
        SqliteConnection connection, SqliteTransaction tx, long askId, long questionId, WallAskVerdict verdict, string? reason, bool tells, DateTimeOffset now, CancellationToken ct)
    {
        var values = new { askId, questionId, verdict = EnumText.ToDb(verdict), reason, at = Timestamp.Format(now) };
        var twice = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM wall_asks WHERE id = @askId AND task_id IS NOT NULL AND EXISTS (SELECT 1 FROM wall_asks o WHERE o.question_id = @questionId AND o.task_id = wall_asks.task_id AND o.id <> wall_asks.id)",
            values,
            tx,
            cancellationToken: ct));
        if (twice > 0)
        {
            return;
        }

        var held = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT blocking FROM wall_questions WHERE id = @questionId", values, tx, cancellationToken: ct)) != 0;
        await connection.ExecuteAsync(new CommandDefinition("UPDATE wall_asks SET question_id = @questionId, verdict = @verdict, reason = @reason, decided_utc = @at WHERE id = @askId", values, tx, cancellationToken: ct));
        var after = await connection.QuerySingleAsync<QuestionRow>(new CommandDefinition(
            "UPDATE wall_questions AS q SET times_asked = q.times_asked + 1, last_asked_utc = MAX(q.last_asked_utc, k.asked_utc), blocking = MAX(q.blocking, k.blocking), options = COALESCE(q.options, k.options), " +
            "post_id = COALESCE(q.post_id, (SELECT MIN(p.id) FROM wall_posts p WHERE p.task_id = k.task_id)) FROM wall_asks k WHERE k.id = @askId AND q.id = @questionId RETURNING times_asked, blocking",
            values,
            tx,
            cancellationToken: ct));
        if (tells && (WallRules.TellsAgain((int)after.TimesAsked) || (!held && after.Blocking != 0)))
        {
            await EventAsync(connection, tx, WallEventKind.Repeat, null, questionId, now, ct);
        }
    }
}
