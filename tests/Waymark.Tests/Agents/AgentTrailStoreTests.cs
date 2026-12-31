using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>The trail in SQLite: every ending gets its number, the owner's place only moves forward, and points survive what they should survive.</summary>
public sealed class AgentTrailStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Visit = TimeSpan.FromMinutes(30);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryWayATaskCanEndGivesItANumber()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var done = await s.RunAsync(T0, _ct);
        var failed = await s.RunAsync(T0, _ct, status: AgentTaskStatus.Failed);
        var (queued, _) = await s.Tasks.EnqueueAsync(s.New(), T0, _ct);
        Assert.True(await s.Tasks.CancelQueuedAsync(queued.Id, T0, _ct));
        var (crashed, _) = await s.Tasks.EnqueueAsync(s.New(), T0, _ct);
        await s.Tasks.ClaimNextAsync([], T0, _ct);
        await s.Tasks.RecoverInterruptedAsync(1, T0, _ct);

        var runs = await s.Trail.ListAsync(0, null, 10, _ct);

        Assert.Equal([done, failed, queued.Id, crashed.Id], runs.Select(run => run.Task.Id));
        Assert.Equal([1L, 2, 3, 4], runs.Select(run => run.No));
    }

    [Fact]
    public async Task WorkThatIsPutBackInTheQueueHasNoNumberYet()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var (task, _) = await s.Tasks.EnqueueAsync(s.New(), T0, _ct);
        await s.Tasks.ClaimNextAsync([], T0, _ct);
        await s.Tasks.RequeueAsync(task.Id, _ct);

        Assert.Empty(await s.Trail.ListAsync(0, null, 10, _ct));
    }

    [Fact]
    public async Task TheOrderIsThatOfTheEndingsWhateverTheClockSays()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var first = await s.RunAsync(T0.AddHours(1), _ct);
        var second = await s.RunAsync(T0, _ct);

        Assert.Equal([first, second], (await s.Trail.ListAsync(0, null, 10, _ct)).Select(run => run.Task.Id));
    }

    [Fact]
    public async Task ANumberIsNeverUsedAgain()
    {
        await using var s = await Setup.CreateAsync(_ct);
        await s.RunAsync(T0, _ct);
        await s.RunAsync(T0, _ct);
        await s.Tasks.PruneAsync(T0.AddDays(1), _ct);
        Assert.Empty(await s.Trail.ListAsync(0, null, 10, _ct));

        await s.RunAsync(T0.AddDays(2), _ct);

        Assert.Equal(3, Assert.Single(await s.Trail.ListAsync(0, null, 10, _ct)).No);
    }

    [Fact]
    public async Task AListIsTheNewestRunsBetweenTwoNumbersInOrder()
    {
        await using var s = await Setup.CreateAsync(_ct);
        for (var i = 0; i < 6; i++)
        {
            await s.RunAsync(T0.AddMinutes(i), _ct);
        }

        Assert.Equal([4L, 5, 6], (await s.Trail.ListAsync(1, null, 3, _ct)).Select(run => run.No));
        Assert.Equal([2L, 3], (await s.Trail.ListAsync(1, 4, 10, _ct)).Select(run => run.No));
    }

    [Fact]
    public async Task AListShowsTheBeginningOfLongTexts()
    {
        await using var s = await Setup.CreateAsync(_ct);
        await s.RunAsync(T0, _ct, summary: new string('a', 9_000), prompt: new string('p', 3_000));

        var run = Assert.Single(await s.Trail.ListAsync(0, null, 10, _ct));

        Assert.Equal((AgentTrailStore.MaxSummaryChars, AgentTrailStore.MaxPromptChars), (run.Task.Summary!.Length, run.Task.Prompt.Length));
    }

    [Fact]
    public async Task TheCountTellsQuietRunsAndAgentsApart()
    {
        await using var s = await Setup.CreateAsync(_ct);
        await s.RunAsync(T0, _ct);
        await s.RunAsync(T0, _ct, report: new AgentReport(true, []));
        var other = (await s.Agents.CreateAsync(AgentSamples.Settings(name: "other"), "test", T0, _ct))!;
        await s.RunAsync(T0, _ct, agentId: other.Id);

        Assert.Equal(new AgentTrailCount(3, 1, 2), await s.Trail.CountAsync(0, _ct));
        Assert.Equal(new AgentTrailCount(1, 0, 1), await s.Trail.CountAsync(2, _ct));
        Assert.Equal(new AgentTrailCount(0, 0, 0), await s.Trail.CountAsync(3, _ct));
    }

    [Fact]
    public async Task AFirstVisitStartsBeforeTheFirstRunOfThatTime()
    {
        await using var s = await Setup.CreateAsync(_ct);
        Assert.Equal(0, await s.Trail.BeforeAsync(T0, _ct));
        await s.RunAsync(T0.AddDays(-2), _ct);
        await s.RunAsync(T0, _ct);

        Assert.Equal(1, await s.Trail.BeforeAsync(T0.AddDays(-1), _ct));
        // Nothing since: everything there is counts as seen.
        Assert.Equal(2, await s.Trail.BeforeAsync(T0.AddDays(1), _ct));
    }

    [Fact]
    public async Task ACardGetsTheLastRunsOfItsAgentOnly()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var other = (await s.Agents.CreateAsync(AgentSamples.Settings(name: "other"), "test", T0, _ct))!;
        await s.RunAsync(T0.AddDays(-3), _ct);
        for (var i = 0; i < 4; i++)
        {
            await s.RunAsync(T0.AddMinutes(i), _ct);
        }

        await s.RunAsync(T0, _ct, agentId: other.Id);

        var runs = await s.Trail.RecentByAgentAsync(T0.AddDays(-1), 3, _ct);

        Assert.Equal([3L, 4, 5], runs.Where(run => run.Task.AgentId == s.Agent.Id).Select(run => run.No));
        Assert.Equal([6L], runs.Where(run => run.Task.AgentId == other.Id).Select(run => run.No));
    }

    [Fact]
    public async Task AnOutlineHasWhatEachLineIsButNotItsText()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var (task, _) = await s.Tasks.EnqueueAsync(s.New(), T0, _ct);
        foreach (var step in new[]
                 {
                     new AgentStep(AgentStepKind.Note, "Started with Anthropic claude-haiku; 12 tools"),
                     new AgentStep(AgentStepKind.ToolCall, "{\"path\":\"secret plans\"}", "code_read"),
                     new AgentStep(AgentStepKind.ToolResult, "the whole file", "code_read", IsError: true),
                     new AgentStep(AgentStepKind.ToolCall, "{\"note\":\"long\",\"action\":\"add_note\"}", "memory_save"),
                     new AgentStep(AgentStepKind.ToolCall, "{\"action\":\"save_feature_map\",\"steps\":\"cut her", "memory_save"),
                 })
        {
            await s.Tasks.AppendStepAsync(task.Id, step, T0, _ct);
        }

        var outline = (await s.Trail.OutlinesAsync([task.Id, 999], _ct))[task.Id].Select(step => step.Step).ToList();

        Assert.StartsWith("Started with ", outline[0].Text, StringComparison.Ordinal);
        Assert.Equal((string.Empty, "code_read"), (outline[1].Text, outline[1].Tool));
        Assert.Equal((string.Empty, true), (outline[2].Text, outline[2].IsError));
        Assert.Equal("{\"action\":\"add_note\"}", outline[3].Text);
        Assert.Contains("save_feature_map", outline[4].Text, StringComparison.Ordinal);
        Assert.Empty(await s.Trail.OutlinesAsync([], _ct));
        Assert.Empty(await s.Trail.ListByTasksAsync([], _ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => s.Trail.OutlinesAsync([.. Enumerable.Range(1, 501).Select(i => (long)i)], _ct));
    }

    [Fact]
    public async Task ThePlaceMovesForwardAndNeverBack()
    {
        await using var s = await Setup.CreateAsync(_ct);
        Assert.Null(await s.Trail.PlaceAsync(_ct));

        Assert.True(await s.Trail.MoveForwardAsync(5, T0, T0 - Visit, _ct));
        Assert.False(await s.Trail.MoveForwardAsync(5, T0.AddMinutes(1), T0 - Visit, _ct));
        Assert.False(await s.Trail.MoveForwardAsync(3, T0.AddMinutes(1), T0 - Visit, _ct));

        Assert.Equal(new AgentTrailPlace(5, T0, null, null), await s.Trail.PlaceAsync(_ct));
    }

    [Fact]
    public async Task MovesOfOneVisitKeepThePlaceBeforeIt()
    {
        await using var s = await Setup.CreateAsync(_ct);
        await MoveAsync(5, T0);
        await MoveAsync(8, T0.AddHours(4));
        await MoveAsync(9, T0.AddHours(4).AddMinutes(20));

        Assert.Equal(new AgentTrailPlace(9, T0.AddHours(4).AddMinutes(20), 5, T0), await s.Trail.PlaceAsync(_ct));

        await MoveAsync(12, T0.AddHours(9));
        Assert.Equal((9L, T0.AddHours(4).AddMinutes(20)), ((await s.Trail.PlaceAsync(_ct))!.PreviousNo!.Value, (await s.Trail.PlaceAsync(_ct))!.PreviousUtc!.Value));

        Task MoveAsync(long no, DateTimeOffset at) => s.Trail.MoveForwardAsync(no, at, at - Visit, _ct);
    }

    [Fact]
    public async Task ThePlaceIsPutBackOnce()
    {
        await using var s = await Setup.CreateAsync(_ct);
        Assert.False(await s.Trail.PutBackAsync(_ct));
        await s.Trail.MoveForwardAsync(5, T0, T0 - Visit, _ct);
        Assert.False(await s.Trail.PutBackAsync(_ct));
        await s.Trail.MoveForwardAsync(8, T0.AddHours(4), T0.AddHours(4) - Visit, _ct);

        Assert.True(await s.Trail.PutBackAsync(_ct));
        Assert.False(await s.Trail.PutBackAsync(_ct));

        Assert.Equal(new AgentTrailPlace(5, T0, null, null), await s.Trail.PlaceAsync(_ct));
    }

    [Fact]
    public async Task ARunThatHadEndedAlreadyIsNotEndedAgain()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var id = await s.RunAsync(T0, _ct);

        Assert.False(await s.Tasks.CompleteAsync(id, Setup.Outcome(AgentTaskStatus.Succeeded, "late", new AgentReport(false, ["Too late."])), T0, _ct));

        Assert.Equal(0, await s.Db.CountAsync("wall_asks", _ct));
    }

    private sealed class Setup : IAsyncDisposable
    {
        private Setup(TestDatabase db, AgentDefinition agent)
        {
            Db = db;
            Agent = agent;
            Agents = new AgentStore(db.Connections, db.Writes);
            Tasks = new AgentTaskStore(db.Connections, db.Writes);
            Trail = new AgentTrailStore(db.Connections, db.Writes);
        }

        public TestDatabase Db { get; }

        public AgentDefinition Agent { get; }

        public AgentStore Agents { get; }

        public AgentTaskStore Tasks { get; }

        public AgentTrailStore Trail { get; }

        public static async Task<Setup> CreateAsync(CancellationToken ct)
        {
            var db = await TestDatabase.CreateAsync(ct);
            return new Setup(db, (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", T0, ct))!);
        }

        public static AgentTaskOutcome Outcome(AgentTaskStatus status, string? summary = "done", AgentReport? report = null) =>
            new(status, summary, null, AgentUsage.Zero, 1, 0, "fake-model", Report: report);

        public NewAgentTask New(long? agentId = null, string? workspace = "Shop", string prompt = "Refresh.") =>
            new(agentId ?? Agent.Id, prompt, workspace, AgentTaskSources.Manual);

        public async Task<long> RunAsync(
            DateTimeOffset endedAt, CancellationToken ct, AgentTaskStatus status = AgentTaskStatus.Succeeded, AgentReport? report = null, long? agentId = null,
            string? workspace = "Shop", string? summary = "done", string prompt = "Refresh.")
        {
            var (task, _) = await Tasks.EnqueueAsync(New(agentId, workspace, prompt), endedAt, ct);
            await Tasks.ClaimNextAsync([], endedAt, ct);
            Assert.True(await Tasks.CompleteAsync(task.Id, Outcome(status, summary, report), endedAt, ct));
            return task.Id;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
