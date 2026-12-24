using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;

namespace Waymark.Tests.Agents;

/// <summary>
/// Waymark's agents work on a schedule in every workspace that lets them in (one task per workspace from a shipped job), and the memory steward
/// wakes when flows or notes are saved, but never from its own saves, nor from those of a running agent that hands over to it itself.
/// </summary>
public sealed class WaymarkAgentScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AgentDefinition BuiltIn(IReadOnlyList<string>? workspaces = null) =>
        new(1, AgentSamples.Settings(name: "wm-cartographer", workspaces: workspaces), Now, Now, "waymark", new BuiltInAgentInfo("wm-cartographer", 2, false));

    private static AgentJob Job(string? workspace = null) =>
        new(9, 1, AgentSamples.Job(name: "map-coverage", cron: null, every: 30, prompt: "Map '{workspace}'.", workspace: workspace), null, Now, Now, Now, "waymark", BuiltIn: workspace is null);

    private static IReadOnlyList<Workspace> Open { get; } =
    [
        new(1, "Shop", "/s", true, Now, null, WaymarkAgents: true),
        new(2, "Lab", "/l", true, Now, null, WaymarkAgents: false),
        new(3, "Api", "/a", true, Now, null, WaymarkAgents: true),
        new(4, "Old", "/o", false, Now, null, WaymarkAgents: true),
    ];

    [Fact]
    public void AShippedJobQueuesOneTaskPerWorkspaceThatLetsWaymarkAgentsIn()
    {
        var tasks = AgentJobRules.TasksOf(Job(), BuiltIn(), Open);

        Assert.Equal(["Api", "Shop"], tasks.Select(task => task.Workspace));
        Assert.Equal(["Map 'Api'.", "Map 'Shop'."], tasks.Select(task => task.Prompt));
        Assert.Equal(["job:9:api", "job:9:shop"], tasks.Select(task => task.DedupeKey));
        Assert.All(tasks, task => Assert.Equal((AgentTaskSources.Schedule, (long?)9, AgentPriorities.Job), (task.Source, task.JobId, task.Priority)));
    }

    [Fact]
    public void TheAgentsOwnWorkspaceListNarrowsTheFanOut() =>
        Assert.Equal(["Shop"], AgentJobRules.TasksOf(Job(), BuiltIn(workspaces: ["Shop", "Lab"]), Open).Select(task => task.Workspace));

    [Fact]
    public void NoWorkspaceLettingThemInQueuesNothing() =>
        Assert.Empty(AgentJobRules.TasksOf(Job(), BuiltIn(), [new Workspace(2, "Lab", "/l", true, Now, null)]));

    [Fact]
    public void AJobThatNamesItsWorkspaceQueuesOneTaskAsItIs()
    {
        var task = Assert.Single(AgentJobRules.TasksOf(Job("Lab"), BuiltIn(), Open));

        Assert.Equal(("Lab", "Map '{workspace}'.", "job:9"), (task.Workspace, task.Prompt, task.DedupeKey));
    }

    [Fact]
    public void TheOwnersAgentJobIsNeverFannedOut()
    {
        var mine = AgentSamples.Definition(5, AgentSamples.Settings(name: "mine"));

        var task = Assert.Single(AgentJobRules.TasksOf(Job() with { AgentId = 5 }, mine, Open));

        Assert.Null(task.Workspace);
    }

    [Fact]
    public async Task TheWorkerQueuesAShippedJobInEachOptedInWorkspace()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        await h.Workspaces.SetWaymarkAgentsAsync(1, true, _ct);
        var api = (await h.Workspaces.AddAsync("Api", "/code/api", DateTimeOffset.UtcNow, _ct))!;
        await h.Workspaces.SetWaymarkAgentsAsync(api.Id, true, _ct);
        await h.Workspaces.AddAsync("Lab", "/code/lab", DateTimeOffset.UtcNow, _ct);
        var agent = (await h.Agents.SaveBuiltInAsync(null, AgentSamples.Settings(name: "wm-cartographer"), new BuiltInAgentInfo("wm-cartographer", 2, false), "waymark", DateTimeOffset.UtcNow, _ct))!;
        await h.Jobs.CreateBuiltInAsync(agent.Id, AgentSamples.Job(name: "map-coverage", cron: null, every: 30, prompt: "Map '{workspace}'."), DateTimeOffset.UtcNow.AddMinutes(-1), "waymark", DateTimeOffset.UtcNow, _ct);

        var queued = await h.Worker().QueueDueJobsAsync(_ct);
        var again = await h.Worker().QueueDueJobsAsync(_ct);

        Assert.Equal(2, queued);
        Assert.Equal(0, again);
        Assert.Equal(["Api", "Shop"], (await h.Tasks.ListAsync(new AgentTaskQuery(), _ct)).Select(task => task.Workspace).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SavedMemoryWakesTheStewardOnceWithinItsCooldown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await StewardAsync(ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        await b.H.Events.PublishAsync(new FeatureMapsChanged(1));
        await b.H.Events.PublishAsync(new NoteChanged(1, 5, NoteChange.Saved));

        var task = Assert.Single(await b.TasksAsync(ct));
        Assert.Equal(("wm-memory-steward", "Shop", "Spread what is new in Shop."), (task.AgentName, task.Workspace, task.Prompt));
        await triggers.StopAsync(ct);
    }

    [Fact]
    public async Task TheStewardsOwnSavesDoNotWakeIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await StewardAsync(ct);
        var steward = await b.BuiltInAsync("wm-memory-steward", ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        // While it runs, every save it makes is its own: none of them wakes it again.
        using (b.H.Runs.Begin(4242, steward.Id, TimeSpan.FromMinutes(5), CancellationToken.None))
        {
            await b.H.Events.PublishAsync(new FeatureMapsChanged(1));
            await b.H.Events.PublishAsync(new NoteChanged(1, 5, NoteChange.Saved));
        }

        Assert.Empty(await b.TasksAsync(ct));
        await triggers.StopAsync(ct);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task SavesOfARunningAgentWakeTheStewardOnlyWhenItDoesNotHandOverItself(bool mayCallTheSteward, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(
            BuiltInHarness.Manifest("wm-cartographer", tools: ["agents", "code_read"], calls: mayCallTheSteward ? ["wm-memory-steward"] : []),
            BuiltInHarness.Manifest(triggers: [new BuiltInTrigger(BuiltInTriggerKinds.MemorySaved, "Spread what is new in {workspace}.", 30)]));
        await b.Sync.SyncAsync(ct);
        await b.Team().StartAsync(ct);
        var cartographer = await b.BuiltInAsync("wm-cartographer", ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        using (b.H.Runs.Begin(4242, cartographer.Id, TimeSpan.FromMinutes(5), CancellationToken.None))
        {
            await b.H.Events.PublishAsync(new FeatureMapsChanged(1));
        }

        Assert.Equal(expected, (await b.TasksAsync(ct)).Count);
        await triggers.StopAsync(ct);
    }

    [Fact]
    public async Task SavedMemoryInAWorkspaceThatIsOffWakesNobody()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await StewardAsync(ct, waymarkAgents: false);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        await b.H.Events.PublishAsync(new FeatureMapsChanged(1));

        Assert.Empty(await b.TasksAsync(ct));
        await triggers.StopAsync(ct);
    }

    [Fact]
    public void TheMemorySavedTriggerReadsInWords()
    {
        var trigger = new BuiltInTrigger(BuiltInTriggerKinds.MemorySaved, "x", 30);

        Assert.Equal("Memory saved", Waymark.Host.Ui.AgentsView.TriggerLabel(trigger.On));
        Assert.StartsWith("Flows or notes changed in a workspace", Waymark.Host.Ui.AgentsView.TriggerTitle(trigger), StringComparison.Ordinal);
        Assert.Contains(BuiltInTriggerKinds.MemorySaved, BuiltInTriggerKinds.All);
    }

    private static async Task<BuiltInHarness> StewardAsync(CancellationToken ct, bool waymarkAgents = true)
    {
        var b = await BuiltInHarness.CreateAsync(ct, waymarkAgents: waymarkAgents);
        b.Write(BuiltInHarness.Manifest(triggers: [new BuiltInTrigger(BuiltInTriggerKinds.MemorySaved, "Spread what is new in {workspace}.", 30)]));
        await b.Sync.SyncAsync(ct);
        foreach (var agent in await b.H.Agents.ListAsync(ct))
        {
            await b.H.Agents.SetEnabledAsync(agent.Id, true, "test", DateTimeOffset.UtcNow, ct);
        }

        return b;
    }
}
