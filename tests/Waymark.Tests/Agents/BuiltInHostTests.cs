using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Code;
using Waymark.Core.Events;
using Waymark.Core.Tools;
using Waymark.Core.Workspaces;
using Waymark.Host.Agents;
using Waymark.Host.Agents.BuiltIn;
using Waymark.Host.Mcp;
using Waymark.Modules.Code;
using Waymark.Modules.Commands;
using Waymark.Modules.Files;
using Waymark.Modules.NuGet;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

/// <summary>What the triggers read about memory, set by each test.</summary>
internal sealed class FakeTriggerState : IBuiltInTriggerState
{
    public bool Repairs { get; set; } = true;

    public int Flows { get; set; }

    public Task<bool> HasRepairsForAgentsAsync(long workspaceId, CancellationToken ct) => Task.FromResult(Repairs);

    public Task<int> FlowCountAsync(long workspaceId, CancellationToken ct) => Task.FromResult(Flows);
}

/// <summary>The agent harness plus the built-in services, reading their manifests from a temporary folder each test writes.</summary>
internal sealed class BuiltInHarness : IAsyncDisposable
{
    private BuiltInHarness(AgentHarness harness)
    {
        H = harness;
        Folder = Directory.CreateTempSubdirectory("waymark-builtin-").FullName;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [BuiltInAgentCatalogProvider.FolderKey] = Folder }).Build();
        Catalog = new BuiltInAgentCatalogProvider(configuration, new FakeToolRegistry(AgentSamples.Registry), TimeProvider.System, NullLogger<BuiltInAgentCatalogProvider>.Instance);
        Sync = new BuiltInAgentSync(H.Agents, H.Jobs, Catalog, H.Audit, H.Events, TimeProvider.System, NullLogger<BuiltInAgentSync>.Instance);
    }

    public AgentHarness H { get; }

    public string Folder { get; }

    public BuiltInAgentCatalogProvider Catalog { get; }

    public BuiltInAgentSync Sync { get; }

    public FakeTriggerState State { get; } = new();

    /// <summary>The harness's workspace Shop lets Waymark's agents in, as the owner would before the team works there; a test that needs it off switches it.</summary>
    public static async Task<BuiltInHarness> CreateAsync(CancellationToken ct, bool withKey = true, bool waymarkAgents = true)
    {
        var h = await AgentHarness.CreateAsync(new ScriptedProvider(), ct, withKey);
        await h.Workspaces.SetWaymarkAgentsAsync(1, waymarkAgents, ct);
        return new(h);
    }

    /// <summary>A manifest that fits the harness: the fake provider and tools the fake registry has.</summary>
    public static BuiltInAgentManifest Manifest(
        string id = "wm-memory-steward",
        int version = 1,
        string instructions = "Keep flows and notes current.",
        string[]? tools = null,
        string[]? calls = null,
        BuiltInJob[]? jobs = null,
        BuiltInTrigger[]? triggers = null) =>
        BuiltInSamples.Agent(id, version, tools, calls, jobs, triggers, instructions) with { Provider = "fake", Model = "fake-model" };

    public static BuiltInTrigger Repairs(int cooldown = 60) => new(BuiltInTriggerKinds.MemoryRepairs, "Repair the memory of {workspace}.", cooldown);

    public static BuiltInTrigger Indexed() => new(BuiltInTriggerKinds.IndexCompleted, "Map {workspace}.", 1440);

    /// <summary>Replaces the folder's manifests with this team.</summary>
    public void Write(params BuiltInAgentManifest[] agents)
    {
        foreach (var file in Directory.GetFiles(Folder))
        {
            File.Delete(file);
        }

        foreach (var (name, json) in (IEnumerable<(string, string)>)[BuiltInSamples.File(BuiltInSamples.Team([.. agents.Select(agent => agent.Id)])), .. agents.Select(BuiltInSamples.File)])
        {
            File.WriteAllText(Path.Combine(Folder, name), json);
        }
    }

    public async Task<AgentDefinition> BuiltInAsync(string id, CancellationToken ct) =>
        (await H.Agents.ListAsync(ct)).Single(agent => agent.BuiltIn?.Id == id);

    public BuiltInAgentTriggers Triggers(IWorkspaceStore? workspaces = null, AgentOptions? options = null) => new(
        H.Events, H.Agents, H.Queue, workspaces ?? H.Workspaces, State, Catalog, options ?? H.Options, H.Runs, TimeProvider.System, NullLogger<BuiltInAgentTriggers>.Instance);

    public BuiltInTeamService Team(BuiltInAgentTriggers? triggers = null) => new(
        Catalog, Sync, triggers ?? Triggers(), H.Agents, H.Providers, H.Keys, H.Config, H.Audit, H.Events, H.Signal, TimeProvider.System, NullLogger<BuiltInTeamService>.Instance);

    public async Task<IReadOnlyList<AgentTask>> TasksAsync(CancellationToken ct) => await H.Tasks.ListAsync(new AgentTaskQuery(), ct);

    public async ValueTask DisposeAsync()
    {
        await H.DisposeAsync();
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder does no harm.
        }
    }
}

