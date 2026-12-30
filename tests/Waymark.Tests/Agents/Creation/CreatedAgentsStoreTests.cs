using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>What the database guarantees about created agents: numbers that never come back, nothing left behind, one shared budget, earlier settings.</summary>
public sealed class CreatedAgentsStoreTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheNumberOfADeletedAgentOrTaskIsNeverUsedAgain()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var first = await h.MadeAsync(_ct);
        var task = Assert.Single(await h.Agents.Tasks.ListAsync(new AgentTaskQuery(first.Id), _ct));

        await h.Agents.Agents.DeleteAsync(first.Id, _ct);
        var second = await h.MadeAsync(_ct);

        Assert.True(second.Id > first.Id);
        Assert.True(Assert.Single(await h.Agents.Tasks.ListAsync(new AgentTaskQuery(second.Id), _ct)).Id > task.Id);
        // The owner's own way to add an agent follows the same rule.
        await h.Agents.Agents.DeleteAsync(second.Id, _ct);
        Assert.True((await h.Agents.AgentAsync(_ct)).Id > second.Id);
    }

    [Fact]
    public async Task AnAgentThatGoesLeavesTheListsOfThoseThatCouldCallIt()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var gone = await h.AgentAsync(_ct, AgentSamples.Settings(name: "gone"));
        var stays = await h.AgentAsync(_ct, AgentSamples.Settings(name: "stays"));
        var caller = await h.AgentAsync(_ct, AgentSamples.Settings(name: "caller", tools: ["agents"], delegates: [gone.Id, stays.Id]));
        var only = await h.AgentAsync(_ct, AgentSamples.Settings(name: "only", tools: ["agents"], delegates: [gone.Id]));
        // A list that cannot be read must not keep any agent from being deleted.
        var broken = await h.AgentAsync(_ct, AgentSamples.Settings(name: "broken"));
        await h.Db.ExecuteAsync($"UPDATE agents SET delegates_json = 'not json' WHERE id = {broken.Id}", _ct);

        Assert.True(await h.Agents.DeleteAsync(gone.Id, _ct));

        Assert.Equal([stays.Id], (await h.Agents.GetAsync(caller.Id, _ct))!.Settings.Delegates);
        Assert.Empty((await h.Agents.GetAsync(only.Id, _ct))!.Settings.Delegates);
    }

    [Fact]
    public async Task TheMigrationCleansOldListsAndStartsAboveEveryNumberStillNamed()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var kept = (await agents.CreateAsync(AgentSamples.Settings(name: "kept"), "test", DateTimeOffset.UnixEpoch, _ct))!;
        var caller = (await agents.CreateAsync(AgentSamples.Settings(name: "caller"), "test", DateTimeOffset.UnixEpoch, _ct))!;
        await db.UndoCreatedAgentsMigrationAsync(_ct);
        await db.ExecuteAsync(
            $"UPDATE agents SET delegates_json = '[{kept.Id},40]' WHERE id = {caller.Id}; " +
            "INSERT INTO audit_entries (ts_utc, category, action, outcome, agent_task_id) VALUES ('2026-12-01T00:00:00.000Z', 'tool', 'agents', 'ok', 77)",
            _ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal([kept.Id], (await agents.GetAsync(caller.Id, _ct))!.Settings.Delegates);
        var next = (await agents.CreateAsync(AgentSamples.Settings(name: "next"), "test", DateTimeOffset.UnixEpoch, _ct))!;
        Assert.Equal(41, next.Id);
        var (task, _) = await new AgentTaskStore(db.Connections, db.Writes).EnqueueAsync(new NewAgentTask(next.Id, "Go.", null, AgentTaskSources.Manual), DateTimeOffset.UnixEpoch, _ct);
        Assert.Equal(78, task.Id);
        // What was there before is neither temporary nor may it create agents.
        Assert.Equal((false, false, null), (next.IsTemporary, next.MayCreate, next.MadeBy));
    }

    [Fact]
    public async Task TheTimeStartsWhenTheWorkIsDoneAndMoreWorkStartsItAgain()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var agent = await h.MadeAsync(_ct);

        // Its first task waits for hours: no time runs.
        h.Clock.Advance(TimeSpan.FromHours(5));
        Assert.Empty(await h.Agents.Agents.DeleteIdleAsync(h.Clock.GetUtcNow(), _ct));
        await h.WorkAsync(_ct);
        h.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Empty(await h.Agents.Agents.DeleteIdleAsync(h.Clock.GetUtcNow(), _ct));

        // More work, a minute before the end.
        await h.Agents.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "More.", "Shop", AgentTaskSources.Api), h.Clock.GetUtcNow(), _ct);
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(await h.Agents.Agents.DeleteIdleAsync(h.Clock.GetUtcNow(), _ct));
        await h.WorkAsync(_ct);
        h.Clock.Advance(TimeSpan.FromMinutes(60));

        Assert.Equal([(agent.Id, "tmp-scan")], await h.Agents.Agents.DeleteIdleAsync(h.Clock.GetUtcNow(), _ct));
        Assert.Null(await h.Agents.Agents.GetAsync(agent.Id, _ct));
    }

    [Fact]
    public async Task WithoutAFirstTaskTheTimeStartsWhenItIsMade()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        await h.MadeAsync(_ct, CreationHarness.Spec(prompt: null) with { Minutes = 5 });

        h.Clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Single(await h.Agents.Agents.DeleteIdleAsync(h.Clock.GetUtcNow(), _ct));
    }

    [Fact]
    public async Task NothingOfAnEndedAgentIsKeptButWhatItSpent()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var agent = await h.MadeAsync(_ct);
        var task = await h.WorkAsync(_ct, tokens: 700);
        await h.Agents.Tasks.AppendStepAsync(task.Id, new AgentStep(AgentStepKind.Text, "Reading."), h.Clock.GetUtcNow(), _ct);
        await h.Agents.Agents.UpdateAsync(agent.Id, agent.Settings with { Description = "Other." }, "test", h.Clock.GetUtcNow(), _ct);
        h.Clock.Advance(TimeSpan.FromHours(2));
        var day = Waymark.Host.Agents.AgentWorker.StartOfDay(h.Clock.GetUtcNow() - TimeSpan.FromHours(2));

        await h.Agents.Agents.DeleteIdleAsync(h.Clock.GetUtcNow(), _ct);

        foreach (var table in new[] { "agent_tasks", "agent_task_steps", "agent_threads", "agent_versions", "agent_trail", "agent_requests", "agent_request_items" })
        {
            Assert.Equal(0, await h.Agents.Db.CountAsync(table, _ct));
        }

        Assert.Equal(700, await h.Agents.Agents.TemporaryTokensAsync(day, _ct));
        Assert.Equal(0, await h.Agents.Agents.TemporaryTokensAsync(day.AddDays(1), _ct));
    }

    [Fact]
    public async Task ThePastDaysTotalsGoAndTodaysStays()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.Db.ExecuteAsync("INSERT INTO agent_temporary_usage (day, tokens) VALUES ('2026-01-01', 5), ('2026-01-02', 6)", _ct);

        await h.Store.PruneAsync(DateTimeOffset.UnixEpoch, new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), _ct);

        Assert.Equal(6, await h.Agents.Db.ScalarLongAsync("SELECT SUM(tokens) FROM agent_temporary_usage", _ct));
    }

    [Fact]
    public async Task WorkForAnAgentThatJustWentSaysSo()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        await h.Agents.DeleteAsync(agent.Id, _ct);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Go.", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct));
    }

    [Fact]
    public async Task AChangeKeepsWhatWasBeforeAndSwitchingOnOrOffIsNoVersion()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        Assert.Empty(await h.Agents.ListVersionsAsync(agent.Id, _ct));

        await h.Agents.SetEnabledAsync(agent.Id, false, "test", DateTimeOffset.UtcNow, _ct);
        await h.Agents.UpdateAsync(agent.Id, agent.Settings with { Enabled = true }, "test", DateTimeOffset.UtcNow, _ct);
        Assert.Empty(await h.Agents.ListVersionsAsync(agent.Id, _ct));
        await h.Agents.UpdateAsync(agent.Id, agent.Settings with { Instructions = "Second." }, "claude", DateTimeOffset.UtcNow, _ct);

        var versions = await h.Agents.ListVersionsAsync(agent.Id, _ct);
        Assert.Equal(["Second.", "Keep flows accurate."], versions.Select(version => version.Settings.Instructions));
        Assert.Equal("claude", versions[0].ChangedBy);
    }

    [Fact]
    public async Task OnlyTheNewestVersionsAreKept()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        for (var change = 1; change <= AgentCreationRules.MaxVersions + 3; change++)
        {
            await h.Agents.UpdateAsync(agent.Id, agent.Settings with { Instructions = $"Number {change}." }, "test", DateTimeOffset.UtcNow, _ct);
        }

        var versions = await h.Agents.ListVersionsAsync(agent.Id, _ct);

        Assert.Equal(AgentCreationRules.MaxVersions, versions.Count);
        Assert.Equal($"Number {AgentCreationRules.MaxVersions + 3}.", versions[0].Settings.Instructions);
    }

    [Fact]
    public async Task AVersionThatCannotBeReadIsLeftOut()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        await h.Agents.UpdateAsync(agent.Id, agent.Settings with { Instructions = "Second." }, "test", DateTimeOffset.UtcNow, _ct);
        await h.Db.ExecuteAsync("UPDATE agent_versions SET settings_json = 'broken' WHERE id = (SELECT MIN(id) FROM agent_versions)", _ct);

        Assert.Single(await h.Agents.ListVersionsAsync(agent.Id, _ct));
    }
}
