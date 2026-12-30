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
            "agents", "agent_tasks", "agent_task_steps", "agent_jobs", "agent_trail", "agent_points", "agent_trail_place", "agent_requests", "agent_request_items", "agent_versions", "agent_temporary_usage",
            "agent_task_attempts",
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
}