public sealed class BuiltInCatalogProviderTests
{
    /// <summary>
    /// The shipped manifests are edited as data, so this checks what every built-in agent must keep, not which agents there are or how they are
    /// scheduled. Waymark's own rules come first: one refused manifest would keep the whole team out.
    /// </summary>
    [Fact]
    public void TheEmbeddedTeamIsValidAgainstTheRealTools()
    {
        var registry = new ToolRegistry([typeof(WaymarkTools).Assembly, typeof(CodeModule).Assembly, typeof(PackagesModule).Assembly, typeof(FilesModule).Assembly, typeof(CommandsModule).Assembly]);
        var files = BuiltInAgentCatalogProvider.ReadEmbedded(typeof(BuiltInAgentCatalogProvider).Assembly);

        var catalog = BuiltInCatalogReader.Read("embedded", files, [.. registry.Tools.Select(tool => tool.Name)], DateTimeOffset.UtcNow);

        Assert.True(catalog.IsValid, string.Join(" | ", catalog.Errors));
        Assert.NotEmpty(catalog.Agents);
        Assert.Equal(files.Count - 1, catalog.Agents.Count);

        // The Start the team card promises the owner: no file changes, no commands. Change that text before a built-in agent gets such a tool.
        string[] withheld = ["file_", "folder_", "cmd_"];
        Assert.All(catalog.Agents, agent => Assert.DoesNotContain(agent.Tools ?? [], tool => withheld.Any(prefix => tool.StartsWith(prefix, StringComparison.Ordinal))));

        // A shipped job runs once per workspace, so its prompt must say which one.
        Assert.All(catalog.Agents, agent => Assert.All(agent.Jobs ?? [], job => Assert.Contains(BuiltInAgents.WorkspacePlaceholder, job.Prompt, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheFolderOverrideIsReadInsteadOfTheProgram()
    {
        await using var b = await BuiltInHarness.CreateAsync(TestContext.Current.CancellationToken);
        b.Write(BuiltInHarness.Manifest());

        var catalog = b.Catalog.Load();

        Assert.True(catalog.IsValid, string.Join(" | ", catalog.Errors));
        Assert.Equal(b.Folder, catalog.Source);
        Assert.Equal(b.Folder, b.Catalog.Folder);
        Assert.Equal("wm-memory-steward", Assert.Single(catalog.Agents).Id);
        Assert.Same(catalog, b.Catalog.Current);
    }

    [Fact]
    public async Task AMissingFolderOrAnOversizedFileIsAnErrorNotACrash()
    {
        await using var b = await BuiltInHarness.CreateAsync(TestContext.Current.CancellationToken);
        File.WriteAllText(Path.Combine(b.Folder, "wm-big.json"), new string(' ', BuiltInAgentCatalogProvider.MaxFileBytes + 1));

        var oversized = b.Catalog.Load();
        Directory.Delete(b.Folder, recursive: true);
        var missing = b.Catalog.Load();

        Assert.False(oversized.IsValid);
        Assert.Contains(oversized.Errors, error => error.Contains("wm-big.json", StringComparison.Ordinal));
        Assert.False(missing.IsValid);
        Assert.Contains(missing.Errors, error => error.Contains("does not exist", StringComparison.Ordinal));
        Assert.Empty(missing.Agents);
    }
}

public sealed class BuiltInAgentSyncTests
{
    [Fact]
    public async Task TheFirstSyncCreatesTheTeamSwitchedOffAndTheNextChangesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(BuiltInHarness.Manifest(), BuiltInHarness.Manifest("wm-cartographer"));

        var first = await b.Sync.SyncAsync(ct);
        var second = await b.Sync.SyncAsync(ct);

        Assert.Equal(2, first.Created);
        Assert.Empty(first.Problems);
        var steward = await b.BuiltInAsync("wm-memory-steward", ct);
        Assert.False(steward.Settings.Enabled);
        Assert.Equal(new BuiltInAgentInfo("wm-memory-steward", 1, false), steward.BuiltIn);
        Assert.Equal("Keep flows and notes current.", steward.Settings.Instructions);
        Assert.False(second.Changed);
        Assert.Same(second, b.Sync.Last);
        Assert.Single(b.H.Audit.Entries, entry => entry.Action == "agent.builtin.synced");
    }

    [Fact]
    public async Task AnAgentAddedToARunningTeamStartsSwitchedOffAndLeavesTheOthersAsTheyAre()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(BuiltInHarness.Manifest(), BuiltInHarness.Manifest("wm-cartographer"));
        await b.Sync.SyncAsync(ct);
        await b.Team().StartAsync(ct);

        b.Write(BuiltInHarness.Manifest(), BuiltInHarness.Manifest("wm-reviewer"), BuiltInHarness.Manifest("wm-cartographer"));
        var report = await b.Sync.SyncAsync(ct);

        Assert.Empty(report.Problems);
        Assert.Equal((1, 0, 0), (report.Created, report.Updated, report.Retired));
        Assert.False((await b.BuiltInAsync("wm-reviewer", ct)).Settings.Enabled);
        Assert.True((await b.BuiltInAsync("wm-memory-steward", ct)).Settings.Enabled);
        Assert.True((await b.BuiltInAsync("wm-cartographer", ct)).Settings.Enabled);

        var view = await b.Team().GetAsync(ct);
        Assert.Equal(["wm-memory-steward", "wm-reviewer", "wm-cartographer"], view.Agents.Select(agent => agent.Name));
        Assert.False(view.OfferStart);
    }

    [Fact]
    public async Task ANewVersionReplacesWhatTheManifestOwnsAndKeepsTheOwnersDials()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(BuiltInHarness.Manifest());
        await b.Sync.SyncAsync(ct);
        var steward = await b.BuiltInAsync("wm-memory-steward", ct);
        var dialled = await b.H.Admin().SaveAsync(steward.Id, steward.Settings with { Enabled = true, Model = "fake-large", Workspaces = ["Shop"], ApprovalMode = AgentApprovalMode.Ask }, ct);
        Assert.True(dialled.Saved, string.Join(" | ", dialled.Errors));

        b.Write(BuiltInHarness.Manifest(version: 2, instructions: "Repair drift, then confirm notes."));
        var report = await b.Sync.SyncAsync(ct);

        var updated = await b.BuiltInAsync("wm-memory-steward", ct);
        Assert.Equal(1, report.Updated);
        Assert.Equal(steward.Id, updated.Id);
        Assert.Equal("Repair drift, then confirm notes.", updated.Settings.Instructions);
        Assert.Equal(2, updated.BuiltIn!.Version);
        Assert.True(updated.Settings.Enabled);
        Assert.Equal("fake-large", updated.Settings.Model);
        Assert.Equal(["Shop"], updated.Settings.Workspaces);
        Assert.Equal(AgentApprovalMode.Ask, updated.Settings.ApprovalMode);
    }

    [Fact]
    public async Task ABuiltInNoLongerShippedIsSwitchedOffAndRetiredAndCannotBeSwitchedOn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(BuiltInHarness.Manifest(), BuiltInHarness.Manifest("wm-cartographer"));
        await b.Sync.SyncAsync(ct);
        var cartographer = await b.BuiltInAsync("wm-cartographer", ct);
        await b.H.Admin().SetEnabledAsync(cartographer.Id, true, ct);

        b.Write(BuiltInHarness.Manifest());
        var report = await b.Sync.SyncAsync(ct);

        var retired = await b.BuiltInAsync("wm-cartographer", ct);
        Assert.Equal(1, report.Retired);
        Assert.True(retired.BuiltIn!.Retired);
        Assert.False(retired.Settings.Enabled);
        Assert.False(await b.H.Admin().SetEnabledAsync(retired.Id, true, ct));
        Assert.False((await b.H.Admin().SaveAsync(retired.Id, retired.Settings with { Enabled = true }, ct)).Saved);
    }

