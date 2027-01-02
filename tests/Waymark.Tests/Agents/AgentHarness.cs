using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;
using Waymark.Data.Stores;
using Waymark.Host.Agents;
using Waymark.Host.Agents.Pricing;
using Waymark.Host.Agents.Wall;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>Everything the executor and the worker need, real where it is cheap (SQLite, grants, runs) and fake at the edges (provider, tools).</summary>
internal sealed class AgentHarness : IAsyncDisposable
{
    private AgentHarness(TestDatabase db, ScriptedProvider provider, AgentOptions options)
    {
        Db = db;
        Provider = provider;
        Options = options;
        Agents = new AgentStore(db.Connections, db.Writes);
        Tasks = new AgentTaskStore(db.Connections, db.Writes);
        Trail = new AgentTrailStore(db.Connections, db.Writes);
        Wall = new WallStore(db.Connections, db.Writes);
        Costs = new AgentCostStore(db.Connections, db.Writes);
        Jobs = new AgentJobStore(db.Connections, db.Writes);
        Config = new ConfigStore(db.Connections, db.Writes, TimeProvider.System);
        Keys = new AgentKeyStore(Config, new EphemeralDataProtectionProvider(), NullLogger<AgentKeyStore>.Instance);
        Providers = new AgentProviders([provider]);
        Health = new AgentProviderHealth(TimeProvider.System);
        Grants = new AgentGrants(TimeProvider.System);
        Events = new EventBus(NullLogger<EventBus>.Instance);
        Factory = new FakeToolHostFactory(Grants);
        Workspaces = new InMemoryWorkspaceStore(new Workspace(1, "Shop", "/code/shop", true, DateTimeOffset.UnixEpoch, null));
        Queue = new AgentQueueService(Agents, Tasks, Workspaces, Runs, Signal, Events, TimeProvider.System, options);
        Executor = new AgentTaskExecutor(
            Agents, Tasks, Providers, Keys, Health, Grants, Factory, Approvals, new FakeToolRegistry(AgentSamples.Registry), Runs, Signal, Events, TimeProvider.System, options,
            Workspaces, Wall, NullLogger<AgentTaskExecutor>.Instance);
    }

    public TestDatabase Db { get; }

    public ScriptedProvider Provider { get; }

    public AgentOptions Options { get; }

    public AgentStore Agents { get; }

    public AgentTaskStore Tasks { get; }

    public AgentTrailStore Trail { get; }

    public WallStore Wall { get; }
    public AgentJobStore Jobs { get; }

    public AgentCostStore Costs { get; }

    public ConfigStore Config { get; }

    public AgentKeyStore Keys { get; }

    public AgentProviders Providers { get; }

    public AgentProviderHealth Health { get; }

    public AgentGrants Grants { get; }

    public EventBus Events { get; }

    public FakeToolHostFactory Factory { get; }

    public FakeApprovalGate Approvals { get; } = new();

    public InMemoryWorkspaceStore Workspaces { get; }

    public AgentRuns Runs { get; } = new();

    public AgentWorkSignal Signal { get; } = new();

    public AgentQueueService Queue { get; }

    public AgentTaskExecutor Executor { get; }

    public static async Task<AgentHarness> CreateAsync(ScriptedProvider provider, CancellationToken ct, bool withKey = true, AgentOptions? options = null)
    {
        var db = await TestDatabase.CreateAsync(ct);
        var harness = new AgentHarness(db, provider, options ?? AgentOptions.Defaults() with { PollInterval = TimeSpan.FromMilliseconds(50) });
        if (withKey)
        {
            await harness.Keys.SetAsync(provider.Id, "test-key-value", "test", ct);
        }

        return harness;
    }

    public AgentWorker Worker() => new(
        Agents, Tasks, Jobs, Queue, Providers, Keys, Health, Executor, Runs, Signal, Config, Events, TimeProvider.System, Options, Workspaces, Wall, NullLogger<AgentWorker>.Instance);

    public AgentTrailService TrailService(TimeProvider? time = null) => new(Trail, time ?? TimeProvider.System);

