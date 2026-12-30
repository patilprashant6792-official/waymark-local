using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>Temporary agents that end or are kept, the budget they share, who may create agents, and going back to earlier settings.</summary>
public sealed class AgentLifeTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AKeptAgentStaysWithItsWorkUnderItsOwnNameAndBudget()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var agent = await h.MadeAsync(_ct);
        await h.WorkAsync(_ct);

        var kept = await h.Life.KeepAsync(agent.Id, " Scan ", 50_000, _ct);
        h.Clock.Advance(TimeSpan.FromDays(2));

        Assert.Empty(kept.Errors);
        Assert.Equal(0, await h.Life.EndIdleAsync(_ct));
        var now = (await h.Agents.Agents.GetAsync(agent.Id, _ct))!;
        Assert.Equal(("scan", false, 50_000L, "claude"), (now.Name, now.IsTemporary, now.Settings.Limits.DailyTokenBudget, now.MadeBy));
        Assert.Single(await h.Agents.Tasks.ListAsync(new AgentTaskQuery(agent.Id), _ct));
        Assert.Contains("already stays", (await h.Life.KeepAsync(agent.Id, "scan", 0, _ct)).Errors[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bad name", 0, "The name must be")]
    [InlineData(null, 0, "The name must be")]
    [InlineData("tmp-scan", 0, "are kept for other agents")]
    [InlineData("wm-scan", 0, "are kept for other agents")]
    [InlineData("taken", 0, "already exists")]
    [InlineData("scan", -1, "daily token budget")]
    public async Task WhatStopsKeepingIsSaid(string? name, long tokens, string says)
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "taken"));
        var agent = await h.MadeAsync(_ct);

        var kept = await h.Life.KeepAsync(agent.Id, name, tokens, _ct);

        Assert.Null(kept.Agent);
        Assert.Contains(says, Assert.Single(kept.Errors), StringComparison.Ordinal);
        Assert.True((await h.Agents.Agents.GetAsync(agent.Id, _ct))!.IsTemporary);
    }

    [Fact]
    public async Task KeepingOneThatJustEndedSaysSo()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);

        Assert.Contains("its time was over", Assert.Single((await h.Life.KeepAsync(99, "scan", 0, _ct)).Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEndLeavesOneLineInTheTrail()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        await h.MadeAsync(_ct, CreationHarness.Spec(prompt: null));
        h.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(1, await h.Life.EndIdleAsync(_ct));

        var line = Assert.Single(h.Agents.Audit.Entries, entry => entry.Action == "agent.ended");
        Assert.Equal("agent:tmp-scan", line.Target);
        Assert.Equal(0, await h.Life.EndIdleAsync(_ct));
    }

    [Fact]
    public async Task OnlyOneThatStaysAndHasTheToolCanBeAllowedToCreate()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var temporary = await h.MadeAsync(_ct);
        var without = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reader"));
        var with = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "planner", tools: ["agents"]));

        Assert.Contains("never creates agents", (await h.Life.SetMayCreateAsync(temporary.Id, true, _ct)).Errors[0], StringComparison.Ordinal);
        Assert.Contains("needs the agents tool", (await h.Life.SetMayCreateAsync(without.Id, true, _ct)).Errors[0], StringComparison.Ordinal);
        Assert.Contains("no longer exists", (await h.Life.SetMayCreateAsync(999, true, _ct)).Errors[0], StringComparison.Ordinal);
        Assert.True((await h.Life.SetMayCreateAsync(with.Id, true, _ct)).Agent!.MayCreate);
        // A save of its settings does not take it away.
        await h.Agents.Agents.UpdateAsync(with.Id, with.Settings with { Description = "Plans." }, "admin", DateTimeOffset.UtcNow, _ct);
        Assert.True((await h.Agents.Agents.GetAsync(with.Id, _ct))!.MayCreate);
        Assert.Empty((await h.Life.SetMayCreateAsync(with.Id, false, _ct)).Errors);
        Assert.False((await h.Agents.Agents.GetAsync(with.Id, _ct))!.MayCreate);
    }

    [Fact]
    public async Task GoingBackBringsTheOldWorkAndCanBeTakenBack()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var gone = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "gone"));
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", tools: ["agents", "code_read"], workspaces: ["Shop"], delegates: [gone.Id]));
        await h.Agents.Agents.UpdateAsync(agent.Id, agent.Settings with { Name = "renamed", Instructions = "Second.", Enabled = false, Delegates = [] }, "claude", DateTimeOffset.UtcNow, _ct);
        await h.Agents.Agents.DeleteAsync(gone.Id, _ct);
        var first = (await h.Life.VersionsAsync(agent.Id, _ct))[^1];

        var restored = await h.Life.RestoreAsync(agent.Id, first.Id, _ct);

        Assert.Empty(restored.Errors);
        var now = restored.Agent!.Settings;
        Assert.Equal(("renamed", "Keep flows accurate.", false), (now.Name, now.Instructions, now.Enabled));
        Assert.Empty(now.Delegates);
        Assert.Equal(3, (await h.Life.VersionsAsync(agent.Id, _ct)).Count);
        Assert.NotEmpty((await h.Life.RestoreAsync(agent.Id, 999, _ct)).Errors);
        Assert.NotEmpty((await h.Life.RestoreAsync(999, first.Id, _ct)).Errors);
    }

    [Fact]
    public async Task GoingBackToAWorkspaceThatIsGoneIsRefusedRatherThanWidened()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.Workspaces.AddAsync("Old", "/code/old", DateTimeOffset.UnixEpoch, _ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Old"]));
        await h.Agents.Agents.UpdateAsync(agent.Id, agent.Settings with { Workspaces = ["Shop"] }, "admin", DateTimeOffset.UtcNow, _ct);
        await h.Agents.Workspaces.RemoveAsync(2, _ct);

        var restored = await h.Life.RestoreAsync(agent.Id, (await h.Life.VersionsAsync(agent.Id, _ct))[^1].Id, _ct);

        Assert.Contains("'Old'", Assert.Single(restored.Errors), StringComparison.Ordinal);
        Assert.Equal(["Shop"], (await h.Agents.Agents.GetAsync(agent.Id, _ct))!.Settings.Workspaces);
    }

    [Fact]
    public async Task TemporaryAgentsWaitTogetherOnceTheirBudgetIsSpent()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto with { DailyTokens = 1000 });
        var first = await h.MadeAsync(_ct);
        await h.WorkAsync(_ct, tokens: 1000);
        // What an agent spent still counts when it is gone.
        await h.Agents.Agents.DeleteAsync(first.Id, _ct);
        var second = await h.MadeAsync(_ct);
        var stays = await h.Agents.AgentAsync(_ct);

        var hold = await h.Readiness.HoldAsync(second, 0, _ct);
        var excluded = await Worker(h).ExcludedAgentsAsync(_ct);

        Assert.Contains("all temporary agents share is spent", hold!.Reason, StringComparison.Ordinal);
        Assert.StartsWith("Shared budget spent until", hold.Brief, StringComparison.Ordinal);
        Assert.Equal([second.Id], excluded);
        Assert.Null(await h.Readiness.HoldAsync(stays, 0, _ct));
        Assert.Equal((1000L, 1000L), await h.Budget.TodayAsync(_ct));

        h.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Null(await h.Readiness.HoldAsync(second, 0, _ct));
        h.Clock.Advance(TimeSpan.FromDays(-1));
        Assert.Empty(await h.Settings.SaveAsync(CreationHarness.Auto with { DailyTokens = 0 }, _ct));
        Assert.Null(await h.Readiness.HoldAsync(second, 0, _ct));
    }

    [Fact]
    public async Task TheWorkerEndsWhatIsOverAlsoWhereAgentsAreSwitchedOff()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto with { Permanent = AgentCreationMode.Ask }, AgentOptions.Defaults() with { PollInterval = TimeSpan.FromMilliseconds(20) });
        await h.MadeAsync(_ct, CreationHarness.Spec(prompt: null));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("stays") with { Lifetime = "permanent" });
        h.Clock.Advance(TimeSpan.FromHours(1));
        using var worker = Worker(h, h.Agents.Options with { Enabled = false });

        await worker.StartAsync(_ct);
        for (var tries = 0; tries < 300 && (await h.Agents.Agents.ListAsync(_ct)).Count + h.Requests.Waiting.Count > 0; tries++)
        {
            await Task.Delay(10, _ct);
        }

        await worker.StopAsync(_ct);
        Assert.Empty(await h.Agents.Agents.ListAsync(_ct));
        Assert.Empty(h.Requests.Waiting);
    }

    [Fact]
    public async Task ATemporaryAgentHasNoJobsAndItsCopyStays()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var agent = await h.MadeAsync(_ct);

        var job = await h.Admin.SaveJobAsync(agent.Id, null, AgentSamples.Job(), _ct);
        var copy = await h.Admin.DuplicateAsync(agent.Id, _ct);

        Assert.Contains("is temporary", Assert.Single(job.Errors), StringComparison.Ordinal);
        Assert.Empty(copy.Errors);
        Assert.Equal(("scan-copy", false, AgentRules.DefaultLimits.DailyTokenBudget), (copy.Agent!.Name, copy.Agent.IsTemporary, copy.Agent.Settings.Limits.DailyTokenBudget));
    }

    [Fact]
    public async Task TheListSaysHowLongATemporaryAgentHas()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        await h.MadeAsync(_ct);

        Assert.Contains("temporary, time starts when its work is done", await h.Agents.Delegation().ListAsync(CreationHarness.Claude, null, null, null, _ct), StringComparison.Ordinal);
        await h.WorkAsync(_ct);
        Assert.Contains("min left", await h.Agents.Delegation().ListAsync(CreationHarness.Claude, null, null, null, _ct), StringComparison.Ordinal);
    }

    private static AgentWorker Worker(CreationHarness h, AgentOptions? options = null) => new(
        h.Agents.Agents, h.Agents.Tasks, h.Agents.Jobs, h.Agents.Queue, h.Agents.Providers, h.Agents.Keys, h.Agents.Health, h.Agents.Executor, h.Agents.Runs, h.Agents.Signal, h.Agents.Config,
        h.Agents.Events, h.Clock, options ?? h.Agents.Options, h.Agents.Workspaces, h.Agents.Trail, NullLogger<AgentWorker>.Instance, h.Readiness, h.Life, h.Requests);
}