    [Fact]
    public async Task CallsBetweenBuiltInsResolveToTheirIds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(
            BuiltInHarness.Manifest("wm-planner", tools: ["agents", "code_read"], calls: ["wm-memory-steward"]),
            BuiltInHarness.Manifest());

        await b.Sync.SyncAsync(ct);

        var planner = await b.BuiltInAsync("wm-planner", ct);
        var steward = await b.BuiltInAsync("wm-memory-steward", ct);
        Assert.Equal([steward.Id], planner.Settings.Delegates);
    }

    [Fact]
    public async Task BuiltInJobsFollowTheManifestAndTheOwnersOwnJobsStay()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(BuiltInHarness.Manifest(jobs: [new BuiltInJob("sweep", null, 60, "Sweep the repairs.")]));
        await b.Sync.SyncAsync(ct);
        var steward = await b.BuiltInAsync("wm-memory-steward", ct);
        var admin = b.H.Admin();
        var sweep = Assert.Single(await b.H.Jobs.ListAsync(steward.Id, ct));
        var own = await admin.SaveJobAsync(steward.Id, null, new AgentJobSettings("mine", null, 120, AgentJobRules.DefaultTimeZone, "Check the notes.", null, true), ct);

        Assert.True(sweep.BuiltIn);
        Assert.NotNull(sweep.NextRunUtc);
        Assert.True(own.Saved, string.Join(" | ", own.Errors));
        Assert.False(own.Job!.BuiltIn);

        b.Write(BuiltInHarness.Manifest(version: 2));
        await b.Sync.SyncAsync(ct);

        Assert.Equal("mine", Assert.Single(await b.H.Jobs.ListAsync(steward.Id, ct)).Settings.Name);
    }

    [Fact]
    public async Task AnOwnAgentWithTheNameIsReportedAndLeftAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        var mine = await b.H.AgentAsync(ct, AgentSamples.Settings("wm-memory-steward"));
        b.Write(BuiltInHarness.Manifest());

        var report = await b.Sync.SyncAsync(ct);

        Assert.Contains(report.Problems, problem => problem.Contains("Rename it", StringComparison.Ordinal));
        var agent = Assert.Single(await b.H.Agents.ListAsync(ct));
        Assert.Equal(mine.Id, agent.Id);
        Assert.Null(agent.BuiltIn);
    }

    [Fact]
    public async Task AnInvalidCatalogChangesNothingAndReportsWhy()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(BuiltInHarness.Manifest(tools: ["no_such_tool"]));

        var report = await b.Sync.SyncAsync(ct);

        Assert.NotEmpty(report.Problems);
        Assert.False(report.Changed);
        Assert.Empty(await b.H.Agents.ListAsync(ct));
    }
}

