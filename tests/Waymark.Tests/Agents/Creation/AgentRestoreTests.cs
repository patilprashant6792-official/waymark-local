using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>Going back to earlier settings never takes back what the owner decided since: the budget and whether the agent asks first.</summary>
public sealed class AgentRestoreTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AVersionFromBeforeKeepLeavesTheBudgetTheOwnerGave()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var agent = await h.MadeAsync(_ct);
        await h.Agents.Agents.UpdateAsync(agent.Id, agent.Settings with { Instructions = "Second." }, "claude", h.Clock.GetUtcNow(), _ct);
        Assert.Empty((await h.Life.KeepAsync(agent.Id, "scan", 50_000, _ct)).Errors);

        var restored = await h.Life.RestoreAsync(agent.Id, (await h.Life.VersionsAsync(agent.Id, _ct))[^1].Id, _ct);

        Assert.Empty(restored.Errors);
        Assert.Equal(("scan", "Read and report.", 50_000L, false), (restored.Agent!.Name, restored.Agent.Settings.Instructions, restored.Agent.Settings.Limits.DailyTokenBudget, restored.Agent.IsTemporary));
    }

    [Fact]
    public async Task KeepingIsAVersionToo()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var agent = await h.MadeAsync(_ct);

        await h.Life.KeepAsync(agent.Id, "scan", 50_000, _ct);

        var versions = await h.Life.VersionsAsync(agent.Id, _ct);
        Assert.Equal([("scan", 50_000L), ("tmp-scan", 0L)], versions.Select(version => (version.Settings.Name, version.Settings.Limits.DailyTokenBudget)));
        // Nothing about how it works differs, so there is nothing to go back to.
        Assert.Contains("Nothing would come back", Assert.Single((await h.Life.RestoreAsync(agent.Id, versions[^1].Id, _ct)).Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AskMeFirstStaysAndTurnsAndTimeComeBack()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var first = AgentSamples.Settings(name: "writer", tools: ["code_read", "file_write"], workspaces: ["Shop"], limits: new AgentLimits(10, 600, 1_000)) with { ApprovalMode = AgentApprovalMode.Auto };
        var agent = await h.Agents.AgentAsync(_ct, first);
        await h.Agents.Agents.UpdateAsync(
            agent.Id, first with { ApprovalMode = AgentApprovalMode.Ask, Instructions = "Second.", Limits = new AgentLimits(20, 900, 2_000) }, "admin", DateTimeOffset.UtcNow, _ct);

        var restored = await h.Life.RestoreAsync(agent.Id, (await h.Life.VersionsAsync(agent.Id, _ct))[^1].Id, _ct);

        Assert.Empty(restored.Errors);
        Assert.Equal((AgentApprovalMode.Ask, first.Instructions, new AgentLimits(10, 600, 2_000)), (restored.Agent!.Settings.ApprovalMode, restored.Agent.Settings.Instructions, restored.Agent.Settings.Limits));
    }

    [Fact]
    public async Task AnAppsAgentKeepsItsBudgetToo()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (_, main) = await h.ConnectedAsync(_ct);
        await h.Agents.Agents.UpdateAsync(main.Id, main.Settings with { Model = "fake-large", Limits = main.Settings.Limits with { DailyTokenBudget = 7_000 } }, "admin", DateTimeOffset.UtcNow, _ct);

        var restored = await h.Life.RestoreAsync(main.Id, (await h.Life.VersionsAsync(main.Id, _ct))[^1].Id, _ct);

        Assert.Empty(restored.Errors);
        Assert.Equal((main.Settings.Model, 7_000L), (restored.Agent!.Settings.Model, restored.Agent.Settings.Limits.DailyTokenBudget));
    }

    [Fact]
    public void OfWaymarksOwnAgentOnlyTheDialsComeBackAndNeverTheConsent()
    {
        var now = AgentSamples.Settings(name: "wm-x", workspaces: ["Api"], limits: new AgentLimits(10, 600, 5)) with { ApprovalMode = AgentApprovalMode.Ask };
        var agent = AgentSamples.Definition(settings: now) with { BuiltIn = new BuiltInAgentInfo("wm-x", 1, false) };
        var was = now with { Model = "old-model", Workspaces = ["Shop"], Instructions = "Old.", ApprovalMode = AgentApprovalMode.Auto, Limits = new AgentLimits(1, 60, 0) };

        var restored = AgentCreationRules.Restored(agent, was);

        Assert.Equal(("old-model", now.Instructions, AgentApprovalMode.Ask, now.Limits), (restored.Model, restored.Instructions, restored.ApprovalMode, restored.Limits));
        Assert.Equal(["Shop"], restored.Workspaces);
        Assert.True(AgentCreationRules.WouldRestore(agent, was));
        Assert.False(AgentCreationRules.WouldRestore(agent, now with { ApprovalMode = AgentApprovalMode.Auto, Instructions = "Old." }));
    }
}
