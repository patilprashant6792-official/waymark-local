using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentStoreTests
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = T1.AddHours(1);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task CreateKeepsEverySetting()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        var settings = AgentSamples.Settings(
            tools: ["code_read", "memory_save"],
            workspaces: ["Shop", "Api"],
            mode: AgentApprovalMode.Ask,
            limits: new AgentLimits(12, 2048, 600, 50_000),
            delegates: [7, 11]);

        var created = await store.CreateAsync(settings, "owner", T1, _ct);

        Assert.NotNull(created);
        Assert.Equal(settings, created.Settings, new SettingsComparer());
        Assert.Equal(T1, created.CreatedUtc);
        Assert.Equal("owner", created.ChangedBy);
        var again = await store.GetAsync(created.Id, _ct);
        Assert.Equal(settings, again!.Settings, new SettingsComparer());
    }

    [Fact]
    public async Task NamesAreUniqueIgnoringCase()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        await store.CreateAsync(AgentSamples.Settings(name: "curator"), "owner", T1, _ct);

        Assert.Null(await store.CreateAsync(AgentSamples.Settings(name: "CURATOR"), "owner", T1, _ct));
        Assert.NotNull(await store.GetByNameAsync("Curator", _ct));
    }

    [Fact]
    public async Task UpdateChangesTheSettingsAndKeepsTheCreationTime()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        var created = (await store.CreateAsync(AgentSamples.Settings(), "owner", T1, _ct))!;

        var updated = await store.UpdateAsync(created.Id, AgentSamples.Settings(name: "renamed", model: "other"), "admin", T2, _ct);

        Assert.Equal("renamed", updated!.Name);
        Assert.Equal("other", updated.Settings.Model);
        Assert.Equal(T1, updated.CreatedUtc);
        Assert.Equal(T2, updated.UpdatedUtc);
        Assert.Equal("admin", updated.ChangedBy);
    }

    [Fact]
    public async Task UpdateRefusesAnotherAgentsNameAndAMissingAgent()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        await store.CreateAsync(AgentSamples.Settings(name: "first"), "owner", T1, _ct);
        var second = (await store.CreateAsync(AgentSamples.Settings(name: "second"), "owner", T1, _ct))!;

        Assert.Null(await store.UpdateAsync(second.Id, AgentSamples.Settings(name: "first"), "owner", T2, _ct));
        Assert.Null(await store.UpdateAsync(999, AgentSamples.Settings(name: "third"), "owner", T2, _ct));
        Assert.NotNull(await store.UpdateAsync(second.Id, AgentSamples.Settings(name: "second"), "owner", T2, _ct));
    }

    [Fact]
    public async Task SwitchingOffIsSaved()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        var created = (await store.CreateAsync(AgentSamples.Settings(), "owner", T1, _ct))!;

        Assert.True(await store.SetEnabledAsync(created.Id, false, "owner", T2, _ct));

        var read = (await store.GetAsync(created.Id, _ct))!;
        Assert.False(read.Settings.Enabled);
        Assert.False(await store.SetEnabledAsync(999, true, "owner", T2, _ct));
    }

    [Fact]
    public async Task DeletingAnAgentDeletesItsTasksAndTranscripts()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        var tasks = new AgentTaskStore(db.Connections, db.Writes);
        var created = (await store.CreateAsync(AgentSamples.Settings(), "owner", T1, _ct))!;
        var (task, _) = await tasks.EnqueueAsync(new NewAgentTask(created.Id, "Do it.", null, AgentTaskSources.Manual), T1, _ct);
        await tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.Note, "started"), T1, _ct);

        Assert.True(await store.DeleteAsync(created.Id, _ct));

        Assert.Equal(0, await db.CountAsync("agent_tasks", _ct));
        Assert.Equal(0, await db.CountAsync("agent_task_steps", _ct));
        Assert.False(await store.DeleteAsync(created.Id, _ct));
    }

    [Fact]
    public async Task ListIsOrderedByName()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        await store.CreateAsync(AgentSamples.Settings(name: "zeta"), "owner", T1, _ct);
        await store.CreateAsync(AgentSamples.Settings(name: "alpha"), "owner", T1, _ct);

        Assert.Equal(["alpha", "zeta"], (await store.ListAsync(_ct)).Select(agent => agent.Name));
    }

    [Fact]
    public async Task AnUnreadableToolListReadsAsEmpty()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        var created = (await store.CreateAsync(AgentSamples.Settings(), "owner", T1, _ct))!;
        await db.ExecuteAsync($"UPDATE agents SET tools_json = 'not json', delegates_json = 'not json' WHERE id = {created.Id}", _ct);

        var read = (await store.GetAsync(created.Id, _ct))!;
        Assert.Empty(read.Settings.Tools);
        Assert.Empty(read.Settings.Delegates);
    }

    [Fact]
    public async Task TheAgentsItMayCallAreSavedAndChanged()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new AgentStore(db.Connections, db.Writes);
        var created = (await store.CreateAsync(AgentSamples.Settings(delegates: [4, 9]), "owner", T1, _ct))!;

        Assert.Equal([4L, 9L], created.Settings.Delegates);
        var updated = (await store.UpdateAsync(created.Id, AgentSamples.Settings(delegates: [2]), "owner", T2, _ct))!;
        Assert.Equal([2L], updated.Settings.Delegates);
    }

    // Records compare lists by reference; settings are equal when every value is.
    private sealed class SettingsComparer : IEqualityComparer<AgentSettings>
    {
        private static readonly IReadOnlyList<string> None = [];
        private static readonly IReadOnlyList<long> NoIds = [];

        public bool Equals(AgentSettings? x, AgentSettings? y) =>
            x is not null && y is not null
            && x with { Tools = None, Workspaces = None, Delegates = NoIds } == y with { Tools = None, Workspaces = None, Delegates = NoIds }
            && x.Tools.SequenceEqual(y.Tools)
            && x.Workspaces.SequenceEqual(y.Workspaces)
            && x.Delegates.SequenceEqual(y.Delegates);

        public int GetHashCode(AgentSettings obj) => obj.Name.GetHashCode(StringComparison.Ordinal);
    }
}