public sealed class BuiltInAdminGuardTests
{
    private static async Task<(BuiltInHarness B, AgentAdminService Admin, AgentDefinition Steward)> SetUpAsync(CancellationToken ct, BuiltInJob[]? jobs = null)
    {
        var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(BuiltInHarness.Manifest(jobs: jobs));
        await b.Sync.SyncAsync(ct);
        return (b, b.H.Admin(), await b.BuiltInAsync("wm-memory-steward", ct));
    }

    [Fact]
    public async Task WhatTheManifestOwnsCannotBeChangedButTheDialsCan()
    {
        var ct = TestContext.Current.CancellationToken;
        var (b, admin, steward) = await SetUpAsync(ct);
        await using var _ = b;

        var owned = await admin.SaveAsync(steward.Id, steward.Settings with { Instructions = "Do something else.", Tools = ["code_read"] }, ct);
        var dials = await admin.SaveAsync(steward.Id, steward.Settings with { Enabled = true, Model = "fake-large" }, ct);

        var error = Assert.Single(owned.Errors);
        Assert.Contains("maintained by Waymark", error, StringComparison.Ordinal);
        Assert.Contains("instructions", error, StringComparison.Ordinal);
        Assert.Contains("tools", error, StringComparison.Ordinal);
        Assert.True(dials.Saved, string.Join(" | ", dials.Errors));
        Assert.Equal(steward.BuiltIn, dials.Agent!.BuiltIn);
        Assert.Equal(steward.Settings.Instructions, (await b.H.Agents.GetAsync(steward.Id, ct))!.Settings.Instructions);
    }

