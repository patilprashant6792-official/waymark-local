using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Tests.Connectors;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>Creating agents on a real database with a clock the test moves: the services the agents tool and the pages use.</summary>
internal sealed class CreationHarness : IAsyncDisposable
{
    private CreationHarness(AgentHarness agents)
    {
        Agents = agents;
        Connectors = new ConnectorStore(agents.Db.Connections, agents.Db.Writes, new ReversingProtector());
        Store = new AgentRequestStore(agents.Db.Connections, agents.Db.Writes);
        Settings = new AgentCreationSettings(agents.Config, agents.Audit, agents.Events, agents.Signal, Clock, NullLogger<AgentCreationSettings>.Instance);
        Budget = new AgentTemporaryBudget(agents.Agents, Settings, Clock);
        Readiness = new AgentReadiness(agents.Providers, agents.Keys, agents.Health, Clock, Connectors, Budget);
        Planner = new AgentPlanner(agents.Agents, Connectors, agents.Workspaces, new FakeToolRegistry(AgentSamples.Registry), agents.Providers);
        Admin = agents.Admin();
        Life = new AgentLife(agents.Agents, Admin, agents.Audit, agents.Events, agents.Signal, Clock, NullLogger<AgentLife>.Instance);
        Requests = NewRequests();
    }

    public static AgentCreationPolicy Policy { get; } = AgentCreationRules.DefaultPolicy with { Models = ["fake-model", "fake-large"] };

    public static AgentCreationPolicy Auto { get; } = Policy with { Temporary = AgentCreationMode.Auto, Permanent = AgentCreationMode.Auto };

    public static AgentToolCaller Claude { get; } = new("claude", null);

    /// <summary>The agents tool as the MCP server calls it.</summary>
    public Host.Mcp.AgentTools Tool => new(Agents.Delegation(), Requests, new NamedCaller("claude"), new AgentCallerContext());

    public AgentHarness Agents { get; }

    // Whole milliseconds, as the database keeps them.
    public StepClock Clock { get; } = new(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    public ConnectorStore Connectors { get; }

    public AgentRequestStore Store { get; }

    public AgentCreationSettings Settings { get; }

    public AgentTemporaryBudget Budget { get; }

    public AgentReadiness Readiness { get; }

    public AgentPlanner Planner { get; }

    public AgentAdminService Admin { get; }

    public AgentLife Life { get; }

    public AgentRequests Requests { get; }

    public static async Task<CreationHarness> CreateAsync(CancellationToken ct, AgentCreationPolicy? policy = null, AgentOptions? options = null)
    {
        var harness = new CreationHarness(await AgentHarness.CreateAsync(ScriptedProvider.Of(AgentSamples.TextTurn("done")), ct, options: options));
        Assert.Empty(await harness.Settings.SaveAsync(policy ?? Policy, ct));
        return harness;
    }

    /// <summary>The same services as after a restart of Waymark: only the database is left.</summary>
    public AgentRequests NewRequests() => new(
        Agents.Agents, Agents.Tasks, Store, Planner, Settings, Admin, Agents.Delegation(), Agents.Signal, Agents.Audit, Agents.Events, Clock, Agents.Options, NullLogger<AgentRequests>.Instance);

    public static AgentSpec Spec(string name = "scan", string? prompt = "Look at the orders.") => new()
    {
        Name = name, Description = "Scans the shop.", Instructions = "Read and report.", Workspaces = ["Shop"], Prompt = prompt,
    };

    public Task<string> CreateAgentsAsync(CancellationToken ct, params AgentSpec[] specs) => Requests.CreateAsync(Claude, specs, 0, ct);

    /// <summary>One agent, made at once whatever the policy says about asking.</summary>
    public async Task<AgentDefinition> MadeAsync(CancellationToken ct, AgentSpec? spec = null)
    {
        await CreateAgentsAsync(ct, spec ?? Spec());
        if (Requests.Waiting.Count > 0)
        {
            var decided = await Requests.ApproveAsync(Requests.Waiting[^1].Id, null, ct);
            Assert.True(decided.Done, decided.Problem);
        }

        return (await Agents.Agents.ListAsync(ct)).OrderBy(agent => agent.Id).Last();
    }

    /// <summary>Runs the agent's next task to its end at the clock's time, with these tokens.</summary>
    public async Task<AgentTask> WorkAsync(CancellationToken ct, long tokens = 10)
    {
        var task = (await Agents.Tasks.ClaimNextAsync([], Clock.GetUtcNow(), ct))!;
        await Agents.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "Found it.", null, new AgentUsage(tokens, 0, 0, 0), 1, 1, "fake-model", AgentEndReason.Done), Clock.GetUtcNow(), ct);
        return task;
    }

    /// <summary>An agent the owner lets create agents, in the middle of a task, and who it is to the agents tool.</summary>
    public async Task<(AgentDefinition Agent, AgentToolCaller Caller)> MakerAsync(
        CancellationToken ct, IReadOnlyList<string>? tools = null, IReadOnlyList<long>? delegates = null, bool allowed = true, IReadOnlyList<string>? workspaces = null)
    {
        var settings = AgentSamples.Settings(name: "planner", tools: tools ?? ["agents", "code_grep", "code_read"], workspaces: workspaces ?? ["Shop"], delegates: delegates);
        var agent = await Agents.AgentAsync(ct, settings);
        if (allowed)
        {
            Assert.Empty((await Life.SetMayCreateAsync(agent.Id, true, ct)).Errors);
        }

        var task = await Agents.ClaimedTaskAsync(agent, ct);
        var grant = new AgentGrant(
            "g", agent.Id, agent.Name, task.Id, settings.Tools.ToHashSet(StringComparer.Ordinal),
            settings.Workspaces.Count == 0 ? null : settings.Workspaces.ToHashSet(StringComparer.OrdinalIgnoreCase), DateTimeOffset.MaxValue);
        return ((await Agents.Agents.GetAsync(agent.Id, ct))!, new AgentToolCaller(agent.ClientId, grant));
    }

    public async Task<(Connector Connector, AgentDefinition Main)> ConnectedAsync(CancellationToken ct, ConnectorAccess access = ConnectorAccess.Change)
    {
        var connector = (await Connectors.ConnectAsync(ConnectorSamples.Connection(access), "test", Clock.GetUtcNow(), ct))!;
        return (connector, (await Agents.Agents.ListAsync(ct)).Single(agent => agent.ConnectorId == connector.Id && agent.IsConnectorMain));
    }

    public async ValueTask DisposeAsync()
    {
        Requests.Dispose();
        await Agents.DisposeAsync();
    }
}

internal sealed class NamedCaller(string client) : Core.Calls.ICallerContext
{
    public string Client => client;

    public Core.Memory.NoteAuthor AsModelAuthor() => new(Core.Memory.NoteAuthorKind.Agent, client);
}