    public WallService WallService(TimeProvider? time = null) => new(Wall, Agents, Tasks, Queue, Config, Audit, Events, time ?? TimeProvider.System, NullLogger<WallService>.Instance);

    public WallIntake WallIntake(TimeProvider? time = null) => new(Wall, Workspaces, Events, time ?? TimeProvider.System);

    public WallReviewDesk WallDesk(TimeProvider? time = null) => new(Wall, Trail, Agents, Config, Events, time ?? TimeProvider.System, NullLogger<WallReviewDesk>.Instance);

    public WallKeeper WallKeeper(TimeProvider? time = null, AgentOptions? options = null) => new(Wall, Agents, Tasks, Queue, Events, options ?? Options, time ?? TimeProvider.System, NullLogger<WallKeeper>.Instance);

    public AgentDelegationService Delegation(AgentOptions? options = null) =>
        new(Agents, Tasks, Jobs, Queue, Runs, Readiness, Signal, Events, TimeProvider.System, options ?? Options);

    public AgentReadiness Readiness => new(Providers, Keys, Health);

    public FakeAuditStore Audit { get; } = new();

    /// <summary>What the agents cost, with the prices of these sources; without one nothing has a price.</summary>
    public AgentSpending Spending(TimeProvider? time = null, params IModelPriceSource[] sources) =>
        new(Costs, new ModelPriceCatalog(sources, Config, time ?? TimeProvider.System, NullLogger<ModelPriceCatalog>.Instance), Providers, Audit, Events, Options, time ?? TimeProvider.System, NullLogger<AgentSpending>.Instance);

    /// <summary>The executor as Waymark has it, which also keeps what each reply cost.</summary>
    public AgentTaskExecutor PayingExecutor(AgentSpending spending) => new(
        Agents, Tasks, Providers, Keys, Health, Grants, Factory, Approvals, new FakeToolRegistry(AgentSamples.Registry), Runs, Signal, Events, TimeProvider.System, Options,
        Workspaces, Wall, NullLogger<AgentTaskExecutor>.Instance, spending: spending);

    public AgentAdminService Admin(AgentSpending? spending = null) => new(
        Agents, Tasks, Jobs, Queue, Providers, Keys, Health, Readiness,
        new AgentApprovals(Events, Audit, TimeProvider.System, Options, NullLogger<AgentApprovals>.Instance),
        Runs, Signal, new FakeToolRegistry(AgentSamples.Registry), Workspaces, Audit, Events, TimeProvider.System, Options, NullLogger<AgentAdminService>.Instance, spending: spending);

    public async Task<AgentDefinition> AgentAsync(CancellationToken ct, AgentSettings? settings = null) =>
        (await Agents.CreateAsync(settings ?? AgentSamples.Settings(), "test", DateTimeOffset.UtcNow, ct))!;

    /// <summary>Queues a task and claims it, as the worker would before handing it to the executor.</summary>
    public async Task<AgentTask> ClaimedTaskAsync(AgentDefinition agent, CancellationToken ct, string? workspace = "Shop")
    {
        await Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Refresh the flows.", workspace, AgentTaskSources.Manual), DateTimeOffset.UtcNow, ct);
        return (await Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, ct))!;
    }

    public ValueTask DisposeAsync() => Db.DisposeAsync();
}

internal sealed class FakeToolHostFactory(AgentGrants grants) : IAgentToolHostFactory
{
    public FakeToolHost Host { get; set; } = FakeToolHost.With("code_read", "memory_save", "waymark_guide");

    public Exception? FailWith { get; set; }

    /// <summary>The grant the task's bearer value stood for when the host was opened.</summary>
    public AgentGrant? Grant { get; private set; }

    public string? ClientName { get; private set; }

    public Task<IAgentToolHost> ConnectAsync(string bearer, string clientName, CancellationToken ct)
    {
        Grant = grants.Resolve(bearer);
        ClientName = clientName;
        return FailWith is null ? Task.FromResult<IAgentToolHost>(Host) : Task.FromException<IAgentToolHost>(FailWith);
    }
}