    [Fact]
    public async Task ABuiltInAgentCannotBeDeleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var (b, admin, steward) = await SetUpAsync(ct);
        await using var _ = b;

        Assert.False(await admin.DeleteAsync(steward.Id, ct));
        Assert.NotNull(await b.H.Agents.GetAsync(steward.Id, ct));
    }

    [Theory]
    [InlineData("wm-helper")]
    [InlineData("WM-Helper")]
    public async Task TheBuiltInPrefixIsRefusedForTheOwnersAgents(string name)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        var admin = b.H.Admin();
        var mine = await admin.SaveAsync(null, AgentSamples.Settings("helper", tools: ["code_read"]), ct);

        var created = await admin.SaveAsync(null, AgentSamples.Settings(name, tools: ["code_read"]), ct);
        var renamed = await admin.SaveAsync(mine.Agent!.Id, mine.Agent.Settings with { Name = name }, ct);

        Assert.Contains(created.Errors, error => error.Contains("kept for Waymark's built-in agents", StringComparison.Ordinal));
        Assert.Contains(renamed.Errors, error => error.Contains("kept for Waymark's built-in agents", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOwnAgentAlreadyNamedWithThePrefixCanStillBeSaved()
    {
        var existing = AgentSamples.Definition(5, AgentSamples.Settings("wm-legacy"));

        Assert.Empty(AgentAdminService.BuiltInErrors(existing, existing.Settings with { Description = "Changed." }));
    }

    [Fact]
    public async Task ABuiltInJobCanOnlyBeSwitchedOnOrOff()
    {
        var ct = TestContext.Current.CancellationToken;
        var (b, admin, steward) = await SetUpAsync(ct, [new BuiltInJob("sweep", null, 60, "Sweep the repairs.")]);
        await using var _ = b;
        var job = Assert.Single(await b.H.Jobs.ListAsync(steward.Id, ct));

        var changed = await admin.SaveJobAsync(steward.Id, job.Id, job.Settings with { EveryMinutes = 30 }, ct);
        var deleted = await admin.DeleteJobAsync(job.Id, ct);
        var switchedOff = await admin.SetJobEnabledAsync(job.Id, false, ct);

        Assert.Contains(AgentAdminService.BuiltInJobMessage, changed.Errors);
        Assert.False(deleted);
        Assert.True(switchedOff);
        Assert.False((await b.H.Jobs.GetAsync(job.Id, ct))!.Settings.Enabled);
    }

    [Fact]
    public async Task ADuplicateIsTheOwnersOwnEditableCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        var (b, admin, steward) = await SetUpAsync(ct);
        await using var _ = b;

        var first = await admin.DuplicateAsync(steward.Id, ct);
        var second = await admin.DuplicateAsync(steward.Id, ct);
        var edited = await admin.SaveAsync(first.Agent!.Id, first.Agent.Settings with { Instructions = "My own way." }, ct);

        Assert.True(first.Saved, string.Join(" | ", first.Errors));
        Assert.Equal("memory-steward-copy", first.Agent.Name);
        Assert.Equal("memory-steward-copy-2", second.Agent!.Name);
        Assert.Null(first.Agent.BuiltIn);
        Assert.False(first.Agent.Settings.Enabled);
        Assert.Equal(steward.Settings.Instructions, first.Agent.Settings.Instructions);
        Assert.True(edited.Saved);
        Assert.False((await admin.DuplicateAsync(999, ct)).Saved);
    }
}

