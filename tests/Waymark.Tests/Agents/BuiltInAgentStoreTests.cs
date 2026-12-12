using Microsoft.Data.Sqlite;
using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class BuiltInAgentStoreTests
{
    private static readonly DateTimeOffset Now = BuiltInSamples.Now;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheMigrationAddsTheBuiltInColumns()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);

        Assert.Equal(3, await db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_table_info('agents') WHERE name IN ('builtin_id', 'builtin_version', 'builtin_retired')", _ct));
        Assert.Equal(1, await db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_table_info('agent_jobs') WHERE name = 'builtin'", _ct));
    }

    [Fact]
    public async Task TheMigrationRunsOnADatabaseAtTheVersionBeforeAndKeepsTheAgents()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", Now, _ct);
        await db.UndoBuiltInAgentsMigrationAsync(_ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        var agent = Assert.Single(await new AgentStore(db.Connections, db.Writes).ListAsync(_ct));
        Assert.Null(agent.BuiltIn);
    }

    [Fact]
    public async Task ABuiltInIsSavedWithItsManifestLinkAndReadBack()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        var manifest = BuiltInSamples.Agent();
        var settings = BuiltInAgents.ToSettings(manifest, BuiltInAgents.DefaultDials(manifest), []);

        var created = await store.SaveBuiltInAsync(null, settings, new BuiltInAgentInfo(manifest.Id, 1, false), "waymark", Now, _ct);

        Assert.NotNull(created);
        Assert.Equal(new BuiltInAgentInfo("wm-memory-steward", 1, false), created.BuiltIn);
        Assert.True(created.IsBuiltIn);
        Assert.False(created.Settings.Enabled);
        Assert.Equal(created.BuiltIn, (await store.GetAsync(created.Id, _ct))!.BuiltIn);
    }

    [Fact]
    public async Task TheOwnersDialChangesKeepTheLinkAndASyncReplacesIt()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        var manifest = BuiltInSamples.Agent();
        var settings = BuiltInAgents.ToSettings(manifest, BuiltInAgents.DefaultDials(manifest), []);
        var created = (await store.SaveBuiltInAsync(null, settings, new BuiltInAgentInfo(manifest.Id, 1, false), "waymark", Now, _ct))!;

        var dialled = await store.UpdateAsync(created.Id, settings with { Enabled = true, Model = "claude-sonnet-5-5" }, "admin", Now, _ct);
        Assert.Equal(created.BuiltIn, dialled!.BuiltIn);

        var retired = await store.SaveBuiltInAsync(created.Id, dialled.Settings with { Enabled = false }, new BuiltInAgentInfo(manifest.Id, 2, true), "waymark", Now, _ct);
        Assert.Equal(new BuiltInAgentInfo("wm-memory-steward", 2, true), retired!.BuiltIn);
        Assert.Equal("claude-sonnet-5-5", retired.Settings.Model);
    }

    [Fact]
    public async Task ANameOwnedByAnotherAgentIsRefused()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        await store.CreateAsync(AgentSamples.Settings("wm-memory-steward"), "test", Now, _ct);
        var manifest = BuiltInSamples.Agent();

        Assert.Null(await store.SaveBuiltInAsync(null, BuiltInAgents.ToSettings(manifest, BuiltInAgents.DefaultDials(manifest), []), new BuiltInAgentInfo(manifest.Id, 1, false), "waymark", Now, _ct));
        Assert.Null(await store.SaveBuiltInAsync(999, BuiltInAgents.ToSettings(BuiltInSamples.Agent("wm-other"), BuiltInAgents.DefaultDials(manifest), []), new BuiltInAgentInfo("wm-other", 1, false), "waymark", Now, _ct));
    }

    [Fact]
    public async Task TwoAgentsCannotShareAManifestId()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.ExecuteAsync(
            "INSERT INTO agents (name, provider, model, instructions, tools_json, approval_mode, max_turns, max_output_tokens, task_timeout_seconds, created_utc, updated_utc, changed_by, builtin_id) " +
            "VALUES ('a', 'p', 'm', 'i', '[]', 'auto', 1, 256, 30, 'x', 'x', 'x', 'wm-x')",
            _ct);

        await Assert.ThrowsAsync<SqliteException>(() => db.ExecuteAsync(
            "INSERT INTO agents (name, provider, model, instructions, tools_json, approval_mode, max_turns, max_output_tokens, task_timeout_seconds, created_utc, updated_utc, changed_by, builtin_id) " +
            "VALUES ('b', 'p', 'm', 'i', '[]', 'auto', 1, 256, 30, 'x', 'x', 'x', 'wm-x')",
            _ct));
    }

    [Fact]
    public async Task BuiltInJobsAreMarkedAndKeepTheMarkWhenChanged()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agent = (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", Now, _ct))!;
        var jobs = new AgentJobStore(db.Connections, db.Writes);

        var builtIn = await jobs.CreateBuiltInAsync(agent.Id, AgentSamples.Job("weekday-pass"), Now, "waymark", Now, _ct);
        var own = await jobs.CreateAsync(agent.Id, AgentSamples.Job("mine"), Now, "admin", Now, _ct);
        var switched = await jobs.UpdateAsync(builtIn!.Id, builtIn.Settings with { Enabled = false }, null, "admin", Now, _ct);

        Assert.True(builtIn.BuiltIn);
        Assert.False(own!.BuiltIn);
        Assert.True(switched!.BuiltIn);
        Assert.Null(await jobs.CreateBuiltInAsync(9999, AgentSamples.Job(), Now, "waymark", Now, _ct));
    }
}
