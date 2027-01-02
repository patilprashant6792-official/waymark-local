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

    /// <summary>Takes the schema back to before migration 038 (what a transcript line asked for and its audit row), so a test can run it again. Migration 039 is undone first.</summary>
    public async Task UndoStepCallsMigrationAsync(CancellationToken ct)
    {
        await UndoConnectorsMigrationAsync(ct);
        await ExecuteAsync("ALTER TABLE agent_task_steps DROP COLUMN intent; ALTER TABLE agent_task_steps DROP COLUMN call_id; PRAGMA user_version = 37;", ct);
    }

    /// <summary>Takes the schema back to before migration 039 (connectors), so a test can run it again. Migration 040 is undone first.</summary>
    public async Task UndoConnectorsMigrationAsync(CancellationToken ct)
    {
        await UndoConnectorAgentsMigrationAsync(ct);
        await ExecuteAsync(
            "DROP INDEX IF EXISTS ux_agents_connector; ALTER TABLE agents DROP COLUMN connector_id; DROP TABLE IF EXISTS connector_tools; " +
            "DROP TABLE IF EXISTS connector_secrets; DROP TABLE IF EXISTS connectors; PRAGMA user_version = 38;",
            ct);
    }

    /// <summary>
    /// Takes the schema back to before migration 040 (several agents for one connector), with the main agents' access and choices where they were, so a
    /// test can run it as an existing database would. Migration 041 is undone first.
    /// </summary>
    public async Task UndoConnectorAgentsMigrationAsync(CancellationToken ct)
    {
        await UndoConnectorWindowMigrationAsync(ct);
        await ExecuteAsync(
            "ALTER TABLE connectors ADD COLUMN access TEXT NOT NULL DEFAULT 'look' CHECK (access IN ('look', 'change')); " +
            "UPDATE connectors SET access = COALESCE((SELECT a.connector_access FROM agents a WHERE a.connector_id = connectors.id AND a.connector_main = 1), 'look'); " +
            "ALTER TABLE connector_tools ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0, 1)); " +
            "ALTER TABLE connector_tools ADD COLUMN asks_first INTEGER NOT NULL DEFAULT 1 CHECK (asks_first IN (0, 1)); " +
            "ALTER TABLE connector_tools ADD COLUMN review TEXT NOT NULL DEFAULT 'none' CHECK (review IN ('none', 'new', 'changed')); " +
            "UPDATE connector_tools SET (enabled, asks_first, review) = (SELECT c.enabled, c.asks_first, c.review FROM connector_agent_tools c JOIN agents a ON a.id = c.agent_id " +
            "WHERE a.connector_id = connector_tools.connector_id AND a.connector_main = 1 AND c.remote_name = connector_tools.remote_name); " +
            "DROP TABLE connector_agent_tools; DROP INDEX ux_agents_connector_main; DROP INDEX ix_agents_connector; " +
            "ALTER TABLE agents DROP COLUMN connector_access; ALTER TABLE agents DROP COLUMN connector_main; " +
            "CREATE UNIQUE INDEX ux_agents_connector ON agents (connector_id) WHERE connector_id IS NOT NULL; PRAGMA user_version = 39;",
            ct);
    }

    /// <summary>Takes the schema back to before migration 041 (whether an app's window is shown), so a test can run it again. Migration 042 is undone first.</summary>
    public async Task UndoConnectorWindowMigrationAsync(CancellationToken ct)
    {
        await UndoAuditAgentTaskMigrationAsync(ct);
        await ExecuteAsync("ALTER TABLE connectors DROP COLUMN show_window; PRAGMA user_version = 40;", ct);
    }

    /// <summary>
    /// Takes the schema back to before migration 042 (the agent's task a call was about), so a test can run it again. The index of migration 043 goes
    /// first, and migration 044 is undone before both.
    /// </summary>
    public async Task UndoAuditAgentTaskMigrationAsync(CancellationToken ct)
    {
        await UndoAnswersUncutMigrationAsync(ct);
        await ExecuteAsync("DROP INDEX IF EXISTS ix_audit_agent_task; ALTER TABLE audit_entries DROP COLUMN agent_task_id; PRAGMA user_version = 41;", ct);
    }

    /// <summary>Takes the schema back to before migration 044 (agents without an output limit), so a test can run it again as an existing database would. Migration 045 is undone first.</summary>
    public async Task UndoAnswersUncutMigrationAsync(CancellationToken ct)
    {
        await UndoTrailMigrationAsync(ct);
        await ExecuteAsync("ALTER TABLE agents ADD COLUMN max_output_tokens INTEGER NOT NULL DEFAULT 4096; PRAGMA user_version = 43;", ct);
    }

    /// <summary>Takes the schema back to before migration 045 (the trail of agent work), so a test can run it as an existing database would. The trigger goes first: it writes to the tables. Migration 046 is undone before it.</summary>
    public async Task UndoTrailMigrationAsync(CancellationToken ct)
    {
        await UndoCreatedAgentsMigrationAsync(ct);
        await ExecuteAsync("DROP TRIGGER IF EXISTS trg_agent_tasks_ended; DROP TABLE IF EXISTS agent_trail; DROP TABLE IF EXISTS agent_points; DROP TABLE IF EXISTS agent_trail_place; PRAGMA user_version = 44;", ct);
    }

    /// <summary>
    /// Takes the schema back to before migration 046 (agents that are created through the agents tool), so a test can run it as an existing database
    /// would. The triggers go first: they name the columns. Migration 047 is undone before it.
    /// </summary>
    public async Task UndoCreatedAgentsMigrationAsync(CancellationToken ct)
    {
        await UndoAgentIdentityMigrationAsync(ct);
        await ExecuteAsync(
            "DROP TRIGGER IF EXISTS trg_agents_floor; DROP TRIGGER IF EXISTS trg_agent_tasks_floor; DROP TRIGGER IF EXISTS trg_agents_temporary_usage; DROP TRIGGER IF EXISTS trg_agents_deleted; " +
            "DROP TABLE IF EXISTS agent_id_floors; DROP TABLE IF EXISTS agent_temporary_usage; DROP TABLE IF EXISTS agent_request_items; DROP TABLE IF EXISTS agent_requests; DROP TABLE IF EXISTS agent_versions; " +
            "DROP INDEX IF EXISTS ix_agents_temporary; ALTER TABLE agents DROP COLUMN made_by; ALTER TABLE agents DROP COLUMN made_by_agent_id; " +
            "ALTER TABLE agents DROP COLUMN idle_minutes; ALTER TABLE agents DROP COLUMN may_create; PRAGMA user_version = 45;",
            ct);
    }

    /// <summary>
    /// Takes the schema back to before migration 047 (whose work it is by the agent's number, spending of interrupted runs), so a test can run it as an
    /// existing database would. Migration 048 is undone before it.
    /// </summary>
    public async Task UndoAgentIdentityMigrationAsync(CancellationToken ct)
    {
        await UndoWallMigrationAsync(ct);
        await ExecuteAsync(
            "DROP TRIGGER IF EXISTS trg_agents_temporary_usage; DROP VIEW IF EXISTS agent_spending; DROP TABLE IF EXISTS agent_task_attempts; " +
            "ALTER TABLE agent_temporary_usage DROP COLUMN other_tokens; ALTER TABLE agent_tasks DROP COLUMN requested_by_agent_id; " +
            "ALTER TABLE agent_threads DROP COLUMN opened_by_agent_id; PRAGMA user_version = 46;",
            ct);
    }

    /// <summary>
    /// Takes the schema back to before migration 049 (what is news from an agent, and what it calls its update), so a test can run it again as an existing
    /// database would. Migration 050 is undone before it.
    /// </summary>
    public async Task UndoAgentNewsMigrationAsync(CancellationToken ct)
    {
        await UndoNoteKindTodoMigrationAsync(ct);
        await ExecuteAsync("ALTER TABLE agents DROP COLUMN news; ALTER TABLE wall_posts DROP COLUMN label; PRAGMA user_version = 48;", ct);
    }

    /// <summary>
    /// Takes the schema back to before migration 050 (the note kind 'todo'): the notes table as migrations 022, 024 and 025 left it, with every row kept
    /// under its id, so a test can run the migration again as an existing database would. The older CHECK knows no 'todo', so such a note goes back as a
    /// plain note. The trigger on feature_maps names the table and goes first. Migration 051 is undone before it.
    /// </summary>
    public async Task UndoNoteKindTodoMigrationAsync(CancellationToken ct)
    {
        await UndoAgentCostsMigrationAsync(ct);
        await ExecuteAsync(
            """
            DROP TRIGGER IF EXISTS trg_feature_maps_detach_notes;
            CREATE TABLE notes_old (
                id INTEGER PRIMARY KEY, workspace_id INTEGER NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
                map_id INTEGER NULL REFERENCES feature_maps (id) ON DELETE SET NULL, step_spec TEXT NULL COLLATE NOCASE, about TEXT NULL COLLATE NOCASE,
                detached_from TEXT NULL, kind TEXT NOT NULL DEFAULT 'note' CHECK (kind IN ('note', 'why', 'gotcha', 'convention', 'decision', 'howto')),
                body TEXT NOT NULL CHECK (length(body) BETWEEN 1 AND 1200), content_hash TEXT NOT NULL,
                author_kind TEXT NOT NULL CHECK (author_kind IN ('human', 'claude-client', 'internal-model')), author_id TEXT NOT NULL, code_hash TEXT NULL,
                flow_version INTEGER NULL, confirmed_utc TEXT NULL, replaces_id INTEGER NULL REFERENCES notes_old (id) ON DELETE SET NULL,
                superseded_utc TEXT NULL, retired_utc TEXT NULL, retired_by TEXT NULL, pinned INTEGER NOT NULL DEFAULT 0 CHECK (pinned IN (0, 1)),
                created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, last_used_utc TEXT NULL, title TEXT NOT NULL DEFAULT '' CHECK (length(title) <= 80),
                CHECK (step_spec IS NULL OR map_id IS NOT NULL OR detached_from IS NOT NULL), CHECK (about IS NULL OR map_id IS NULL)
            ) STRICT;
            INSERT INTO notes_old (
                id, workspace_id, map_id, step_spec, about, detached_from, kind, body, content_hash, author_kind, author_id, code_hash, flow_version,
                confirmed_utc, replaces_id, superseded_utc, retired_utc, retired_by, pinned, created_utc, updated_utc, last_used_utc, title)
            SELECT
                id, workspace_id, map_id, step_spec, about, detached_from, CASE kind WHEN 'todo' THEN 'note' ELSE kind END, body, content_hash, author_kind,
                author_id, code_hash, flow_version, confirmed_utc, replaces_id, superseded_utc, retired_utc, retired_by, pinned, created_utc, updated_utc,
                last_used_utc, title
            FROM notes ORDER BY id;
            DROP TABLE notes;
            ALTER TABLE notes_old RENAME TO notes;
            CREATE INDEX ix_notes_anchor ON notes (workspace_id, map_id, step_spec) WHERE retired_utc IS NULL AND superseded_utc IS NULL;
            CREATE INDEX ix_notes_pinned ON notes (workspace_id) WHERE pinned = 1 AND retired_utc IS NULL AND superseded_utc IS NULL;
            CREATE INDEX ix_notes_about ON notes (about) WHERE about IS NOT NULL;
            CREATE INDEX ix_notes_replaces ON notes (replaces_id) WHERE replaces_id IS NOT NULL;
            CREATE INDEX ix_notes_map ON notes (map_id) WHERE map_id IS NOT NULL;
            CREATE TRIGGER trg_feature_maps_detach_notes BEFORE DELETE ON feature_maps BEGIN UPDATE notes SET detached_from = OLD.name WHERE map_id = OLD.id; END;
            CREATE TRIGGER trg_notes_fts_delete AFTER DELETE ON notes BEGIN DELETE FROM note_fts WHERE rowid = OLD.id; END;
            PRAGMA user_version = 49;
            """,
            ct);
    }

    /// <summary>Takes the schema back to before migration 051 (what every run cost), so a test can run it again as an existing database would.</summary>
    public Task UndoAgentCostsMigrationAsync(CancellationToken ct) =>
        ExecuteAsync(
            "DROP TRIGGER IF EXISTS trg_agent_tasks_costs_ended; DROP TRIGGER IF EXISTS trg_agent_trail_costs_quiet; DROP TRIGGER IF EXISTS trg_agent_tasks_costs_gone; " +
            "DROP TABLE IF EXISTS agent_costs; PRAGMA user_version = 50;",
            ct);

    /// <summary>
    /// Takes the schema back to before migration 048 (the wall), with the empty points table and the trigger of migration 045 where they were, so a
    /// test can run it as an existing database would. The triggers go first: they name the tables. Migration 049 is undone before it.
    /// </summary>
    public async Task UndoWallMigrationAsync(CancellationToken ct)
    {
        await UndoAgentNewsMigrationAsync(ct);
        await ExecuteAsync(
            """
            DROP TRIGGER IF EXISTS trg_agent_tasks_ended; DROP TRIGGER IF EXISTS trg_agent_tasks_gone; DROP TRIGGER IF EXISTS trg_agents_wall;
            DROP TABLE IF EXISTS wall_place; DROP TABLE IF EXISTS wall_events; DROP TABLE IF EXISTS wall_comments; DROP TABLE IF EXISTS wall_asks;
            DROP TABLE IF EXISTS wall_questions; DROP TABLE IF EXISTS wall_posts;
            CREATE TABLE agent_points (
                id INTEGER PRIMARY KEY AUTOINCREMENT, agent_id INTEGER NOT NULL REFERENCES agents (id) ON DELETE CASCADE, workspace TEXT NOT NULL DEFAULT '',
                task_id INTEGER REFERENCES agent_tasks (id) ON DELETE SET NULL, text TEXT NOT NULL CHECK (length(text) BETWEEN 1 AND 1000), text_key TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'answered', 'settled')), answer TEXT, answer_task_id INTEGER,
                created_utc TEXT NOT NULL, seen_utc TEXT NOT NULL, settled_utc TEXT
            ) STRICT;
            CREATE UNIQUE INDEX ux_agent_points_text ON agent_points (agent_id, workspace, text_key);
            CREATE TRIGGER trg_agent_tasks_ended
            AFTER UPDATE OF status ON agent_tasks
            WHEN NEW.status IN ('succeeded', 'failed', 'cancelled') AND OLD.status IN ('queued', 'running')
            BEGIN
                INSERT INTO agent_trail (task_id) VALUES (NEW.id);
                UPDATE agent_points
                SET status = CASE WHEN NEW.status = 'succeeded' THEN 'settled' ELSE 'open' END, settled_utc = CASE WHEN NEW.status = 'succeeded' THEN NEW.finished_utc END
                WHERE answer_task_id = NEW.id AND status = 'answered';
            END;
            PRAGMA user_version = 47;
            """,
            ct);
    }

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
