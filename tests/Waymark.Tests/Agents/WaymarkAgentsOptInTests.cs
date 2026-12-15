using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Code;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Host.Ui;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>
/// A workspace decides whether Waymark's own agents work there: off until the owner opts in. The store keeps the choice, the service announces it,
/// and the queue, the executor and the triggers all refuse or skip a workspace that is off. The owner's own agents are not affected.
/// </summary>
public sealed class WaymarkAgentsOptInTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 6, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static async Task<AgentDefinition> BuiltInAsync(AgentHarness h, CancellationToken ct, IReadOnlyList<string>? workspaces = null) =>
        (await h.Agents.SaveBuiltInAsync(null, AgentSamples.Settings(name: "wm-steward", workspaces: workspaces), new BuiltInAgentInfo("wm-steward", 1, false), "waymark", DateTimeOffset.UtcNow, ct))!;

    [Fact]
    public async Task TheMigrationAddsTheColumnOffForEveryWorkspaceAlreadyThere()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new WorkspaceStore(db.Connections, db.Writes);
        await store.AddAsync("alpha", "C:/alpha", Now, _ct);
        await db.UndoWaymarkAgentsMigrationAsync(_ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        var alpha = Assert.Single(await store.ListAsync(_ct));
        Assert.False(alpha.WaymarkAgents);
        Assert.Equal(1, await db.ScalarLongAsync("SELECT COUNT(*) FROM pragma_table_info('workspaces') WHERE name = 'waymark_agents'", _ct));
    }

    [Fact]
    public async Task ANewWorkspaceStartsWithWaymarkAgentsOffAndTheChoiceIsKept()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var store = new WorkspaceStore(db.Connections, db.Writes);
        var added = (await store.AddAsync("alpha", "C:/alpha", Now, _ct))!;

        Assert.False(added.WaymarkAgents);
        Assert.True(await store.SetWaymarkAgentsAsync(added.Id, true, _ct));
        Assert.True((await store.GetByNameAsync("alpha", _ct))!.WaymarkAgents);
        Assert.True(await store.SetWaymarkAgentsAsync(added.Id, false, _ct));
        Assert.False((await store.GetByNameAsync("alpha", _ct))!.WaymarkAgents);
        Assert.False(await store.SetWaymarkAgentsAsync(999, true, _ct));
    }

    [Fact]
    public async Task TheStoredChoiceIsOnlyOnOrOff()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        await db.ExecuteAsync("INSERT INTO workspaces (name, path, enabled, added_utc) VALUES ('x', 'C:/x', 1, '2026-01-01T00:00:00.000Z')", _ct);

        await Assert.ThrowsAnyAsync<Exception>(() => db.ExecuteAsync("UPDATE workspaces SET waymark_agents = 2", _ct));
    }

    [Fact]
    public async Task TheServiceAnnouncesEachChoiceAndRefusesAMissingWorkspace()
    {
        var store = new InMemoryWorkspaceStore(new Workspace(1, "Shop", "/code/shop", true, Now, null));
        var events = new EventBus(NullLogger<EventBus>.Instance);
        var changes = new List<WorkspaceChangeKind>();
        using var subscription = events.Subscribe<WorkspaceChanged>(change =>
        {
            changes.Add(change.Kind);
            return ValueTask.CompletedTask;
        });
        var service = new WorkspaceService(store, events, new WorkspaceOptions(10, 10), TimeProvider.System, NullLogger<WorkspaceService>.Instance);

        Assert.True(await service.SetWaymarkAgentsAsync(1, true, _ct));
        Assert.True(await service.SetWaymarkAgentsAsync(1, false, _ct));
        Assert.False(await service.SetWaymarkAgentsAsync(42, true, _ct));

        Assert.Equal([WorkspaceChangeKind.WaymarkAgentsOn, WorkspaceChangeKind.WaymarkAgentsOff], changes);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void WaymarkAgentsWorkOnlyInAnOpenWorkspaceThatLetsThemIn(bool enabled, bool optedIn, bool expected) =>
        Assert.Equal(expected, BuiltInAgents.WorksIn(new Workspace(1, "Shop", "/code/shop", enabled, Now, null, optedIn)));

    [Fact]
    public void NoWorkspaceLetsNoWaymarkAgentIn() => Assert.False(BuiltInAgents.WorksIn(null));

    [Fact]
    public async Task TheQueueRefusesAWaymarkAgentInAWorkspaceThatIsOff()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var steward = await BuiltInAsync(h, _ct);

        var outcome = await h.Queue.EnqueueAsync(new NewAgentTask(steward.Id, "Repair.", "shop", AgentTaskSources.Manual), _ct);

        Assert.Equal(EnqueueResult.WorkspaceNotAllowed, outcome.Result);
        Assert.Equal(BuiltInAgents.NotAllowedMessage("wm-steward", "Shop"), outcome.Message);
        Assert.Empty(await h.Tasks.ListAsync(new AgentTaskQuery(), _ct));
    }

    [Fact]
    public async Task TheQueueAcceptsAWaymarkAgentOnceTheWorkspaceLetsItIn()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var steward = await BuiltInAsync(h, _ct);
        await h.Workspaces.SetWaymarkAgentsAsync(1, true, _ct);

        var outcome = await h.Queue.EnqueueAsync(new NewAgentTask(steward.Id, "Repair.", "shop", AgentTaskSources.Manual), _ct);

        Assert.True(outcome.Accepted);
        Assert.Equal("Shop", outcome.Task!.Workspace);
    }

    [Fact]
    public async Task AWaymarkAgentsTaskMustNameItsWorkspace()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var steward = await BuiltInAsync(h, _ct);
        await h.Workspaces.SetWaymarkAgentsAsync(1, true, _ct);

        var outcome = await h.Queue.EnqueueAsync(new NewAgentTask(steward.Id, "Repair everything.", null, AgentTaskSources.Manual), _ct);

        Assert.Equal(EnqueueResult.WorkspaceNotAllowed, outcome.Result);
        Assert.Equal(BuiltInAgents.NoWorkspaceMessage("wm-steward"), outcome.Message);
    }

    [Fact]
    public async Task TheOwnersOwnAgentIsNotAffectedByTheSwitch()
    {
        await using var h = await AgentHarness.CreateAsync(ScriptedProvider.Of(), _ct);
        var mine = await h.AgentAsync(_ct);

        Assert.True((await h.Queue.EnqueueAsync(new NewAgentTask(mine.Id, "Read.", "Shop", AgentTaskSources.Manual), _ct)).Accepted);
        Assert.True((await h.Queue.EnqueueAsync(new NewAgentTask(mine.Id, "Read anywhere.", null, AgentTaskSources.Manual), _ct)).Accepted);
    }

    [Fact]
    public async Task ATaskQueuedBeforeTheWorkspaceWasSwitchedOffDoesNotStartThere()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("never"));
        await using var h = await AgentHarness.CreateAsync(provider, _ct);
        var steward = await BuiltInAsync(h, _ct);
        await h.Workspaces.SetWaymarkAgentsAsync(1, true, _ct);
        Assert.True((await h.Queue.EnqueueAsync(new NewAgentTask(steward.Id, "Repair.", "Shop", AgentTaskSources.Manual), _ct)).Accepted);
        await h.Workspaces.SetWaymarkAgentsAsync(1, false, _ct);
        var claimed = (await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!;

        await h.Executor.RunAsync(claimed, _ct);

        var ended = (await h.Tasks.GetAsync(claimed.Id, _ct))!;
        Assert.Equal((AgentTaskStatus.Failed, AgentEndReason.WorkspaceOff), (ended.Status, ended.EndReason));
        Assert.Equal(BuiltInAgents.NotAllowedMessage("wm-steward", "Shop"), ended.Error);
        Assert.Empty(provider.Requests);
        Assert.Equal(0, h.Grants.Count);
    }

    [Fact]
    public async Task ATriggerInAWorkspaceThatIsOffQueuesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct, waymarkAgents: false);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        await b.H.Events.PublishAsync(new MemoryRepairsChanged(1, 3, 1));
        await b.H.Events.PublishAsync(new CodeIndexProgress(1, CodeIndexPhase.Completed, 10, 10, 10, 0));

        Assert.Empty(await b.TasksAsync(ct));
        Assert.Equal(0, await triggers.FireForCurrentStateAsync(ct));
        await triggers.StopAsync(ct);
    }

    [Fact]
    public async Task LettingWaymarkAgentsInDoesAtOnceWhatTheWorkspaceAlreadyCallsFor()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct, waymarkAgents: false);
        await b.H.Workspaces.MarkIndexedAsync(1, DateTimeOffset.UtcNow, ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);
        var service = new WorkspaceService(b.H.Workspaces, b.H.Events, new WorkspaceOptions(10, 10), TimeProvider.System, NullLogger<WorkspaceService>.Instance);

        await service.SetWaymarkAgentsAsync(1, true, ct);

        Assert.Equal(["wm-cartographer", "wm-memory-steward"], (await b.TasksAsync(ct)).Select(task => task.AgentName).Order(StringComparer.Ordinal));
        await triggers.StopAsync(ct);
    }

    [Fact]
    public async Task SwitchingWaymarkAgentsOffWakesNobody()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct, waymarkAgents: true);
        await b.H.Workspaces.MarkIndexedAsync(1, DateTimeOffset.UtcNow, ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        await b.H.Events.PublishAsync(new WorkspaceChanged(1, "Shop", WorkspaceChangeKind.WaymarkAgentsOff));
        await b.H.Events.PublishAsync(new WorkspaceChanged(1, "Shop", WorkspaceChangeKind.Enabled));

        Assert.Empty(await b.TasksAsync(ct));
        await triggers.StopAsync(ct);
    }

    [Fact]
    public void GiveWorkOffersAWaymarkAgentOnlyTheWorkspacesThatLetItIn()
    {
        var steward = new AgentDefinition(1, AgentSamples.Settings(name: "wm-steward"), Now, Now, "waymark", new BuiltInAgentInfo("wm-steward", 1, false));
        var mine = AgentSamples.Definition(2, AgentSamples.Settings(name: "mine", workspaces: ["Shop", "Lab"]));
        IReadOnlyList<Workspace> open =
        [
            new(1, "Shop", "/s", true, Now, null, WaymarkAgents: true),
            new(2, "Lab", "/l", true, Now, null, WaymarkAgents: false),
            new(3, "Api", "/a", true, Now, null, WaymarkAgents: true),
        ];

        Assert.Equal(["Shop", "Api"], AgentsView.GiveWorkspaces(steward, open));
        Assert.Equal(["Shop", "Lab"], AgentsView.GiveWorkspaces(mine, open));
    }

    [Fact]
    public void AWorkspaceListsWaymarkAgentsOnlyWhenItLetsThemIn()
    {
        var steward = new AgentOverviewRow(new AgentDefinition(1, AgentSamples.Settings(name: "wm-steward"), Now, Now, "waymark", new BuiltInAgentInfo("wm-steward", 1, false)), new AgentTaskSummary(1, 0, 0, null, null, 0), null);
        var mine = new AgentOverviewRow(AgentSamples.Definition(2, AgentSamples.Settings(name: "mine")), new AgentTaskSummary(2, 0, 0, null, null, 0), null);

        Assert.Equal(["mine"], AgentsView.AgentsIn(new Workspace(1, "Shop", "/s", true, Now, null), [steward, mine]).Select(row => row.Agent.Name));
        Assert.Equal(["mine", "wm-steward"], AgentsView.AgentsIn(new Workspace(1, "Shop", "/s", true, Now, null, WaymarkAgents: true), [steward, mine]).Select(row => row.Agent.Name));
    }

    [Fact]
    public void AStoppedTaskOffersToLetWaymarkAgentsIn()
    {
        Assert.Equal(AgentEndFix.AllowWorkspace, AgentEndReasons.FixOf(AgentEndReason.WorkspaceOff));
        Assert.Equal("Waymark agents are off in this workspace", AgentEndReasons.Headline(AgentTaskStatus.Failed, AgentEndReason.WorkspaceOff));
        Assert.Equal("Allow Waymark agents there", AgentsView.FixLabel(AgentEndFix.AllowWorkspace));
    }

    private static async Task<BuiltInHarness> TeamAsync(CancellationToken ct, bool waymarkAgents)
    {
        var b = await BuiltInHarness.CreateAsync(ct, waymarkAgents: waymarkAgents);
        b.Write(
            BuiltInHarness.Manifest("wm-cartographer", triggers: [BuiltInHarness.Indexed()]),
            BuiltInHarness.Manifest(triggers: [BuiltInHarness.Repairs()]));
        await b.Sync.SyncAsync(ct);
        foreach (var agent in await b.H.Agents.ListAsync(ct))
        {
            await b.H.Agents.SetEnabledAsync(agent.Id, true, "test", DateTimeOffset.UtcNow, ct);
        }

        return b;
    }
}
