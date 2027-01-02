using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentsMigrationTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigrationCreatesTheAgentTables()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        foreach (var table in new[]
        {
            "agents", "agent_tasks", "agent_task_steps", "agent_jobs", "agent_trail", "agent_trail_place", "agent_requests", "agent_request_items", "agent_versions", "agent_temporary_usage",
            "agent_task_attempts", "wall_posts", "wall_questions", "wall_asks", "wall_comments", "wall_events", "wall_place", "agent_costs",
        })
        {
            Assert.Equal(1, await db.ScalarLongAsync($"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}'", _ct));
        }
    }

    [Fact]
    public async Task RunningItAgainKeepsTheRows()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        await agents.CreateAsync(AgentSamples.Settings(), "test", DateTimeOffset.UnixEpoch, _ct);
        await db.UndoAgentCallsMigrationAsync(_ct);
        await db.ExecuteAsync("PRAGMA user_version = 30;", _ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Single(await agents.ListAsync(_ct));
    }

    [Fact]
    public async Task TheSchemaRefusesValuesOutsideItsChecks()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agent = (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", DateTimeOffset.UnixEpoch, _ct))!;

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.ExecuteAsync(
            $"INSERT INTO agent_tasks (agent_id, prompt, source, status, created_utc) VALUES ({agent.Id}, 'x', 'manual', 'paused', '2026-01-01T00:00:00.000Z')", _ct));
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.ExecuteAsync(
            $"UPDATE agents SET approval_mode = 'sometimes' WHERE id = {agent.Id}", _ct));
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.ExecuteAsync(
            "INSERT INTO agent_tasks (agent_id, prompt, source, status, created_utc) VALUES (999, 'x', 'manual', 'queued', '2026-01-01T00:00:00.000Z')", _ct));
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.ExecuteAsync(
            $"INSERT INTO agent_tasks (agent_id, prompt, source, status, created_utc, depth) VALUES ({agent.Id}, 'x', 'agent', 'queued', '2026-01-01T00:00:00.000Z', 9)", _ct));
    }

    [Fact]
    public async Task AJobHasExactlyOneScheduleAndAnIntervalOfFiveMinutesToAWeek()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agent = (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", DateTimeOffset.UnixEpoch, _ct))!;
        const string Columns = "INSERT INTO agent_jobs (agent_id, name, cron, every_minutes, time_zone, prompt, created_utc, updated_utc, changed_by) VALUES ";
        const string Rest = "'UTC', 'p', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z', 't')";

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.ExecuteAsync($"{Columns}({agent.Id}, 'j', NULL, NULL, {Rest}", _ct));
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.ExecuteAsync($"{Columns}({agent.Id}, 'j', '0 * * * *', 30, {Rest}", _ct));
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.ExecuteAsync($"{Columns}({agent.Id}, 'j', NULL, 4, {Rest}", _ct));
        await db.ExecuteAsync($"{Columns}({agent.Id}, 'j', NULL, 5, {Rest}", _ct);
        await db.ExecuteAsync($"{Columns}({agent.Id}, 'k', '0 * * * *', NULL, {Rest}", _ct);
        Assert.Equal(2, await db.CountAsync("agent_jobs", _ct));
    }

    [Fact]
    public async Task TheOldScheduleBecomesAJobAndIsClearedFromTheAgent()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var ran = (await agents.CreateAsync(AgentSamples.Settings(name: "ran"), "test", DateTimeOffset.UnixEpoch, _ct))!;
        var never = (await agents.CreateAsync(AgentSamples.Settings(name: "never"), "test", DateTimeOffset.UnixEpoch, _ct))!;
        await agents.CreateAsync(AgentSamples.Settings(name: "none"), "test", DateTimeOffset.UnixEpoch, _ct);
        await db.UndoAgentCallsMigrationAsync(_ct);
        await db.ExecuteAsync(
            $"UPDATE agents SET schedule_minutes = 45, schedule_prompt = 'Refresh.', schedule_workspace = 'Shop', last_scheduled_utc = '2026-12-12T08:00:00.000Z' WHERE id = {ran.Id}; " +
            $"UPDATE agents SET schedule_minutes = 30, schedule_prompt = 'Check.' WHERE id = {never.Id};",
            _ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        var jobs = await new AgentJobStore(db.Connections, db.Writes).ListAsync(null, _ct);
        Assert.Equal(2, jobs.Count);
        var fromRan = Assert.Single(jobs, job => job.AgentId == ran.Id);
        Assert.Equal(new AgentJobSettings("schedule", null, 45, "UTC", "Refresh.", "Shop", true), fromRan.Settings);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 8, 45, 0, TimeSpan.Zero), fromRan.NextRunUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero), fromRan.LastRunUtc);
        var fromNever = Assert.Single(jobs, job => job.AgentId == never.Id);
        Assert.Null(fromNever.LastRunUtc);
        Assert.True(fromNever.NextRunUtc <= DateTimeOffset.UtcNow);
        Assert.Equal(0, await db.ScalarLongAsync("SELECT COUNT(*) FROM agents WHERE schedule_minutes IS NOT NULL OR schedule_prompt IS NOT NULL", _ct));

        // Run again: the jobs are not copied twice.
        await db.UndoAgentCallsMigrationAsync(_ct);
        await db.CreateMigrator().MigrateAsync(_ct);
        Assert.Equal(2, await db.CountAsync("agent_jobs", _ct));
    }

    [Fact]
    public async Task TheOutputLimitGoesAndEveryOtherSettingStays()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var saved = (await agents.CreateAsync(AgentSamples.Settings(limits: new AgentLimits(12, 600, 50_000)), "test", DateTimeOffset.UnixEpoch, _ct))!;
        await db.UndoAnswersUncutMigrationAsync(_ct);
        Assert.Equal(1, await db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_table_info('agents') WHERE name = 'max_output_tokens'", _ct));

        await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(0, await db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_table_info('agents') WHERE name = 'max_output_tokens'", _ct));
        Assert.Equal(saved.Settings.Limits, (await agents.GetAsync(saved.Id, _ct))!.Settings.Limits);
    }

    [Fact]
    public async Task TheTrailTakesUpEveryRunThatHadEndedInTheOrderTheyEnded()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agent = (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", DateTimeOffset.UnixEpoch, _ct))!;
        await db.UndoTrailMigrationAsync(_ct);
        const string Insert = "INSERT INTO agent_tasks (id, agent_id, prompt, source, status, created_utc, finished_utc) VALUES ";
        await db.ExecuteAsync(
            Insert + $"(1, {agent.Id}, 'a', 'manual', 'succeeded', '2026-12-01T00:00:00.000Z', '2026-12-01T03:00:00.000Z'), " +
            $"(2, {agent.Id}, 'b', 'manual', 'failed', '2026-12-01T00:00:00.000Z', '2026-12-01T01:00:00.000Z'), " +
            $"(3, {agent.Id}, 'c', 'manual', 'running', '2026-12-01T00:00:00.000Z', NULL)",
            _ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        var trail = new AgentTrailStore(db.Connections, db.Writes);
        Assert.Equal([2L, 1], (await trail.ListAsync(0, null, 10, _ct)).Select(run => run.Task.Id));
        // What was running then gets its number when it ends.
        await db.ExecuteAsync("UPDATE agent_tasks SET status = 'succeeded', finished_utc = '2026-12-01T02:00:00.000Z' WHERE id = 3", _ct);
        Assert.Equal([2L, 1, 3], (await trail.ListAsync(0, null, 10, _ct)).Select(run => run.Task.Id));
    }

    [Fact]
    public async Task PointsFromBeforeTheWallWaitToBeMergedAndAnAnswerUnderWayGoesOn()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agent = (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", DateTimeOffset.UnixEpoch, _ct))!;
        await db.UndoWallMigrationAsync(_ct);
        const string Tasks = "INSERT INTO agent_tasks (id, agent_id, prompt, source, status, created_utc) VALUES ";
        const string Points = "INSERT INTO agent_points (agent_id, workspace, task_id, text, text_key, status, answer, answer_task_id, created_utc, seen_utc) VALUES ";
        await db.ExecuteAsync(
            Tasks + $"(1, {agent.Id}, 'a', 'manual', 'succeeded', '2026-12-01T00:00:00.000Z'), (2, {agent.Id}, 'b', 'manual', 'running', '2026-12-01T00:00:00.000Z'); " +
            Points + $"({agent.Id}, 'Shop', 1, 'Pick a name.', 'k1', 'open', NULL, NULL, '2026-12-01T00:00:00.000Z', '2026-12-02T00:00:00.000Z'), " +
            $"({agent.Id}, 'Shop', 1, 'Say when.', 'k2', 'answered', 'Now.', 2, '2026-12-01T00:00:00.000Z', '2026-12-02T00:00:00.000Z'), " +
            $"({agent.Id}, 'Shop', 1, 'Lost its run.', 'k3', 'answered', 'Yes.', 99, '2026-12-01T00:00:00.000Z', '2026-12-03T00:00:00.000Z'), " +
            $"({agent.Id}, 'Shop', 1, 'Done with.', 'k4', 'settled', NULL, NULL, '2026-12-01T00:00:00.000Z', '2026-12-02T00:00:00.000Z')",
            _ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        var wall = new WallStore(db.Connections, db.Writes);
        var waiting = (await wall.WaitingAsync(10, _ct)).Asks;
        Assert.Equal(["Pick a name.", "Lost its run."], waiting.Select(ask => ask.Text));
        Assert.All(waiting, ask => Assert.Equal(WallAskSource.Import, ask.Source));
        var answered = Assert.Single(await wall.QuestionsAsync(new WallQuestionQuery([WallQuestionStatus.Answered]), DateTimeOffset.UtcNow, _ct));
        Assert.Equal(("Say when.", "Now.", 2L, 1), (answered.Text, answered.Answer, answered.AnswerTaskId, answered.TimesAsked));
        Assert.Equal(0, await db.ScalarLongAsync("SELECT COUNT(*) FROM sqlite_master WHERE name = 'agent_points'", _ct));

        await db.ExecuteAsync("UPDATE agent_tasks SET status = 'succeeded', finished_utc = '2026-12-04T00:00:00.000Z' WHERE id = 2", _ct);
        Assert.Equal(WallQuestionStatus.Resolved, (await wall.GetQuestionAsync(answered.Id, _ct))!.Status);
    }

    [Fact]
    public async Task AgentsAndReportsFromBeforeGoOnUnderTheGeneralRule()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var wall = new WallStore(db.Connections, db.Writes);
        var agent = (await agents.CreateAsync(AgentSamples.Settings(), "test", DateTimeOffset.UnixEpoch, _ct))!;
        var post = await wall.PostAsync(new NewWallPost("Shop", agent.Id, agent.Name, null, WallPostKind.Found, "The export is broken", ""), DateTimeOffset.UnixEpoch, _ct);
        await db.UndoAgentNewsMigrationAsync(_ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(string.Empty, (await agents.GetAsync(agent.Id, _ct))!.Settings.News);
        Assert.Equal(("The export is broken", (WallPostLabel?)null), ((await wall.GetPostAsync(post, _ct))!.Title, (await wall.GetPostAsync(post, _ct))!.Label));
    }

    [Fact]
    public async Task WhatRanBeforeCostsWereKeptWaitsForItsPriceOnce()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agent = (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", DateTimeOffset.UnixEpoch, _ct))!;
        var tasks = new AgentTaskStore(db.Connections, db.Writes);
        var costs = new AgentCostStore(db.Connections, db.Writes);
        var (first, second) = (new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        await tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Go.", null, AgentTaskSources.Manual), first, _ct);
        var task = (await tasks.ClaimNextAsync([], first, _ct))!;
        await tasks.UpdateProgressAsync(task.Id, new AgentUsage(7, 3, 0, 0), 1, 0, _ct);
        await tasks.RequeueAsync(task.Id, _ct);
        await tasks.ClaimNextAsync([], second, _ct);
        await tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "Done.", null, new AgentUsage(100, 20, 300, 5), 3, 4, "fake-model"), second, _ct);
        // One that never used a model costs nothing and is not in the list.
        await tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Later.", null, AgentTaskSources.Manual), second, _ct);
        await db.UndoAgentCostsMigrationAsync(_ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        var kept = await costs.ListAsync(DateTimeOffset.UnixEpoch, null, null, _ct);
        Assert.Equal([(first, new AgentUsage(7, 3, 0, 0)), (second, new AgentUsage(100, 20, 300, 5))], kept.Select(cost => (cost.StartedUtc, cost.Usage)));
        Assert.All(kept, cost => Assert.Equal(("fake", "fake-model", AgentCostState.None, AgentCostResult.Useful, 0L), (cost.Provider, cost.Model, cost.State, cost.Result, cost.Cost.Total)));

        // Run again: nothing is counted twice.
        await db.ExecuteAsync("PRAGMA user_version = 50;", _ct);
        await db.CreateMigrator().MigrateAsync(_ct);
        Assert.Equal(kept, await costs.ListAsync(DateTimeOffset.UnixEpoch, null, null, _ct));
    }

    [Fact]
    public async Task ARunThatLostItsStartCountsFromWhenItWasAskedFor()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agent = (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", DateTimeOffset.UnixEpoch, _ct))!;
        await db.UndoAgentCostsMigrationAsync(_ct);
        // Before migration 047 an interrupted run kept its tokens and lost its start; this one was cancelled while it waited to go on.
        await db.ExecuteAsync(
            $"INSERT INTO agent_tasks (id, agent_id, prompt, source, status, created_utc, finished_utc, input_tokens, output_tokens) VALUES (1, {agent.Id}, 'a', 'schedule', 'cancelled', '2026-12-01T08:00:00.000Z', '2026-12-01T09:00:00.000Z', 30, 9)", _ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        var cost = Assert.Single(await new AgentCostStore(db.Connections, db.Writes).ListByTaskAsync(1, _ct));
        Assert.Equal((new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero), new AgentUsage(30, 9, 0, 0), AgentCostResult.Failed), (cost.StartedUtc, cost.Usage, cost.Result));
    }
}
