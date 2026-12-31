using Waymark.Core.Agents;

using Waymark.Host.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>Where a visit starts, and what a run is known to have done.</summary>
public sealed class AgentTrailServiceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AFirstVisitStartsADayBack()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        await EndAsync(h, agent, T0.AddDays(-3));
        await EndAsync(h, agent, T0.AddHours(-2));

        var stretch = await h.TrailService(new StepClock(T0)).SinceLastVisitAsync(_ct);

        Assert.Equal((1L, (DateTimeOffset?)null, false), (stretch.From, stretch.FromUtc, stretch.Moved));
        Assert.Equal([2L], stretch.Runs.Select(run => run.No));
    }

    [Fact]
    public async Task AVisitStartsWhereTheLastOneEndedAndStaysThereWhileItLasts()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var clock = new StepClock(T0);
        var service = h.TrailService(clock);
        await EndAsync(h, agent, T0);
        Assert.True(await service.MoveForwardAsync(1, _ct));
        await EndAsync(h, agent, T0.AddHours(3));
        clock.Advance(TimeSpan.FromHours(4));

        var opened = await service.SinceLastVisitAsync(_ct);
        Assert.Equal((1L, T0, false), (opened.From, opened.FromUtc, opened.Moved));
        Assert.Equal([2L], opened.Runs.Select(run => run.No));

        // The end was seen, another page opened, and the owner comes back: the runs are still there.
        await service.MoveForwardAsync(2, _ct);
        clock.Advance(TimeSpan.FromMinutes(10));
        var again = await service.SinceLastVisitAsync(_ct);
        Assert.Equal((1L, true), (again.From, again.Moved));
        Assert.Single(again.Runs);

        // While the page is open its start stays, and what ends joins it.
        await EndAsync(h, agent, T0.AddHours(5));
        Assert.Equal([2L, 3], (await service.RefreshAsync(again, _ct)).Runs.Select(run => run.No));

        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal([3L], (await service.SinceLastVisitAsync(_ct)).Runs.Select(run => run.No));
    }

    [Fact]
    public async Task EarlierRunsComeAStepAtATime()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        for (var i = 0; i < 5; i++)
        {
            await EndAsync(h, agent, T0.AddMinutes(i));
        }

        Assert.Equal([2L, 3], (await h.TrailService().EarlierAsync(4, 2, _ct)).Select(run => run.No));
    }

    [Fact]
    public async Task TodayBeginsAtMidnightByThisComputersClock()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var noon = new DateTimeOffset(new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Local));
        var service = h.TrailService(new StepClock(noon.ToUniversalTime()));
        await EndAsync(h, agent, noon.AddHours(-13).ToUniversalTime());
        Assert.Equal(0, (await service.CountTodayAsync(_ct)).Runs);

        await EndAsync(h, agent, noon.AddHours(-11).ToUniversalTime());
        await EndAsync(h, agent, noon.AddHours(-1).ToUniversalTime());

        Assert.Equal(2, (await service.CountTodayAsync(_ct)).Runs);
    }

    [Fact]
    public async Task TheFactsOfARunComeFromItsTranscript()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.CallTurn(("c1", "code_read", "{}"), ("c2", "memory_save", "{\"action\":\"add_note\"}")), AgentSamples.TextTurn("done")), _ct);
        var task = await h.ClaimedTaskAsync(await h.AgentAsync(_ct), _ct);
        await h.Executor.RunAsync(task, _ct);

        var facts = await h.TrailService().FactsAsync([task.Id, 999], _ct);

        Assert.Equal((2, 0, "1 note saved"), (facts[task.Id].Calls, facts[task.Id].Failed, facts[task.Id].Changes));
        Assert.Equal(2, facts[task.Id].Cairn!.Stones);
        Assert.Null(facts[999].Cairn);
        Assert.Empty(await h.TrailService().FactsAsync([], _ct));
    }

    private async Task EndAsync(AgentHarness h, AgentDefinition agent, DateTimeOffset at, AgentReport? report = null)
    {
        var (task, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Refresh.", "Shop", AgentTaskSources.Manual), at, _ct);
        await h.Tasks.ClaimNextAsync([], at, _ct);
        await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "done", null, AgentUsage.Zero, 1, 0, "fake-model", Report: report), at, _ct);
    }
}
