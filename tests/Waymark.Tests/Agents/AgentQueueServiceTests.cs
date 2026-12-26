using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentQueueServiceTests
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero);

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private sealed record Setup(TestDatabase Db, AgentStore Agents, AgentTaskStore Tasks, AgentRuns Runs, AgentQueueService Queue, List<AgentTaskChanged> Events) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private async Task<Setup> CreateAsync()
    {
        var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var tasks = new AgentTaskStore(db.Connections, db.Writes);
        var workspaces = new InMemoryWorkspaceStore(
            new Workspace(1, "Shop", "/code/shop", true, T1, null),
            new Workspace(2, "Api", "/code/api", true, T1, null),
            new Workspace(3, "Old", "/code/old", false, T1, null));
        var events = new EventBus(NullLogger<EventBus>.Instance);
        var seen = new List<AgentTaskChanged>();
        events.Subscribe<AgentTaskChanged>(change => { seen.Add(change); return ValueTask.CompletedTask; });
        var runs = new AgentRuns();
        var queue = new AgentQueueService(agents, tasks, workspaces, runs, new AgentWorkSignal(), events, new StepClock(T1));
        return new Setup(db, agents, tasks, runs, queue, seen);
    }

    private async Task<long> AgentAsync(Setup s, string name = "curator", IReadOnlyList<string>? workspaces = null, bool enabled = true) =>
        (await s.Agents.CreateAsync(AgentSamples.Settings(name: name, workspaces: workspaces, enabled: enabled), "owner", T1, _ct))!.Id;

    [Fact]
    public async Task AGoodTaskIsQueuedAndAnnounced()
    {
        await using var s = await CreateAsync();
        var agent = await AgentAsync(s);

        var outcome = await s.Queue.EnqueueAsync(new NewAgentTask(agent, "  Refresh flows. ", "shop", AgentTaskSources.Manual, Priority: 500), _ct);

        Assert.True(outcome.Accepted);
        Assert.Equal("Refresh flows.", outcome.Task!.Prompt);
        Assert.Equal("Shop", outcome.Task.Workspace);
        Assert.Equal(AgentQueueService.MaxPriority, outcome.Task.Priority);
        Assert.Equal(outcome.Task.Id, Assert.Single(s.Events).TaskId);
    }

    [Fact]
    public async Task AnEmptyPromptIsRefused()
    {
        await using var s = await CreateAsync();

        var outcome = await s.Queue.EnqueueAsync(new NewAgentTask(await AgentAsync(s), " ", null, AgentTaskSources.Manual), _ct);

        Assert.Equal(EnqueueResult.Invalid, outcome.Result);
        Assert.Null(outcome.Task);
    }

    [Fact]
    public async Task AnUnknownSourceIsRefused()
    {
        await using var s = await CreateAsync();

        var outcome = await s.Queue.EnqueueAsync(new NewAgentTask(await AgentAsync(s), "Do it.", null, "cron"), _ct);

        Assert.Equal(EnqueueResult.Invalid, outcome.Result);
    }

    [Fact]
    public async Task AMissingAgentIsRefused()
    {
        await using var s = await CreateAsync();

        Assert.Equal(EnqueueResult.UnknownAgent, (await s.Queue.EnqueueAsync(new NewAgentTask(99, "Do it.", null, AgentTaskSources.Manual), _ct)).Result);
    }

    [Fact]
    public async Task ASwitchedOffAgentTakesNoWork()
    {
        await using var s = await CreateAsync();

        var outcome = await s.Queue.EnqueueAsync(new NewAgentTask(await AgentAsync(s, enabled: false), "Do it.", null, AgentTaskSources.Manual), _ct);

        Assert.Equal(EnqueueResult.AgentDisabled, outcome.Result);
    }

    [Fact]
    public async Task AWorkspaceOutsideTheAgentsListIsRefused()
    {
        await using var s = await CreateAsync();

        var outcome = await s.Queue.EnqueueAsync(new NewAgentTask(await AgentAsync(s, workspaces: ["Shop"]), "Do it.", "Api", AgentTaskSources.Manual), _ct);

        Assert.Equal(EnqueueResult.WorkspaceNotAllowed, outcome.Result);
        Assert.EndsWith("It works in Shop: name one of those, or leave the workspace out.", outcome.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Nowhere")]
    [InlineData("Old")]
    public async Task AMissingOrSwitchedOffWorkspaceIsRefused(string workspace)
    {
        await using var s = await CreateAsync();

        var outcome = await s.Queue.EnqueueAsync(new NewAgentTask(await AgentAsync(s), "Do it.", workspace, AgentTaskSources.Manual), _ct);

        Assert.Equal(EnqueueResult.Invalid, outcome.Result);
        Assert.Contains(workspace, outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADuplicateIsReportedWithTheWaitingTaskAndNotAnnounced()
    {
        await using var s = await CreateAsync();
        var agent = await AgentAsync(s);
        var first = await s.Queue.EnqueueAsync(new NewAgentTask(agent, "Do it.", null, AgentTaskSources.Schedule, "schedule"), _ct);

        var second = await s.Queue.EnqueueAsync(new NewAgentTask(agent, "Do it.", null, AgentTaskSources.Schedule, "schedule"), _ct);

        Assert.Equal(EnqueueResult.Duplicate, second.Result);
        Assert.Equal(first.Task!.Id, second.Task!.Id);
        Assert.Single(s.Events);
    }

    [Fact]
    public async Task CancelEndsAQueuedTask()
    {
        await using var s = await CreateAsync();
        var queued = await s.Queue.EnqueueAsync(new NewAgentTask(await AgentAsync(s), "Do it.", null, AgentTaskSources.Manual), _ct);

        Assert.True(await s.Queue.CancelAsync(queued.Task!.Id, _ct));

        Assert.Equal(AgentTaskStatus.Cancelled, (await s.Tasks.GetAsync(queued.Task.Id, _ct))!.Status);
        Assert.Equal(AgentTaskStatus.Cancelled, s.Events[^1].Status);
    }

    [Theory]
    [InlineData(true, AgentStopReason.Owner)]
    [InlineData(false, AgentStopReason.Caller)]
    public async Task CancelStopsARunningTaskAndKeepsWhoDidIt(bool byOwner, AgentStopReason reason)
    {
        await using var s = await CreateAsync();
        var queued = await s.Queue.EnqueueAsync(new NewAgentTask(await AgentAsync(s), "Do it.", null, AgentTaskSources.Manual), _ct);
        await s.Tasks.ClaimNextAsync([], T1, _ct);
        using var run = s.Runs.Begin(queued.Task!.Id, queued.Task.AgentId, TimeSpan.FromMinutes(5), _ct);

        Assert.True(byOwner ? (await s.Queue.CancelTreeAsync(queued.Task.Id, _ct)).Cancelled : await s.Queue.CancelAsync(queued.Task.Id, _ct));

        Assert.True(run.Token.IsCancellationRequested);
        Assert.Equal(reason, run.Reason);
    }

    [Fact]
    public async Task CancellingAnEndedTaskDoesNothing()
    {
        await using var s = await CreateAsync();

        Assert.False(await s.Queue.CancelAsync(12345, _ct));
    }
}
