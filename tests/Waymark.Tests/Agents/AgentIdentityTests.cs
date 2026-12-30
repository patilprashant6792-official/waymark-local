using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>Whose task or conversation it is goes by the agent's number: a new name changes nothing, and a new agent of an old name inherits nothing.</summary>
public sealed class AgentIdentityTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private async Task<(CreationHarness H, AgentDefinition Planner, AgentToolCaller Caller, AgentTask Asked)> AskedAsync()
    {
        var h = await CreationHarness.CreateAsync(_ct);
        var reviewer = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer") with { Kind = AgentKind.Conversation });
        var (planner, caller) = await h.MakerAsync(_ct, delegates: [reviewer.Id]);
        await h.Agents.Delegation().RunAsync(caller, "reviewer", "Look at the orders.", null, null, null, _ct);
        await h.WorkAsync(_ct);
        return (h, planner, caller, Assert.Single(await h.Agents.Tasks.ListAsync(new AgentTaskQuery(reviewer.Id), _ct)));
    }

    [Fact]
    public async Task ARenamedAgentGoesOnWithItsConversationsAndTasks()
    {
        var (h, planner, caller, asked) = await AskedAsync();
        await using var _ = h;
        await h.Agents.Agents.UpdateAsync(planner.Id, planner.Settings with { Name = "lead" }, "admin", DateTimeOffset.UtcNow, _ct);
        var renamed = new AgentToolCaller("agent:lead", caller.Grant! with { AgentName = "lead" });
        var delegation = h.Agents.Delegation();

        Assert.Contains("Look at the orders.", await delegation.ConversationAsync(renamed, asked.ThreadId!.Value, _ct), StringComparison.Ordinal);
        Assert.Contains($"#{asked.Id}", await delegation.StatusAsync(renamed, asked.Id, 0, _ct), StringComparison.Ordinal);
        Assert.Contains($"#{asked.Id}", await delegation.TasksAsync(renamed, null, null, null, null, _ct), StringComparison.Ordinal);
        await delegation.AskAsync(renamed, asked.ThreadId, null, "And the invoices?", null, null, _ct);
        var second = (await h.Agents.Tasks.ListAsync(new AgentTaskQuery(ThreadId: asked.ThreadId), _ct))[0];
        Assert.Equal((2, "agent:lead", planner.Id), (second.ThreadTurn, second.RequestedBy, second.RequestedByAgentId));
    }

    [Fact]
    public async Task ANewAgentOfAnOldNameInheritsNothing()
    {
        var (h, planner, _, asked) = await AskedAsync();
        await using var _1 = h;
        await h.Agents.Agents.DeleteAsync(planner.Id, _ct);
        var (again, caller) = await h.MakerAsync(_ct, delegates: planner.Settings.Delegates);
        var delegation = h.Agents.Delegation();
        Assert.Equal((planner.Name, true), (again.Name, again.Id != planner.Id));

        await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.ConversationAsync(caller, asked.ThreadId!.Value, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.AskAsync(caller, asked.ThreadId, null, "More.", null, null, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.StatusAsync(caller, asked.Id, 0, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => delegation.CancelAsync(caller, asked.Id, _ct));
        Assert.DoesNotContain($"#{asked.Id}", await delegation.TasksAsync(caller, null, null, null, null, _ct), StringComparison.Ordinal);
        // The owner's client still sees all of it.
        Assert.Contains("Look at the orders.", await delegation.ConversationAsync(CreationHarness.Claude, asked.ThreadId!.Value, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKeptAgentStillOwnsWhatItAskedFor()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer") with { Kind = AgentKind.Conversation });
        var agent = await h.MadeAsync(_ct, CreationHarness.Spec() with { MayCall = ["reviewer"] });
        var own = (await h.Agents.Tasks.ClaimNextAsync([], h.Clock.GetUtcNow(), _ct))!;
        var (_, grant) = h.Agents.Grants.Issue(agent.Id, agent.Name, own.Id, agent.Settings.Tools, agent.Settings.Workspaces, TimeSpan.FromMinutes(5));
        await h.Agents.Delegation().RunAsync(new AgentToolCaller(agent.ClientId, grant), "reviewer", "Look.", null, null, null, _ct);
        var thread = (await h.Agents.Tasks.ListAsync(new AgentTaskQuery(RequestedByAgentId: agent.Id), _ct)).Single().ThreadId!.Value;

        Assert.Empty((await h.Life.KeepAsync(agent.Id, "scan", 1_000, _ct)).Errors);

        Assert.Contains("Look.", await h.Agents.Delegation().ConversationAsync(new AgentToolCaller("agent:scan", grant with { AgentName = "scan" }), thread, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkFromBeforeIsGivenToTheAgentThatAskedForIt()
    {
        await using var db = await TestDatabase.CreateAsync(_ct);
        var agents = new AgentStore(db.Connections, db.Writes);
        var born = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        var planner = (await agents.CreateAsync(AgentSamples.Settings(name: "planner"), "test", born, _ct))!;
        var reviewer = (await agents.CreateAsync(AgentSamples.Settings(name: "reviewer"), "test", born, _ct))!;
        await db.UndoAgentIdentityMigrationAsync(_ct);
        const string Task = "INSERT INTO agent_tasks (id, agent_id, prompt, source, status, created_utc, parent_task_id, requested_by, thread_id, thread_turn) VALUES ";
        await db.ExecuteAsync(
            "INSERT INTO agent_threads (id, agent_id, opened_by, turns, created_utc, last_used_utc) VALUES " +
            $"(1, {reviewer.Id}, 'agent:old-name', 1, '2026-12-03T00:00:00.000Z', '2026-12-03T00:00:00.000Z'), " +
            $"(2, {reviewer.Id}, 'agent:planner', 1, '2026-12-01T00:00:00.000Z', '2026-12-01T00:00:00.000Z'), " +
            $"(3, {reviewer.Id}, 'claude', 1, '2026-12-03T00:00:00.000Z', '2026-12-03T00:00:00.000Z'); " +
            Task + $"(10, {planner.Id}, 'own', 'manual', 'succeeded', '2026-12-03T00:00:00.000Z', NULL, NULL, NULL, 0), " +
            // Renamed since: the task that handed it on still says who it was.
            $"(11, {reviewer.Id}, 'handed on', 'agent', 'succeeded', '2026-12-03T00:00:00.000Z', 10, 'agent:old-name', 1, 1), " +
            // From an earlier planner, before this one existed, and its task is gone.
            $"(12, {reviewer.Id}, 'earlier', 'agent', 'succeeded', '2026-12-01T00:00:00.000Z', 900, 'agent:planner', 2, 1), " +
            $"(13, {reviewer.Id}, 'later', 'agent', 'succeeded', '2026-12-04T00:00:00.000Z', 901, 'agent:planner', NULL, 0), " +
            $"(14, {reviewer.Id}, 'client', 'api', 'succeeded', '2026-12-03T00:00:00.000Z', NULL, 'claude', 3, 1)",
            _ct);

        await db.CreateMigrator().MigrateAsync(_ct);

        var tasks = new AgentTaskStore(db.Connections, db.Writes);
        long? OwnerOf(AgentTask? task) => task!.RequestedByAgentId;
        Assert.Equal([planner.Id, null, planner.Id, null], [OwnerOf(await tasks.GetAsync(11, _ct)), OwnerOf(await tasks.GetAsync(12, _ct)), OwnerOf(await tasks.GetAsync(13, _ct)), OwnerOf(await tasks.GetAsync(14, _ct))]);
        Assert.Equal([planner.Id, null, null], [(await tasks.GetThreadAsync(1, _ct))!.OpenedByAgentId, (await tasks.GetThreadAsync(2, _ct))!.OpenedByAgentId, (await tasks.GetThreadAsync(3, _ct))!.OpenedByAgentId]);
    }
}
