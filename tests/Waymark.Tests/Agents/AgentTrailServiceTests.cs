using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Host.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>Where a visit starts, and what becomes of the owner's answer to a point.</summary>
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

    [Fact]
    public async Task AnAnswerBecomesATaskWithTheAgentsOwnWords()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var point = await PointAsync(h, await h.AgentAsync(_ct));
        var changed = 0;
        using var listening = h.Events.Subscribe<AgentPointsChanged>(_ => { changed++; return ValueTask.CompletedTask; });

        var outcome = await h.TrailService().AnswerAsync(point.Id, "  Call it Shop. ", _ct);

        Assert.True(outcome.Taken, outcome.Message);
        Assert.Contains("Pick a name.", outcome.Task!.Prompt, StringComparison.Ordinal);
        Assert.Contains("The owner answers:\nCall it Shop.\n", outcome.Task.Prompt, StringComparison.Ordinal);
        Assert.Contains($"task #{point.TaskId}", outcome.Task.Prompt, StringComparison.Ordinal);
        Assert.Equal(("Shop", AgentTaskSources.Manual, AgentPriorities.Owner), (outcome.Task.Workspace, outcome.Task.Source, outcome.Task.Priority));
        Assert.Equal(1, changed);
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "agent.point.answered" && entry.Target == "agent:memory-curator");
    }

    [Fact]
    public async Task ASecondAnswerIsToldAboutTheFirst()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var point = await PointAsync(h, await h.AgentAsync(_ct));
        var first = await h.TrailService().AnswerAsync(point.Id, "Shop.", _ct);

        var second = await h.TrailService().AnswerAsync(point.Id, "Store.", _ct);

        Assert.Equal(first.Task!.Id, second.Task!.Id);
        Assert.Contains("answered this already", second.Message, StringComparison.Ordinal);
        Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(OpenOnly: true), _ct));
    }

    [Fact]
    public async Task InAConversationTheAnswerIsItsNextTurn()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("Done.\n\nFor the owner\n- Pick a name.")), _ct);
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings() with { Kind = AgentKind.Conversation });
        await h.Queue.EnqueueAsync(new NewAgentTask(agent.Id, "Look around.", "Shop", AgentTaskSources.Manual), _ct);
        await h.Executor.RunAsync((await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!, _ct);
        var point = Assert.Single(await h.TrailService().OpenPointsAsync(_ct));
        var thread = (await h.Tasks.GetAsync(point.TaskId!.Value, _ct))!.ThreadId;

        var outcome = await h.TrailService().AnswerAsync(point.Id, "Shop.", _ct);

        Assert.Equal((thread, 2), (outcome.Task!.ThreadId, outcome.Task.ThreadTurn));
    }

    [Fact]
    public async Task ABusyConversationIsSaidAndThePointStays()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("For the owner\n- Pick a name.")), _ct);
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings() with { Kind = AgentKind.Conversation });
        await h.Queue.EnqueueAsync(new NewAgentTask(agent.Id, "Look around.", "Shop", AgentTaskSources.Manual), _ct);
        await h.Executor.RunAsync((await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!, _ct);
        var point = Assert.Single(await h.TrailService().OpenPointsAsync(_ct));
        var thread = (await h.Tasks.GetAsync(point.TaskId!.Value, _ct))!.ThreadId;
        await h.Queue.EnqueueAsync(new NewAgentTask(agent.Id, "More.", "Shop", AgentTaskSources.Manual, ThreadId: thread), _ct);

        var outcome = await h.TrailService().AnswerAsync(point.Id, "Shop.", _ct);

        Assert.False(outcome.Taken);
        Assert.Contains("still works on turn", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(AgentPointStatus.Open, (await h.Trail.GetPointAsync(point.Id, _ct))!.Status);
    }

    [Fact]
    public async Task AClosedConversationGivesWayToANewTask()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("For the owner\n- Pick a name.")), _ct);
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings() with { Kind = AgentKind.Conversation });
        await h.Queue.EnqueueAsync(new NewAgentTask(agent.Id, "Look around.", "Shop", AgentTaskSources.Manual), _ct);
        await h.Executor.RunAsync((await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!, _ct);
        var point = Assert.Single(await h.TrailService().OpenPointsAsync(_ct));
        var old = (await h.Tasks.GetAsync(point.TaskId!.Value, _ct))!.ThreadId;
        await h.Tasks.PruneThreadsAsync(DateTimeOffset.UtcNow.AddDays(1), _ct);

        var outcome = await h.TrailService().AnswerAsync(point.Id, "Shop.", _ct);

        Assert.True(outcome.Taken, outcome.Message);
        Assert.Equal(1, outcome.Task!.ThreadTurn);
        Assert.NotEqual(old, outcome.Task.ThreadId);
        Assert.Contains("Pick a name.", outcome.Task.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusalOfTheQueueLeavesThePointOpen()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var agent = await h.AgentAsync(_ct);
        var point = await PointAsync(h, agent);
        await h.Agents.SetEnabledAsync(agent.Id, false, "test", T0, _ct);

        var outcome = await h.TrailService().AnswerAsync(point.Id, "Shop.", _ct);

        Assert.False(outcome.Taken);
        Assert.Contains("switched off", outcome.Message, StringComparison.Ordinal);
        Assert.Single(await h.TrailService().OpenPointsAsync(_ct));
        // The owner can still say it is done.
        Assert.True(await h.TrailService().SettleAsync(point.Id, _ct));
    }

    [Fact]
    public async Task AnAnswerThatDoesNotFitOrSaysNothingIsRefused()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var point = await PointAsync(h, await h.AgentAsync(_ct));

        Assert.Contains("too long", (await h.TrailService().AnswerAsync(point.Id, new string('x', AgentRules.MaxPromptLength), _ct)).Message, StringComparison.Ordinal);
        Assert.False((await h.TrailService().AnswerAsync(point.Id, " \n ", _ct)).Taken);
        Assert.False((await h.TrailService().AnswerAsync(999, "Shop.", _ct)).Taken);
        Assert.Empty(await h.Tasks.ListAsync(new AgentTaskQuery(OpenOnly: true), _ct));
    }

    [Fact]
    public async Task SettlingIsWrittenDownAndCanBeTakenBack()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var point = await PointAsync(h, await h.AgentAsync(_ct));
        var service = h.TrailService();

        Assert.True(await service.SettleAsync(point.Id, _ct));
        Assert.False(await service.SettleAsync(point.Id, _ct));
        Assert.Contains("settled", (await service.AnswerAsync(point.Id, "Shop.", _ct)).Message, StringComparison.Ordinal);
        Assert.True(await service.ReopenAsync(point.Id, _ct));
        Assert.False(await service.ReopenAsync(point.Id, _ct));

        Assert.Equal(1, await service.CountOpenPointsAsync(_ct));
        Assert.Equal(["agent.point.settled", "agent.point.reopened"], h.Audit.Entries.Select(entry => entry.Action));
    }

    private async Task EndAsync(AgentHarness h, AgentDefinition agent, DateTimeOffset at, AgentReport? report = null)
    {
        var (task, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Refresh.", "Shop", AgentTaskSources.Manual), at, _ct);
        await h.Tasks.ClaimNextAsync([], at, _ct);
        await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "done", null, AgentUsage.Zero, 1, 0, "fake-model", Report: report), at, _ct);
    }

    private async Task<AgentPoint> PointAsync(AgentHarness h, AgentDefinition agent)
    {
        await EndAsync(h, agent, T0, new AgentReport(false, ["Pick a name."]));
        return Assert.Single(await h.TrailService().OpenPointsAsync(_ct));
    }
}