public sealed class BuiltInAgentTriggersTests
{
    private static async Task<BuiltInHarness> TeamAsync(CancellationToken ct, bool enabled = true)
    {
        var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(
            BuiltInHarness.Manifest("wm-cartographer", triggers: [BuiltInHarness.Indexed()]),
            BuiltInHarness.Manifest(triggers: [BuiltInHarness.Repairs()]));
        await b.Sync.SyncAsync(ct);
        if (enabled)
        {
            foreach (var agent in await b.H.Agents.ListAsync(ct))
            {
                await b.H.Agents.SetEnabledAsync(agent.Id, true, "test", DateTimeOffset.UtcNow, ct);
            }
        }

        return b;
    }

    [Fact]
    public async Task RepairsQueueOneEventTaskForTheStewardWithinTheCooldown()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        await b.H.Events.PublishAsync(new MemoryRepairsChanged(1, 3, 1));
        await b.H.Events.PublishAsync(new MemoryRepairsChanged(1, 4, 2));

        var task = Assert.Single(await b.TasksAsync(ct));
        Assert.Equal("wm-memory-steward", task.AgentName);
        Assert.Equal(AgentTaskSources.Event, task.Source);
        Assert.Equal("Shop", task.Workspace);
        Assert.Equal("Repair the memory of Shop.", task.Prompt);
        await triggers.StopAsync(ct);
    }

    [Fact]
    public async Task NothingIsQueuedWhenTheOwnerHasNotApprovedRepairsOrTheQueueIsEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        b.State.Repairs = false;
        await b.H.Events.PublishAsync(new MemoryRepairsChanged(1, 3, 1));
        b.State.Repairs = true;
        await b.H.Events.PublishAsync(new MemoryRepairsChanged(1, 0, 2));
        await b.H.Events.PublishAsync(new MemoryRepairsChanged(99, 3, 3));

        Assert.Empty(await b.TasksAsync(ct));
    }

    [Fact]
    public async Task SwitchedOffAgentsOrAgentsThatCannotRunAreNotWoken()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var off = await TeamAsync(ct, enabled: false);
        var offTriggers = off.Triggers();
        await offTriggers.StartAsync(ct);
        await off.H.Events.PublishAsync(new MemoryRepairsChanged(1, 3, 1));

        await using var stopped = await TeamAsync(ct);
        var stoppedTriggers = stopped.Triggers(options: stopped.H.Options with { Enabled = false });
        await stoppedTriggers.StartAsync(ct);
        await stopped.H.Events.PublishAsync(new MemoryRepairsChanged(1, 3, 1));

        Assert.Empty(await off.TasksAsync(ct));
        Assert.Empty(await stopped.TasksAsync(ct));
    }

    [Fact]
    public async Task AFinishedIndexWakesTheCartographerOnlyWhenTheWorkspaceHasNoFlows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);

        b.State.Flows = 4;
        await b.H.Events.PublishAsync(new CodeIndexProgress(1, CodeIndexPhase.Completed, 10, 10, 10, 0));
        b.State.Flows = 0;
        await b.H.Events.PublishAsync(new CodeIndexProgress(1, CodeIndexPhase.Running, 10, 5, 5, 0));
        await b.H.Events.PublishAsync(new CodeIndexProgress(1, CodeIndexPhase.Completed, 10, 10, 10, 0));

        var task = Assert.Single(await b.TasksAsync(ct));
        Assert.Equal("wm-cartographer", task.AgentName);
        Assert.Equal("Map Shop.", task.Prompt);
    }

    [Fact]
    public async Task StoppedTriggersHearNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct);
        var triggers = b.Triggers();
        await triggers.StartAsync(ct);
        await triggers.StopAsync(ct);

        await b.H.Events.PublishAsync(new MemoryRepairsChanged(1, 3, 1));

        Assert.Empty(await b.TasksAsync(ct));
    }

    [Fact]
    public async Task TheCurrentStateFiresEachTriggerOnceForAnIndexedWorkspace()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct);
        var indexed = new InMemoryWorkspaceStore(
            new Workspace(1, "Shop", "/code/shop", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, WaymarkAgents: true),
            new Workspace(2, "Old", "/code/old", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, WaymarkAgents: true));
        var triggers = b.Triggers(indexed);

        var queued = await triggers.FireForCurrentStateAsync(ct);
        var again = await triggers.FireForCurrentStateAsync(ct);

        Assert.Equal(2, queued);
        Assert.Equal(0, again);
        Assert.Equal(["wm-cartographer", "wm-memory-steward"], (await b.TasksAsync(ct)).Select(task => task.AgentName).Order(StringComparer.Ordinal));
    }
}

