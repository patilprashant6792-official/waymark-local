using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>One change for several agents at once, as the Team page offers it.</summary>
public sealed class AgentAdminManyTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private async Task<AgentDefinition> ReadAsync(AgentHarness h, long id) => (await h.Agents.GetAsync(id, _ct))!;

    [Fact]
    public async Task EveryPickedAgentTakesTheChangeAndKeepsTheRest()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var one = await h.AgentAsync(_ct, AgentSamples.Settings(name: "one"));
        var two = await h.AgentAsync(_ct, AgentSamples.Settings(name: "two"));
        var left = await h.AgentAsync(_ct, AgentSamples.Settings(name: "left-alone"));

        var result = await h.Admin().ChangeManyAsync([one.Id, two.Id, two.Id], new AgentManyChange(Model: "better", DailyTokens: 500_000), _ct);

        Assert.Equal(2, result.Changed);
        Assert.Empty(result.Errors);
        foreach (var id in new[] { one.Id, two.Id })
        {
            var now = await ReadAsync(h, id);
            Assert.Equal(("better", 500_000L, AgentRules.DefaultLimits.MaxTurns), (now.Settings.Model, now.Settings.Limits.DailyTokenBudget, now.Settings.Limits.MaxTurns));
        }

        Assert.Equal("fake-model", (await ReadAsync(h, left.Id)).Settings.Model);
    }

    [Fact]
    public async Task SwitchingCountsOnlyThoseThatWereOtherwise()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var on = await h.AgentAsync(_ct, AgentSamples.Settings(name: "on"));
        var off = await h.AgentAsync(_ct, AgentSamples.Settings(name: "off", enabled: false));

        var result = await h.Admin().ChangeManyAsync([on.Id, off.Id], new AgentManyChange(On: false), _ct);

        Assert.Equal(1, result.Changed);
        Assert.False((await ReadAsync(h, on.Id)).Settings.Enabled);
        Assert.False((await ReadAsync(h, off.Id)).Settings.Enabled);
    }

    [Fact]
    public async Task OneThatIsRefusedIsNamedAndTheOthersStillChange()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var good = await h.AgentAsync(_ct, AgentSamples.Settings(name: "good"));
        var bad = await h.AgentAsync(_ct, AgentSamples.Settings(name: "bad", provider: "gone"));

        var result = await h.Admin().ChangeManyAsync([bad.Id, good.Id], new AgentManyChange(Model: "better"), _ct);

        Assert.Equal(1, result.Changed);
        Assert.StartsWith("bad: ", Assert.Single(result.Errors), StringComparison.Ordinal);
        Assert.Equal("better", (await ReadAsync(h, good.Id)).Settings.Model);
    }

    [Fact]
    public async Task OneDeletedMeanwhileIsPassedOver()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);

        var result = await h.Admin().ChangeManyAsync([404], new AgentManyChange(On: true), _ct);

        Assert.Equal(0, result.Changed);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task NoChangeWritesNothing()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);

        var result = await h.Admin().ChangeManyAsync([agent.Id], new AgentManyChange(On: true, Model: "fake-model"), _ct);

        Assert.Equal(0, result.Changed);
        Assert.Empty(h.Audit.Entries);
    }
}
