using Microsoft.Data.Sqlite;
using Waymark.Data.Sqlite;
using Waymark.Tests.Support;

namespace Waymark.Tests.Data;

public sealed class MigratorTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static int EmbeddedMigrationCount() =>
        typeof(Migrator).Assembly.GetManifestResourceNames()
            .Count(name => name.StartsWith("Waymark.Data.Migrations.", StringComparison.Ordinal)
                && name.EndsWith(".sql", StringComparison.Ordinal));

    [Fact]
    public async Task MigratesAnEmptyDatabaseToTheLatestVersion()
    {
        await using var db = await TestDatabase.CreateAsync(_ct, migrate: false);

        var version = await db.CreateMigrator().MigrateAsync(_ct);

        Assert.True(version > 0);
        Assert.Equal(EmbeddedMigrationCount(), version);
        Assert.Equal(version, await db.ScalarLongAsync("PRAGMA user_version;", _ct));
    }

    [Fact]
    public async Task RunningItTwiceChangesNothing()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.ExecuteAsync("INSERT INTO workspaces (name, path, enabled, added_utc) VALUES ('keep', 'C:/keep', 1, '2026-01-01T00:00:00.000Z')", _ct);

        var again = await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(EmbeddedMigrationCount(), again);
        Assert.Equal(1, await db.CountAsync("workspaces", _ct));
    }

    [Theory]
    [InlineData("workspaces")]
    [InlineData("settings")]
    [InlineData("settings_history")]
    [InlineData("oauth_clients")]
    [InlineData("approvals")]
    [InlineData("vault_secrets")]
    [InlineData("workspace_access_rules")]
    [InlineData("command_runs")]
    [InlineData("command_gates")]
    [InlineData("command_trust")]
    [InlineData("notes")]
    [InlineData("note_fts")]
    [InlineData("memory_embeddings")]
    public async Task CreatesTheTable(string table)
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        var found = await db.ScalarLongAsync(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '" + table + "'",
            _ct);

        Assert.Equal(1, found);
    }

    [Fact]
    public async Task SwitchesTheDatabaseToWriteAheadLogging()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        var mode = await db.ScalarTextAsync("PRAGMA journal_mode;", _ct);

        Assert.Equal("wal", mode, ignoreCase: true);
    }

    [Fact]
    public async Task RefusesADatabaseFromANewerBuild()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.ExecuteAsync("PRAGMA user_version = 9999;", _ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.CreateMigrator().MigrateAsync(_ct));

        Assert.Contains("9999", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TablesAreStrict()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(
            "INSERT INTO workspaces (name, path, enabled, added_utc) VALUES ('x', 'C:/x', 'not a number', '2026-01-01T00:00:00.000Z')",
            _ct));
    }

    [Fact]
    public async Task ASettingWithInvalidJsonIsRejectedByTheDatabase()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(
            "INSERT INTO settings (scope_kind, scope_id, key, value_json, version, updated_utc) VALUES ('global', '', 'k', '{oops', 1, '2026-01-01T00:00:00.000Z')",
            _ct));
    }

    [Fact]
    public async Task AGlobalSettingWithAScopeIdIsRejectedByTheDatabase()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(
            "INSERT INTO settings (scope_kind, scope_id, key, value_json, version, updated_utc) VALUES ('global', '7', 'k', '1', 1, '2026-01-01T00:00:00.000Z')",
            _ct));
    }

    [Fact]
    public async Task TheCodeSearchTableHasTheNameWordAndBodyWordColumns()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        var found = await db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_table_info('code_fts') WHERE name IN ('tokens', 'terms')", _ct);

        Assert.Equal(2, found);
    }

    [Fact]
    public async Task TheUnblockFolderMigrationKeepsEveryAccessRuleWithItsId()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.ExecuteAsync("INSERT INTO workspaces (id, name, path, enabled, added_utc) VALUES (7, 'keep', 'C:/keep', 1, '2026-01-01T00:00:00.000Z')", _ct);
        await db.ExecuteAsync(
            "INSERT INTO workspace_access_rules (id, workspace_id, kind, pattern, note, enabled, created_utc) VALUES (41, 7, 'BlockFolder', 'Legacy', 'old code', 0, '2026-01-01T00:00:00.000Z')",
            _ct);

        // Running migration 028 again rebuilds the table from the rows that are there, as it does on an existing database. The later migrations
        // run again after it, so the schema is first taken back to before them.
        await db.UndoCallFactsMigrationAsync(_ct);
        await db.ExecuteAsync("PRAGMA user_version = 27;", _ct);
        await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(1, await db.ScalarLongAsync("SELECT COUNT(*) FROM workspace_access_rules WHERE id = 41 AND kind = 'BlockFolder' AND pattern = 'Legacy' AND note = 'old code' AND enabled = 0", _ct));
        await db.ExecuteAsync(
            "INSERT INTO workspace_access_rules (workspace_id, kind, pattern, note, enabled, created_utc) VALUES (7, 'UnblockFolder', 'packages', '', 1, '2026-01-01T00:00:00.000Z')",
            _ct);
        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(
            "INSERT INTO workspace_access_rules (workspace_id, kind, pattern, note, enabled, created_utc) VALUES (7, 'UnblockFolder', 'PACKAGES', '', 1, '2026-01-01T00:00:00.000Z')",
            _ct));
    }

    [Fact]
    public async Task TheJavaMigrationLetsAJavaFileInAndKeepsTheCheckAndTheSearchShape()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.ExecuteAsync("INSERT INTO workspaces (id, name, path, enabled, added_utc) VALUES (3, 'j', 'C:/j', 1, '2026-01-01T00:00:00.000Z')", _ct);

        await db.ExecuteAsync(
            "INSERT INTO code_files (workspace_id, rel_path, hash, size, mtime_utc, line_count, classification, language, usings, indexed_utc) " +
            "VALUES (3, 'src/A.java', 'h', 1, '2026-01-01T00:00:00.000Z', 1, 'source', 'java', '[]', '2026-01-01T00:00:00.000Z')",
            _ct);
        await db.ExecuteAsync(
            "INSERT INTO code_files (workspace_id, rel_path, hash, size, mtime_utc, line_count, classification, language, usings, indexed_utc) " +
            "VALUES (3, 'src/B.kt', 'h', 1, '2026-01-01T00:00:00.000Z', 1, 'source', 'kotlin', '[]', '2026-01-01T00:00:00.000Z')",
            _ct);
        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(
            "INSERT INTO code_files (workspace_id, rel_path, hash, size, mtime_utc, line_count, classification, language, usings, indexed_utc) " +
            "VALUES (3, 'src/C.rb', 'h', 1, '2026-01-01T00:00:00.000Z', 1, 'source', 'ruby', '[]', '2026-01-01T00:00:00.000Z')",
            _ct));
        Assert.Equal(2, await db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_table_info('code_fts') WHERE name IN ('tokens', 'terms')", _ct));
    }

    [Fact]
    public async Task TheJavaMigrationAppliesOnADatabaseAtTheVersionBefore()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.UndoAgentCallsMigrationAsync(_ct);
        await db.ExecuteAsync("PRAGMA user_version = 29;", _ct);

        var version = await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(EmbeddedMigrationCount(), version);
        Assert.Equal(0, await db.CountAsync("code_files", _ct));
        Assert.Contains("'java'", await db.ScalarTextAsync("SELECT sql FROM sqlite_master WHERE name = 'code_files'", _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTodoMigrationKeepsEveryNoteWithItsIdItsRevisionsAndItsSearchRow()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.ExecuteAsync("INSERT INTO workspaces (id, name, path, enabled, added_utc) VALUES (7, 'keep', 'C:/keep', 1, '2026-01-01T00:00:00.000Z')", _ct);
        await db.ExecuteAsync(
            "INSERT INTO notes (id, workspace_id, about, kind, title, body, content_hash, author_kind, author_id, code_hash, confirmed_utc, superseded_utc, pinned, created_utc, updated_utc) " +
            "VALUES (11, 7, 'src/A.cs', 'gotcha', 'Old title', 'old words', 'h1', 'claude-client', 'claude-ai', 'v1:abc', '2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z', 0, '2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z')",
            _ct);
        await db.ExecuteAsync(
            "INSERT INTO notes (id, workspace_id, about, kind, title, body, content_hash, author_kind, author_id, replaces_id, pinned, created_utc, updated_utc, last_used_utc) " +
            "VALUES (12, 7, 'src/A.cs', 'decision', 'New title', 'new words', 'h2', 'human', 'admin-ui', 11, 1, '2026-01-02T00:00:00.000Z', '2026-01-02T00:00:00.000Z', '2026-01-03T00:00:00.000Z')",
            _ct);
        await db.ExecuteAsync("INSERT INTO note_fts (rowid, body, anchor) VALUES (12, 'New title new words', 'src A cs decision')", _ct);

        // The schema as it was before the migration knows no 'todo'.
        await db.UndoNoteKindTodoMigrationAsync(_ct);
        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(TodoInsert(21), _ct));

        var version = await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(EmbeddedMigrationCount(), version);
        Assert.Equal(1, await db.ScalarLongAsync(
            "SELECT COUNT(*) FROM notes WHERE id = 11 AND kind = 'gotcha' AND title = 'Old title' AND body = 'old words' AND code_hash = 'v1:abc' AND superseded_utc = '2026-01-02T00:00:00.000Z' AND replaces_id IS NULL",
            _ct));
        Assert.Equal(1, await db.ScalarLongAsync(
            "SELECT COUNT(*) FROM notes WHERE id = 12 AND kind = 'decision' AND title = 'New title' AND author_kind = 'human' AND replaces_id = 11 AND pinned = 1 AND last_used_utc = '2026-01-03T00:00:00.000Z'",
            _ct));
        Assert.Equal(1, await db.ScalarLongAsync("SELECT COUNT(*) FROM note_fts WHERE rowid = 12", _ct));

        // The table refers to itself under its final name, and its indexes and both triggers are back.
        var sql = await db.ScalarTextAsync("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'notes'", _ct);
        Assert.DoesNotContain("notes_new", sql, StringComparison.Ordinal);
        Assert.Contains("'todo'", sql, StringComparison.Ordinal);
        Assert.Equal(0, await db.ScalarLongAsync("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('notes_new', 'notes_old')", _ct));
        Assert.Equal(6, await db.ScalarLongAsync("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND tbl_name = 'notes' AND name LIKE 'ix!_notes!_%' ESCAPE '!'", _ct));
        Assert.Equal(2, await db.ScalarLongAsync("SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name IN ('trg_feature_maps_detach_notes', 'trg_notes_fts_delete')", _ct));
        Assert.Equal(0, await db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_foreign_key_check", _ct));
    }

    [Fact]
    public async Task AfterTheTodoMigrationATodoIsStoredAndTheOtherRulesOfTheTableStillHold()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.ExecuteAsync("INSERT INTO workspaces (id, name, path, enabled, added_utc) VALUES (7, 'keep', 'C:/keep', 1, '2026-01-01T00:00:00.000Z')", _ct);
        await db.UndoNoteKindTodoMigrationAsync(_ct);
        await db.CreateMigrator().MigrateAsync(_ct);

        await db.ExecuteAsync(TodoInsert(21), _ct);
        await db.ExecuteAsync("INSERT INTO note_fts (rowid, body, anchor) VALUES (21, 'Build it', 'todo')", _ct);
        await db.ExecuteAsync(TodoInsert(22, replacesId: 21), _ct);

        // An unknown kind, an empty body and a title over its cap are still refused.
        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(TodoInsert(23, kind: "rule"), _ct));
        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(TodoInsert(24, body: string.Empty), _ct));
        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(TodoInsert(25, title: new string('t', 81)), _ct));

        // The revision link is a real reference again: a row that is removed clears it, and its search row goes with it.
        await db.ExecuteAsync("DELETE FROM notes WHERE id = 21", _ct);
        Assert.Equal(1, await db.ScalarLongAsync("SELECT COUNT(*) FROM notes WHERE id = 22 AND kind = 'todo' AND replaces_id IS NULL", _ct));
        Assert.Equal(0, await db.CountAsync("note_fts", _ct));

        // Removing the workspace still removes its notes.
        await db.ExecuteAsync("DELETE FROM workspaces WHERE id = 7", _ct);
        Assert.Equal(0, await db.CountAsync("notes", _ct));
    }

    [Fact]
    public async Task TheTodoMigrationAppliesOnADatabaseWithoutNotes()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.UndoNoteKindTodoMigrationAsync(_ct);

        var version = await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(EmbeddedMigrationCount(), version);
        Assert.Equal(0, await db.CountAsync("notes", _ct));
    }

    private static string TodoInsert(long id, string kind = "todo", string body = "Build it", string title = "Build it", long? replacesId = null) =>
        "INSERT INTO notes (id, workspace_id, kind, title, body, content_hash, author_kind, author_id, replaces_id, pinned, created_utc, updated_utc) " +
        $"VALUES ({id}, 7, '{kind}', '{title}', '{body}', 'h', 'claude-client', 'claude-ai', {(replacesId is { } replaces ? replaces.ToString(System.Globalization.CultureInfo.InvariantCulture) : "NULL")}, 0, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z')";
}