public sealed class BuiltInTeamServiceTests
{
    private static async Task<BuiltInHarness> TeamAsync(CancellationToken ct, bool withKey = true)
    {
        var b = await BuiltInHarness.CreateAsync(ct, withKey);
        b.Write(BuiltInHarness.Manifest("wm-cartographer", triggers: [BuiltInHarness.Indexed()]), BuiltInHarness.Manifest(triggers: [BuiltInHarness.Repairs()]));
        await b.Sync.SyncAsync(ct);
        return b;
    }

    [Fact]
    public async Task TheCardIsOfferedWhenAKeyIsReadyAndTheTeamIsNotStarted()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct);
        await using var noKey = await TeamAsync(ct, withKey: false);

        var view = await b.Team().GetAsync(ct);
        var withoutKey = await noKey.Team().GetAsync(ct);

        Assert.True(view.OfferStart);
        Assert.Equal("Waymark team", view.Name);
        Assert.True(view.FromFolder);
        Assert.Equal(["wm-cartographer", "wm-memory-steward"], view.Agents.Select(agent => agent.Name));
        Assert.Equal(BuiltInTeamState.NotStarted, view.State);
        Assert.Empty(view.Problems);
        Assert.False(withoutKey.KeyReady);
        Assert.False(withoutKey.OfferStart);
    }

    [Fact]
    public async Task StartingSwitchesTheTeamOnAndWakesItForWhatAlreadyWaits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct);
        var team = b.Team();

        var started = await team.StartAsync(ct);
        var view = await team.GetAsync(ct);

        Assert.Equal(2, started.Enabled);
        Assert.Equal(1, started.Queued);
        Assert.Equal("wm-memory-steward", Assert.Single(await b.TasksAsync(ct)).AgentName);
        Assert.All(view.Agents, agent => Assert.True(agent.Settings.Enabled));
        Assert.Equal(BuiltInTeamState.Started, view.State);
        Assert.False(view.OfferStart);
        Assert.Contains(b.H.Audit.Entries, entry => entry.Action == "agent.builtin.team.started");
    }

    [Fact]
    public async Task DismissingHidesTheCardAndLeavesTheAgentsOff()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await TeamAsync(ct);
        var team = b.Team();

        await team.DismissAsync(ct);
        var view = await team.GetAsync(ct);

        Assert.Equal(BuiltInTeamState.Dismissed, view.State);
        Assert.False(view.OfferStart);
        Assert.All(view.Agents, agent => Assert.False(agent.Settings.Enabled));
        Assert.Empty(await b.TasksAsync(ct));
    }

    [Fact]
    public async Task AnInvalidCatalogShowsItsErrorsAndOffersNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var b = await BuiltInHarness.CreateAsync(ct);
        b.Write(BuiltInHarness.Manifest(tools: ["no_such_tool"]));
        b.Catalog.Load();

        var view = await b.Team().GetAsync(ct);

        Assert.NotEmpty(view.Problems);
        Assert.Empty(view.Agents);
        Assert.False(view.OfferStart);
    }
}
