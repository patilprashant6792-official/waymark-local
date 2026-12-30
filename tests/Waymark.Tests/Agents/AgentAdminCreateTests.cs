using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>What the New agent page, Give work and a task's page ask of the admin service: create with a first job, the name check, recent prompts and a task's chain.</summary>
public sealed class AgentAdminCreateTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAgentWithoutAJobIsCreatedAlone()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        var result = await h.Admin().CreateAsync(AgentSamples.Settings(name: "release-scribe"), null, _ct);

        Assert.True(result.Created);
        Assert.Equal("release-scribe", result.Agent!.Name);
        Assert.Null(result.Job);
        Assert.Empty(result.Errors);
        Assert.Empty(await h.Jobs.ListAsync(result.Agent.Id, _ct));
    }

    [Fact]
    public async Task AnAgentAndItsFirstJobAreCreatedTogether()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        var result = await h.Admin().CreateAsync(AgentSamples.Settings(name: "release-scribe"), AgentSamples.Job(name: "weekly", cron: "0 17 * * 5", workspace: "shop"), _ct);

        Assert.True(result.Created);
        Assert.Equal("weekly", result.Job!.Settings.Name);
        Assert.Equal("Shop", result.Job.Settings.Workspace);
        Assert.Equal(result.Agent!.Id, result.Job.AgentId);
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "agent.job.created");
    }

    [Fact]
    public async Task ABadFirstJobWritesNothing()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        var result = await h.Admin().CreateAsync(AgentSamples.Settings(name: "release-scribe"), new AgentJobSettings("", "not a cron", null, "UTC", "", null, true), _ct);

        Assert.False(result.Created);
        Assert.Null(result.Agent);
        Assert.NotEmpty(result.Errors);
        Assert.Empty(await h.Agents.ListAsync(_ct));
        Assert.Empty(h.Audit.Entries);
    }

    [Fact]
    public async Task AFirstJobInAWorkspaceThatDoesNotExistWritesNothing()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        var result = await h.Admin().CreateAsync(AgentSamples.Settings(name: "release-scribe"), AgentSamples.Job(workspace: "Nowhere"), _ct);

        Assert.False(result.Created);
        Assert.Contains("There is no workspace named 'Nowhere'.", result.Errors);
        Assert.Empty(await h.Agents.ListAsync(_ct));
    }

    [Fact]
    public async Task AFirstJobOutsideTheAgentsWorkspacesWritesNothing()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        // The agent may work only in Shop; its job names another workspace it may not use.
        var result = await h.Admin().CreateAsync(AgentSamples.Settings(name: "release-scribe", workspaces: ["Shop"]), AgentSamples.Job(workspace: "Api"), _ct);

        Assert.False(result.Created);
        Assert.Empty(await h.Agents.ListAsync(_ct));
    }

    [Fact]
    public async Task ABadAgentWithAGoodJobWritesNothingAndListsTheAgentsProblems()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await h.AgentAsync(_ct, AgentSamples.Settings(name: "taken-name"));

        var result = await h.Admin().CreateAsync(AgentSamples.Settings(name: "taken-name"), AgentSamples.Job(), _ct);

        Assert.False(result.Created);
        Assert.NotEmpty(result.Errors);
        Assert.Single(await h.Agents.ListAsync(_ct));
        Assert.Empty(await h.Jobs.ListAsync(null, _ct));
    }

    [Theory]
    [InlineData(null, AgentNameStatus.Empty)]
    [InlineData("   ", AgentNameStatus.Empty)]
    [InlineData("Not A Name!", AgentNameStatus.Invalid)]
    [InlineData("wm-helper", AgentNameStatus.Reserved)]
    [InlineData("tmp-helper", AgentNameStatus.Reserved)]
    [InlineData("memory-curator", AgentNameStatus.Taken)]
    [InlineData("MEMORY-CURATOR", AgentNameStatus.Taken)]
    [InlineData("release-scribe", AgentNameStatus.Free)]
    public async Task TheNameCheckSaysWhetherANameCanBeUsed(string? name, AgentNameStatus expected)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await h.AgentAsync(_ct);

        Assert.Equal(expected, await h.Admin().NameStatusAsync(name, null, _ct));
    }

    [Fact]
    public async Task AnAgentKeepsItsOwnName()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);

        Assert.Equal(AgentNameStatus.Free, await h.Admin().NameStatusAsync(agent.Name, agent.Id, _ct));
        Assert.Equal(AgentNameStatus.Taken, await h.Admin().NameStatusAsync(agent.Name, agent.Id + 1, _ct));
    }

    [Fact]
    public async Task TheMarkOfATemporaryAgentIsOnlyForThose()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var admin = h.Admin();
        var temporary = await h.AgentAsync(_ct, AgentSamples.Settings(name: "tmp-scan"));
        await h.Db.ExecuteAsync($"UPDATE agents SET idle_minutes = 60, made_by = 'claude' WHERE id = {temporary.Id}", _ct);
        // Made before the mark was protected: it keeps its name.
        var old = await h.AgentAsync(_ct, AgentSamples.Settings(name: "tmp-old"));
        var stays = await h.AgentAsync(_ct);

        Assert.Contains("kept for temporary agents", Assert.Single((await admin.SaveAsync(null, AgentSamples.Settings(name: "tmp-forever"), _ct)).Errors), StringComparison.Ordinal);
        Assert.Contains("kept for temporary agents", Assert.Single((await admin.SaveAsync(stays.Id, stays.Settings with { Name = "tmp-stays" }, _ct)).Errors), StringComparison.Ordinal);
        Assert.Contains("Keep the agent", Assert.Single((await admin.SaveAsync(temporary.Id, temporary.Settings with { Name = "looks-permanent" }, _ct)).Errors), StringComparison.Ordinal);
        Assert.Empty((await admin.SaveAsync(temporary.Id, temporary.Settings with { Name = "tmp-other" }, _ct)).Errors);
        Assert.Empty((await admin.SaveAsync(old.Id, old.Settings with { Description = "Other." }, _ct)).Errors);

        Assert.Equal(AgentNameStatus.NeedsMark, await admin.NameStatusAsync("looks-permanent", temporary.Id, _ct));
        Assert.Equal(AgentNameStatus.Free, await admin.NameStatusAsync("tmp-new", temporary.Id, _ct));
        Assert.Equal(AgentNameStatus.Free, await admin.NameStatusAsync("tmp-old", old.Id, _ct));
        Assert.Equal(AgentNameStatus.Reserved, await admin.NameStatusAsync("tmp-new", old.Id, _ct));
    }
    [Fact]
    public async Task RecentPromptsAreTheLastThreeTheOwnerGave()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        foreach (var prompt in new[] { "a", "b", "c", "d" })
        {
            var (task, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, prompt, null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
            await h.Tasks.CancelQueuedAsync(task.Id, DateTimeOffset.UtcNow, _ct);
        }

        Assert.Equal(["d", "c", "b"], await h.Admin().RecentPromptsAsync(agent.Id, _ct));
    }

    [Fact]
    public async Task TheChainOfATaskHasTheTasksAboveItTheJobThatStartedItAndTheWorkItHandedOn()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var job = (await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(name: "nightly"), null, "test", DateTimeOffset.UtcNow, _ct))!;
        var now = DateTimeOffset.UtcNow;
        var (root, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "root", null, AgentTaskSources.Schedule, JobId: job.Id), now, _ct);
        var (middle, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "middle", null, AgentTaskSources.Agent, ParentTaskId: root.Id, Depth: 1), now, _ct);
        var (leafA, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "leaf a", null, AgentTaskSources.Agent, ParentTaskId: middle.Id, Depth: 2), now, _ct);
        var (leafB, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "leaf b", null, AgentTaskSources.Agent, ParentTaskId: middle.Id, Depth: 2), now, _ct);

        var chain = await h.Admin().ChainAsync(middle.Id, _ct);

        Assert.NotNull(chain);
        Assert.Equal([root.Id], chain.Above.Select(task => task.Id));
        Assert.Equal(middle.Id, chain.Task.Id);
        Assert.Equal(new[] { leafA.Id, leafB.Id }.Order(), chain.Below.Select(task => task.Id).Order());
        Assert.Null(chain.MissingParent);
        Assert.Equal("nightly", chain.JobName);
    }

    [Fact]
    public async Task AParentNoLongerKeptEndsTheChainAndIsNamed()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var (task, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "orphan", null, AgentTaskSources.Agent, ParentTaskId: 4242, Depth: 1), DateTimeOffset.UtcNow, _ct);

        var chain = await h.Admin().ChainAsync(task.Id, _ct);

        Assert.Empty(chain!.Above);
        Assert.Equal(4242, chain.MissingParent);
        Assert.Null(chain.JobName);
    }

    [Fact]
    public async Task ALoopOfParentsEndsTheChain()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var (a, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "a", null, AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        var (b, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "b", null, AgentTaskSources.Agent, ParentTaskId: a.Id, Depth: 1), DateTimeOffset.UtcNow, _ct);
        await h.Db.ExecuteAsync($"UPDATE agent_tasks SET parent_task_id = {b.Id} WHERE id = {a.Id}", _ct);

        var chain = await h.Admin().ChainAsync(b.Id, _ct);

        Assert.Equal([a.Id], chain!.Above.Select(task => task.Id));
    }

    [Fact]
    public async Task AMissingTaskHasNoChain()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        Assert.Null(await h.Admin().ChainAsync(999, _ct));
    }
}
