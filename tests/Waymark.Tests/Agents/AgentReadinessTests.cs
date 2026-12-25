using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>Whoever gives an agent work hears at once why it cannot start; the owner reads the same reason on the Agents page, on their own clock.</summary>
public sealed class AgentReadinessTests
{
    private const string BudgetSpent = "Today's token budget is spent (110 / 100): tasks wait until midnight UTC, or until the owner raises the budget on the agent's page.";

    private static readonly AgentToolCaller Client = new("claude-code", null);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AgentSettings WithBudget(long budget) =>
        AgentSamples.Settings(name: "steward", limits: AgentRules.DefaultLimits with { DailyTokenBudget = budget });

    /// <summary>An agent with a budget of 100 whose one task today used 110, cached reads left out.</summary>
    private async Task<AgentDefinition> SpentAgentAsync(AgentHarness h)
    {
        var agent = await h.AgentAsync(_ct, WithBudget(100));
        var task = await h.ClaimedTaskAsync(agent, _ct);
        await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "ok", null, new AgentUsage(90, 20, 5_000, 0), 1, 0, "m"), DateTimeOffset.UtcNow, _ct);
        return agent;
    }

    [Theory]
    [InlineData(100, 99, false)]
    [InlineData(100, 100, true)]
    [InlineData(100, 110, true)]
    [InlineData(0, 5_000_000, false)] // 0 is no budget
    public async Task OnlyASpentBudgetHoldsAReadyAgent(long budget, long tokensToday, bool held)
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct, WithBudget(budget));

        var reason = await h.Readiness.WaitReasonAsync(agent, tokensToday, _ct);

        Assert.Equal(held, reason?.StartsWith("Today's token budget is spent", StringComparison.Ordinal) ?? false);
        Assert.Equal(held, reason is not null);
    }

    [Fact]
    public async Task EveryOtherReasonIsNamed()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);

        Assert.StartsWith("Switched off", await h.Readiness.WaitReasonAsync(agent with { Settings = agent.Settings with { Enabled = false } }, 0, _ct), StringComparison.Ordinal);
        Assert.Equal("The provider 'gone' is not available.", await h.Readiness.WaitReasonAsync(agent with { Settings = agent.Settings with { Provider = "gone" } }, 0, _ct));

        h.Health.ReportFailure("fake", ModelFailure.Unauthorized, null, "The key was refused.");
        Assert.Equal("The key was refused.", await h.Readiness.WaitReasonAsync(agent, 0, _ct));

        h.Health.ReportOk("fake");
        await h.Keys.ClearAsync("fake", "test", _ct);
        Assert.EndsWith("key: add one on the Setup page.", await h.Readiness.WaitReasonAsync(agent, 0, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task GivingWorkToAnAgentWithASpentBudgetSaysSoAtOnceAndKeepsTheTask()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await SpentAgentAsync(h);

        // Asked to wait 45 seconds: it answers at once, since waiting cannot help.
        var text = await h.Delegation().RunAsync(Client, "steward", "Save this decision.", "Shop", null, 45, _ct).WaitAsync(TimeSpan.FromSeconds(20), _ct);

        Assert.Contains("It cannot start now: " + BudgetSpent, text, StringComparison.Ordinal);
        Assert.Contains("Tell the owner this reason", text, StringComparison.Ordinal);
        Assert.DoesNotContain("when the agent is free", text, StringComparison.Ordinal);
        Assert.DoesNotContain("waitSeconds", text, StringComparison.Ordinal);
        var queued = Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(agent.Id, AgentTaskStatus.Queued), _ct));
        Assert.Contains(BudgetSpent, await h.Delegation().StatusAsync(Client, queued.Id, 45, _ct).WaitAsync(TimeSpan.FromSeconds(20), _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RaisingTheBudgetClearsTheReason()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await SpentAgentAsync(h);
        await h.Delegation().RunAsync(Client, "steward", "Save this decision.", "Shop", null, 0, _ct);
        var queued = Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(agent.Id, AgentTaskStatus.Queued), _ct));

        await h.Agents.UpdateAsync(agent.Id, WithBudget(1_000), "owner", DateTimeOffset.UtcNow, _ct);

        Assert.Contains("It starts when the agent is free.", await h.Delegation().StatusAsync(Client, queued.Id, 0, _ct), StringComparison.Ordinal);
        Assert.DoesNotContain("cannot start", await h.Delegation().ListAsync(Client, null, null, null, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheToolAndTheOwnersPagesGiveTheSameReasonEachInItsOwnWords()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await SpentAgentAsync(h);

        Assert.Contains("cannot start work now: " + BudgetSpent, await h.Delegation().ListAsync(Client, null, null, null, _ct), StringComparison.Ordinal);
        var row = Assert.Single(await h.Admin().OverviewAsync(_ct));
        Assert.StartsWith("Today's token budget is spent (110 / 100). Its tasks wait until ", row.Waiting, StringComparison.Ordinal);
        Assert.EndsWith("or until you raise the budget in its settings.", row.Waiting, StringComparison.Ordinal);
        Assert.StartsWith("Budget spent until ", row.Brief, StringComparison.Ordinal);
        Assert.DoesNotContain("the owner", row.Waiting, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASpentBudgetEndsAtMidnightUtcOnTheOwnersClock()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct, WithBudget(100));
        var readiness = new AgentReadiness(h.Providers, h.Keys, h.Health, new KolkataTime());

        Assert.Equal("Budget spent until 05:30", (await readiness.HoldAsync(agent, 100, _ct))!.Brief);
        Assert.Null(await readiness.HoldAsync(agent, 99, _ct));
    }

    private sealed class KolkataTime : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
    }
}
