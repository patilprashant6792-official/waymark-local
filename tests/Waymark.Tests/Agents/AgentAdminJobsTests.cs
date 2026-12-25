using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

/// <summary>What the agent page does with jobs and with the agents an agent may call: every rule checked on save, audited and announced.</summary>
public sealed class AgentAdminJobsTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AJobIsSavedWithItsFirstRunFromNow()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var changes = 0;
        using var subscription = h.Events.Subscribe<AgentsChanged>(_ => { Interlocked.Increment(ref changes); return ValueTask.CompletedTask; });

        var result = await h.Admin().SaveJobAsync(agent.Id, null, AgentSamples.Job(name: "hourly", cron: null, every: 60, workspace: "shop"), _ct);

        Assert.True(result.Saved);
        Assert.Equal("Shop", result.Job!.Settings.Workspace);
        Assert.InRange(result.Job.NextRunUtc!.Value, DateTimeOffset.UtcNow.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "agent.job.created");
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task EveryJobProblemIsListedAndNothingIsSaved()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);

        var result = await h.Admin().SaveJobAsync(agent.Id, null, new AgentJobSettings("", "* * * * *", null, "UTC", "", null, true), _ct);

        Assert.False(result.Saved);
        Assert.Equal(3, result.Errors.Count);
        Assert.Empty(await h.Jobs.ListAsync(agent.Id, _ct));
    }

    [Fact]
    public async Task AJobsWorkspaceMustExist()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);

        var result = await h.Admin().SaveJobAsync(agent.Id, null, AgentSamples.Job(workspace: "Nowhere"), _ct);

        Assert.Contains("There is no workspace named 'Nowhere'.", result.Errors);
    }

    [Fact]
    public async Task AJobForAMissingAgentOrAMissingJobIsRefused()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);

        Assert.Equal(["That agent no longer exists."], (await h.Admin().SaveJobAsync(999, null, AgentSamples.Job(), _ct)).Errors);
        Assert.Contains("That job no longer exists.", (await h.Admin().SaveJobAsync(agent.Id, 999, AgentSamples.Job(), _ct)).Errors);
    }

    [Fact]
    public async Task AnAgentHasAtMostTwentyJobs()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        for (var i = 0; i < AgentJobRules.MaxJobsPerAgent; i++)
        {
            await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(name: $"j{i}"), null, "t", DateTimeOffset.UtcNow, _ct);
        }

        var result = await h.Admin().SaveJobAsync(agent.Id, null, AgentSamples.Job(), _ct);

        Assert.Contains($"An agent can have at most {AgentJobRules.MaxJobsPerAgent} jobs.", result.Errors);
    }

    [Fact]
    public async Task ChangingAJobMovesItsNextRunToTheNewSchedule()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var admin = h.Admin();
        var job = (await admin.SaveJobAsync(agent.Id, null, AgentSamples.Job(cron: null, every: 600), _ct)).Job!;

        var changed = (await admin.SaveJobAsync(agent.Id, job.Id, AgentSamples.Job(name: "faster", cron: null, every: 5), _ct)).Job!;

        Assert.Equal(job.Id, changed.Id);
        Assert.Equal("faster", changed.Settings.Name);
        Assert.True(changed.NextRunUtc < job.NextRunUtc);
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "agent.job.updated");
    }

    [Fact]
    public async Task SwitchingAJobOnCountsItsNextRunFromNow()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var admin = h.Admin();
        var job = (await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(cron: null, every: 30, enabled: false), DateTimeOffset.UtcNow.AddDays(-3), "t", DateTimeOffset.UtcNow, _ct))!;

        Assert.True(await admin.SetJobEnabledAsync(job.Id, true, _ct));
        var on = (await h.Jobs.GetAsync(job.Id, _ct))!;
        Assert.True(on.Settings.Enabled);
        Assert.True(on.NextRunUtc > DateTimeOffset.UtcNow.AddMinutes(29));

        Assert.True(await admin.SetJobEnabledAsync(job.Id, false, _ct));
        Assert.False((await h.Jobs.GetAsync(job.Id, _ct))!.Settings.Enabled);
        Assert.False(await admin.SetJobEnabledAsync(999, true, _ct));
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "agent.job.disabled");
    }

    [Fact]
    public async Task DeletingAJobIsAudited()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var job = (await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(), null, "t", DateTimeOffset.UtcNow, _ct))!;

        Assert.True(await h.Admin().DeleteJobAsync(job.Id, _ct));
        Assert.False(await h.Admin().DeleteJobAsync(job.Id, _ct));
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "agent.job.deleted" && entry.Target == "agent:memory-curator");
    }

    [Fact]
    public async Task RunNowQueuesARunOfTheJobAheadOfEverythingAndLeavesTheScheduleAlone()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings() with { Kind = AgentKind.Conversation });
        var next = new DateTimeOffset(2030, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var job = (await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(prompt: "Nightly pass.", workspace: "Shop"), next, "t", DateTimeOffset.UtcNow, _ct))!;

        var outcome = await h.Admin().RunJobNowAsync(job.Id, _ct);

        Assert.True(outcome.Accepted);
        Assert.Equal(("Nightly pass.", "Shop", AgentTaskSources.Schedule, AgentPriorities.Owner), (outcome.Task!.Prompt, outcome.Task.Workspace, outcome.Task.Source, outcome.Task.Priority));
        // It is one of the job's runs, and like them no conversation.
        Assert.Equal((job.Id, (long?)null), (outcome.Task.JobId, outcome.Task.ThreadId));
        Assert.Equal(job.Id, Assert.Single(await h.Admin().ListRoutinesAsync(agent.Id, _ct)).JobId);
        Assert.Equal(next, (await h.Jobs.GetAsync(job.Id, _ct))!.NextRunUtc);
        Assert.False((await h.Admin().RunJobNowAsync(999, _ct)).Accepted);
    }

    [Fact]
    public async Task RunNowWhileTheLastRunIsOpenSaysSo()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var job = (await h.Jobs.CreateAsync(agent.Id, AgentSamples.Job(), null, "t", DateTimeOffset.UtcNow, _ct))!;
        var first = await h.Admin().RunJobNowAsync(job.Id, _ct);

        var again = await h.Admin().RunJobNowAsync(job.Id, _ct);

        Assert.False(again.Accepted);
        Assert.Equal($"Its last run (task #{first.Task!.Id}) is still queued, so it was not queued again.", again.Message);
    }

    [Fact]
    public async Task RunNowOfAWaymarkAgentsJobRunsOnlyWhereAWorkspaceLetsItIn()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var steward = (await h.Agents.SaveBuiltInAsync(null, AgentSamples.Settings(name: "wm-x"), new BuiltInAgentInfo("wm-x", 1, false), "t", DateTimeOffset.UtcNow, _ct))!;
        var job = (await h.Jobs.CreateBuiltInAsync(steward.Id, AgentSamples.Job(prompt: "Tidy {workspace}."), null, "t", DateTimeOffset.UtcNow, _ct))!;

        var refused = await h.Admin().RunJobNowAsync(job.Id, _ct);

        Assert.Equal((EnqueueResult.WorkspaceNotAllowed, BuiltInAgents.NoWorkspaceMessage("wm-x")), (refused.Result, refused.Message));

        await h.Workspaces.SetWaymarkAgentsAsync(1, true, _ct);
        var outcome = await h.Admin().RunJobNowAsync(job.Id, _ct);

        Assert.Equal((true, "Shop", job.Id), (outcome.Accepted, outcome.Task!.Workspace, outcome.Task.JobId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASaveBasedOnAnOlderAgentIsRefusedAndChangesNothing(bool stale)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var basedOn = stale ? agent.UpdatedUtc.AddSeconds(-1) : agent.UpdatedUtc;

        var result = await h.Admin().SaveAsync(agent.Id, agent.Settings with { Description = "Mine." }, _ct, basedOn);

        Assert.Equal((stale, !stale), (result.Stale, result.Saved));
        Assert.Equal(stale ? agent.Settings.Description : "Mine.", (await h.Agents.GetAsync(agent.Id, _ct))!.Settings.Description);
    }

    [Fact]
    public async Task SavingAgainFromTheLastSavedAgentIsNotStale()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var first = (await h.Admin().SaveAsync(agent.Id, agent.Settings with { Description = "One." }, _ct, agent.UpdatedUtc)).Agent!;

        var second = await h.Admin().SaveAsync(agent.Id, first.Settings with { Description = "Two." }, _ct, first.UpdatedUtc);

        Assert.Equal((true, "Two."), (second.Saved, second.Agent!.Settings.Description));
    }

    [Fact]
    public async Task TheAgentsItMayCallMustExistAndNotBeItself()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var other = await h.AgentAsync(_ct, AgentSamples.Settings(name: "other"));
        var planner = await h.AgentAsync(_ct, AgentSamples.Settings(name: "planner"));
        var admin = h.Admin();

        var gone = await admin.SaveAsync(planner.Id, AgentSamples.Settings(name: "planner", tools: ["agents"], delegates: [other.Id, 999]), _ct);
        var self = await admin.SaveAsync(planner.Id, AgentSamples.Settings(name: "planner", tools: ["agents"], delegates: [planner.Id]), _ct);
        var noTool = await admin.SaveAsync(planner.Id, AgentSamples.Settings(name: "planner", tools: ["code_read"], delegates: [other.Id]), _ct);
        var ok = await admin.SaveAsync(planner.Id, AgentSamples.Settings(name: "planner", tools: ["code_read", "agents"], delegates: [other.Id]), _ct);

        Assert.Contains(gone.Errors, e => e.Contains("no longer exist", StringComparison.Ordinal));
        Assert.Contains("An agent cannot call itself.", self.Errors);
        Assert.Contains(noTool.Errors, e => e.Contains("needs the agents tool", StringComparison.Ordinal));
        Assert.True(ok.Saved);
        Assert.Equal([other.Id], ok.Agent!.Settings.Delegates);
    }

    [Fact]
    public async Task ATaskPageListsTheWorkItGaveOthersInOrder()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "first", null, AgentTaskSources.Agent, ParentTaskId: 7), DateTimeOffset.UtcNow, _ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "second", null, AgentTaskSources.Agent, ParentTaskId: 7), DateTimeOffset.UtcNow, _ct);
        await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "elsewhere", null, AgentTaskSources.Agent, ParentTaskId: 8), DateTimeOffset.UtcNow, _ct);

        Assert.Equal(["first", "second"], (await h.Admin().ListChildTasksAsync(7, _ct)).Select(task => task.Prompt));
    }

    [Fact]
    public async Task TheOwnersRunGoesAheadOfEverythingElse()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);

        var outcome = await h.Admin().RunNowAsync(agent.Id, "Now.", null, _ct);

        Assert.Equal(AgentPriorities.Owner, outcome.Task!.Priority);
    }
}
