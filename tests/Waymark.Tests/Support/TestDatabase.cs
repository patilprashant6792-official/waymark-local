using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Data.Sqlite;

namespace Waymark.Tests.Support;

/// <summary>A real SQLite file in a throw-away folder, migrated with the production migrator. Dispose it to release the file.</summary>
internal sealed class TestDatabase : IAsyncDisposable
{
    private readonly TempDirectory _directory = new();

    private TestDatabase()
    {
        Options = WaymarkDataOptions.ForDirectory(_directory.Root);
        Connections = new SqliteConnectionFactory(Options);
        Writes = new SqliteWriteQueue(Connections);
    }

    public WaymarkDataOptions Options { get; }

    public SqliteConnectionFactory Connections { get; }

    public SqliteWriteQueue Writes { get; }

    public static async Task<TestDatabase> CreateAsync(CancellationToken ct, bool migrate = true)
    {
        var database = new TestDatabase();
        if (!migrate)
        {
            return database;
        }

        try
        {
            await database.CreateMigrator().MigrateAsync(ct);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public Migrator CreateMigrator() => new(Connections, NullLogger<Migrator>.Instance);

    public async Task<object?> ScalarAsync(string sql, CancellationToken ct)
    {
        await using var connection = await Connections.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(ct);
    }

    public async Task<long> ScalarLongAsync(string sql, CancellationToken ct) =>
        Convert.ToInt64(await ScalarAsync(sql, ct), CultureInfo.InvariantCulture);

    public async Task<string?> ScalarTextAsync(string sql, CancellationToken ct) =>
        Convert.ToString(await ScalarAsync(sql, ct), CultureInfo.InvariantCulture);

    public Task<long> CountAsync(string table, CancellationToken ct) =>
        ScalarLongAsync("SELECT COUNT(*) FROM " + table, ct);

    public async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = await Connections.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Takes the schema back to before migration 029 (the call facts of audit rows), so a test can run that migration, or an earlier one, again as
    /// an existing database would. ALTER TABLE ADD COLUMN cannot run twice, so the later migrations that add columns are undone first.
    /// </summary>
    public async Task UndoCallFactsMigrationAsync(CancellationToken ct)
    {
        await UndoAgentCallsMigrationAsync(ct);
        await ExecuteAsync(
            "DROP INDEX ix_audit_category_ts; DROP INDEX ix_audit_redacted; DROP INDEX ix_audit_run; " +
            "ALTER TABLE audit_entries DROP COLUMN redacted_count; ALTER TABLE audit_entries DROP COLUMN redacted_kinds; " +
            "ALTER TABLE audit_entries DROP COLUMN source; ALTER TABLE audit_entries DROP COLUMN run_id; PRAGMA user_version = 28;",
            ct);
    }

    /// <summary>
    /// Takes the schema back to before migration 032 (agents' jobs, the agents they may call, who asked for a task), so a test can run it, or an
    /// earlier one, again. The jobs table stays: the migration creates it only when it is missing. Migration 033 is undone first.
    /// </summary>
    public async Task UndoAgentCallsMigrationAsync(CancellationToken ct)
    {
        await UndoBuiltInAgentsMigrationAsync(ct);
        await ExecuteAsync(
            "DROP INDEX IF EXISTS ix_agent_tasks_parent; DROP INDEX IF EXISTS ix_agent_tasks_requested; " +
            "ALTER TABLE agents DROP COLUMN delegates_json; ALTER TABLE agent_tasks DROP COLUMN parent_task_id; " +
            "ALTER TABLE agent_tasks DROP COLUMN requested_by; ALTER TABLE agent_tasks DROP COLUMN depth; " +
            "ALTER TABLE agent_tasks DROP COLUMN job_id; PRAGMA user_version = 31;",
            ct);
    }

    /// <summary>Takes the schema back to before migration 033 (built-in agents), so a test can run it again as an existing database would. Migration 034 is undone first.</summary>
    public async Task UndoBuiltInAgentsMigrationAsync(CancellationToken ct)
    {
        await UndoEndReasonMigrationAsync(ct);
        await ExecuteAsync(
            "DROP INDEX IF EXISTS ux_agents_builtin; ALTER TABLE agents DROP COLUMN builtin_id; ALTER TABLE agents DROP COLUMN builtin_version; " +
            "ALTER TABLE agents DROP COLUMN builtin_retired; ALTER TABLE agent_jobs DROP COLUMN builtin; PRAGMA user_version = 32;",
            ct);
    }

    /// <summary>Takes the schema back to before migration 034 (why a task ended), so a test can run it again as an existing database would. Migration 035 is undone first.</summary>
    public async Task UndoEndReasonMigrationAsync(CancellationToken ct)
    {
        await UndoWaymarkAgentsMigrationAsync(ct);
        await ExecuteAsync("ALTER TABLE agent_tasks DROP COLUMN end_reason; PRAGMA user_version = 33;", ct);
    }

    /// <summary>Takes the schema back to before migration 035 (a workspace's opt-in for Waymark's agents), so a test can run it again. Migration 037 is undone first.</summary>
    public async Task UndoWaymarkAgentsMigrationAsync(CancellationToken ct)
    {
        await UndoConversationsMigrationAsync(ct);
        await ExecuteAsync("ALTER TABLE workspaces DROP COLUMN waymark_agents; PRAGMA user_version = 34;", ct);
    }

    /// <summary>Takes the schema back to before migration 037 (conversations with agents), so a test can run it again. The threads table stays. Migration 038 is undone first.</summary>
    public async Task UndoConversationsMigrationAsync(CancellationToken ct)
    {
        await UndoStepCallsMigrationAsync(ct);
        await ExecuteAsync(
            "DROP INDEX IF EXISTS ux_agent_tasks_thread_open; DROP INDEX IF EXISTS ux_agent_tasks_thread_turn; " +
            "ALTER TABLE agent_tasks DROP COLUMN thread_turn; ALTER TABLE agent_tasks DROP COLUMN thread_id; " +
            "ALTER TABLE agents DROP COLUMN kind; PRAGMA user_version = 36;",
            ct);
    }

    /// <summary>Takes the schema back to before migration 038 (what a transcript line asked for and its audit row), so a test can run it again.</summary>
    public Task UndoStepCallsMigrationAsync(CancellationToken ct) =>
        ExecuteAsync("ALTER TABLE agent_task_steps DROP COLUMN intent; ALTER TABLE agent_task_steps DROP COLUMN call_id; PRAGMA user_version = 37;", ct);

    public async ValueTask DisposeAsync()
    {
        await Writes.DisposeAsync();
        _directory.Dispose();
    }
}

/// <summary>A clock the test moves by hand.</summary>
internal sealed class StepClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
