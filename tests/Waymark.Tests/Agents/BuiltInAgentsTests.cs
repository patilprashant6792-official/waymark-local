using System.Text.Json;
using Waymark.Core.Agents;

namespace Waymark.Tests.Agents;

internal static class BuiltInSamples
{
    public static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    public static readonly string[] Tools = ["agents", "code_grep", "code_read", "memory_recall", "memory_save", "waymark_guide"];

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static BuiltInAgentManifest Agent(
        string id = "wm-memory-steward",
        int version = 1,
        string[]? tools = null,
        string[]? calls = null,
        BuiltInJob[]? jobs = null,
        BuiltInTrigger[]? triggers = null,
        string instructions = "Keep flows and notes current.",
        string approval = "auto",
        int schema = 1) =>
        new(schema, id, version, "Keeps memory current.", "anthropic", "claude-haiku-5-5", instructions, approval,
            tools ?? ["code_read", "memory_recall", "memory_save"], calls ?? [], new BuiltInLimits(20, 600, 500_000), jobs ?? [], triggers ?? []);

    public static BuiltInTeamManifest Team(params string[] ids) => new(1, "Waymark team", "Keeps Waymark's memory current.", ids);

    public static (string, string) File(BuiltInAgentManifest agent) => (agent.Id + ".json", JsonSerializer.Serialize(agent, Json));

    public static (string, string) File(BuiltInTeamManifest team) => ("team.json", JsonSerializer.Serialize(team, Json));

    public static BuiltInCatalog Read(params (string, string)[] files) => BuiltInCatalogReader.Read("test", files, Tools, Now);

    public static BuiltInCatalog Catalog(params BuiltInAgentManifest[] agents) =>
        Read([File(Team([.. agents.Select(agent => agent.Id)])), .. agents.Select(File)]);

    public static AgentDefinition Saved(long id, BuiltInAgentManifest manifest, BuiltInDials? dials = null, IReadOnlyList<long>? delegates = null, int? version = null, bool retired = false) =>
        new(id, BuiltInAgents.ToSettings(manifest, dials ?? BuiltInAgents.DefaultDials(manifest), delegates ?? []), Now, Now, "waymark",
            new BuiltInAgentInfo(manifest.Id, version ?? manifest.Version, retired));
}

public sealed class BuiltInCatalogReaderTests
{
    [Fact]
    public void AValidTeamIsReadInTeamOrder()
    {
        var steward = BuiltInSamples.Agent(jobs: [new BuiltInJob("weekday-pass", "0 9 * * 1-5", null, "Refresh the flows.")],
            triggers: [new BuiltInTrigger(BuiltInTriggerKinds.MemoryRepairs, "Repair {workspace}.", 60)]);
        var planner = BuiltInSamples.Agent("wm-planner", tools: ["agents", "code_read"], calls: ["wm-memory-steward"]);

        var catalog = BuiltInSamples.Read(BuiltInSamples.File(BuiltInSamples.Team("wm-planner", "wm-memory-steward")), BuiltInSamples.File(steward), BuiltInSamples.File(planner));

        Assert.True(catalog.IsValid, string.Join("; ", catalog.Errors));
        Assert.Equal(["wm-planner", "wm-memory-steward"], catalog.Agents.Select(agent => agent.Id));
        Assert.Equal("Waymark team", catalog.Team!.Name);
        Assert.NotNull(catalog.Find("WM-PLANNER"));
    }

    [Fact]
    public void NoFilesIsAnEmptyValidCatalog()
    {
        var catalog = BuiltInSamples.Read();

        Assert.True(catalog.IsValid);
        Assert.Empty(catalog.Agents);
    }

    [Fact]
    public void ANewerSchemaIsRefusedAndNothingLoads()
    {
        var catalog = BuiltInSamples.Catalog(BuiltInSamples.Agent(schema: 2), BuiltInSamples.Agent("wm-cartographer"));

        Assert.False(catalog.IsValid);
        Assert.Empty(catalog.Agents);
        Assert.Contains(catalog.Errors, error => error.Contains("needs a newer Waymark", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnknownPropertyIsAnError()
    {
        var catalog = BuiltInSamples.Read(BuiltInSamples.File(BuiltInSamples.Team("wm-x")),
            ("wm-x.json", "{\"schemaVersion\":1,\"id\":\"wm-x\",\"version\":1,\"description\":\"d\",\"provider\":\"anthropic\",\"model\":\"m\",\"instructions\":\"i\",\"tols\":[]}"));

        Assert.False(catalog.IsValid);
        Assert.Contains(catalog.Errors, error => error.StartsWith("wm-x.json:", StringComparison.Ordinal) && error.Contains("tols", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFileMustBeNamedAfterTheId()
    {
        var agent = BuiltInSamples.Agent();
        var catalog = BuiltInSamples.Read(BuiltInSamples.File(BuiltInSamples.Team(agent.Id)), ("steward.json", BuiltInSamples.File(agent).Item2));

        Assert.Contains(catalog.Errors, error => error.Contains("named after the agent's id", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("memory-steward")]
    [InlineData("wm-Bad Name")]
    public void TheIdMustStartWithThePrefixAndBeAValidName(string id)
    {
        var catalog = BuiltInSamples.Read(BuiltInSamples.File(BuiltInSamples.Team(id)), (id + ".json", BuiltInSamples.File(BuiltInSamples.Agent(id)).Item2));

        Assert.Contains(catalog.Errors, error => error.Contains("must start with wm-", StringComparison.Ordinal));
    }

    [Fact]
    public void ToolsMustExistAndWaymarkGuideIsNeverAllowed()
    {
        var catalog = BuiltInSamples.Catalog(BuiltInSamples.Agent(tools: ["code_read", "no_such_tool", "waymark_guide"]));

        Assert.Contains(catalog.Errors, error => error.Contains("'no_such_tool' is not a tool", StringComparison.Ordinal));
        Assert.Contains(catalog.Errors, error => error.Contains("'waymark_guide' is never given", StringComparison.Ordinal));
    }

    [Fact]
    public void CallsMustNameOtherBuiltInsAndNeedTheAgentsTool()
    {
        var catalog = BuiltInSamples.Catalog(BuiltInSamples.Agent(calls: ["wm-memory-steward", "wm-nobody"]));

        Assert.Contains(catalog.Errors, error => error.Contains("cannot call itself", StringComparison.Ordinal));
        Assert.Contains(catalog.Errors, error => error.Contains("'wm-nobody', which is not one of the built-in agents", StringComparison.Ordinal));
        Assert.Contains(catalog.Errors, error => error.Contains("needs the agents tool", StringComparison.Ordinal));
    }

    [Fact]
    public void JobsFollowTheJobRules()
    {
        var catalog = BuiltInSamples.Catalog(BuiltInSamples.Agent(jobs:
            [new BuiltInJob("busy", "* * * * *", null, "Go."), new BuiltInJob("busy", null, 60, "Go.")]));

        Assert.Contains(catalog.Errors, error => error.Contains("more often than every 5 minutes", StringComparison.Ordinal));
        Assert.Contains(catalog.Errors, error => error.Contains("two jobs are named 'busy'", StringComparison.Ordinal));
    }

    [Fact]
    public void TriggersMustBeKnownOncePerKindWithACooldownInRange()
    {
        var catalog = BuiltInSamples.Catalog(BuiltInSamples.Agent(triggers:
        [
            new BuiltInTrigger("git.push", "Go.", 60),
            new BuiltInTrigger(BuiltInTriggerKinds.IndexCompleted, "Map {workspace}.", 1),
            new BuiltInTrigger(BuiltInTriggerKinds.IndexCompleted, "Again.", 60),
        ]));

        Assert.Contains(catalog.Errors, error => error.Contains("'git.push' is not a trigger", StringComparison.Ordinal));
        Assert.Contains(catalog.Errors, error => error.Contains("cooldownMinutes must be from 5", StringComparison.Ordinal));
        Assert.Contains(catalog.Errors, error => error.Contains("two triggers on index.completed", StringComparison.Ordinal));
    }

    [Fact]
    public void TheTeamFileIsRequiredAndMustListEveryAgentOnce()
    {
        var agent = BuiltInSamples.Agent();
        Assert.Contains(BuiltInSamples.Read(BuiltInSamples.File(agent)).Errors, error => error.Contains("team.json is missing", StringComparison.Ordinal));

        var catalog = BuiltInSamples.Read(BuiltInSamples.File(BuiltInSamples.Team("wm-ghost", "wm-ghost")), BuiltInSamples.File(agent));
        Assert.Contains(catalog.Errors, error => error.Contains("'wm-ghost' has no manifest", StringComparison.Ordinal));
        Assert.Contains(catalog.Errors, error => error.Contains("'wm-memory-steward' has a manifest but is not in the team", StringComparison.Ordinal));
    }

    [Fact]
    public void ApprovalModeMustBeAutoOrAsk()
    {
        Assert.Contains(BuiltInSamples.Catalog(BuiltInSamples.Agent(approval: "sometimes")).Errors, error => error.Contains("approvalMode must be auto or ask", StringComparison.Ordinal));
        Assert.True(BuiltInSamples.Catalog(BuiltInSamples.Agent(approval: "ask")).IsValid);
    }

    [Fact]
    public void TheAgentRulesApplyToo()
    {
        var catalog = BuiltInSamples.Catalog(BuiltInSamples.Agent(instructions: "   "));

        Assert.Contains(catalog.Errors, error => error.Contains("instructions", StringComparison.Ordinal));
    }

    [Fact]
    public void MalformedJsonIsAnErrorNamingTheFile()
    {
        var catalog = BuiltInSamples.Read(BuiltInSamples.File(BuiltInSamples.Team()), ("wm-x.json", "{ not json"));

        Assert.Contains(catalog.Errors, error => error.StartsWith("wm-x.json:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(650, false)]
    [InlineData(600, true)]
    public void TheTimeLimitMustBeWholeMinutes(int seconds, bool valid)
    {
        var catalog = BuiltInSamples.Catalog(BuiltInSamples.Agent() with { Limits = new BuiltInLimits(20, seconds, 500_000) });

        Assert.Equal(valid, catalog.IsValid);
        Assert.Equal(!valid, catalog.Errors.Any(error => error.Contains("whole minutes", StringComparison.Ordinal)));
    }
}

public sealed class BuiltInAgentRulesTests
{
    [Theory]
    [InlineData("wm-memory-steward", true)]
    [InlineData("WM-Planner", true)]
    [InlineData("memory-curator", false)]
    [InlineData(null, false)]
    public void ThePrefixIsReserved(string? name, bool reserved) => Assert.Equal(reserved, BuiltInAgents.IsReservedName(name));

    [Fact]
    public void ANewBuiltInStartsSwitchedOffOnEveryWorkspace()
    {
        var dials = BuiltInAgents.DefaultDials(BuiltInSamples.Agent(approval: "ask"));

        Assert.False(dials.Enabled);
        Assert.Empty(dials.Workspaces);
        Assert.Equal("claude-haiku-5-5", dials.Model);
        Assert.Equal(500_000, dials.DailyTokenBudget);
        Assert.Equal(AgentApprovalMode.Ask, dials.ApprovalMode);
    }

    [Fact]
    public void ToSettingsTakesOwnedFieldsFromTheManifestAndDialsFromTheOwner()
    {
        var dials = new BuiltInDials(true, "claude-sonnet-5-5", 9_000, ["Shop"], AgentApprovalMode.Ask);

        var settings = BuiltInAgents.ToSettings(BuiltInSamples.Agent(tools: ["memory_save", "code_read"]), dials, [7, 3, 7]);

        Assert.Equal("wm-memory-steward", settings.Name);
        Assert.Equal("Keep flows and notes current.", settings.Instructions);
        Assert.Equal(["code_read", "memory_save"], settings.Tools);
        Assert.Equal([3L, 7L], settings.Delegates);
        Assert.Equal(new AgentLimits(20, 600, 9_000), settings.Limits);
        Assert.True(settings.Enabled);
        Assert.Equal("claude-sonnet-5-5", settings.Model);
        Assert.Equal(["Shop"], settings.Workspaces);
    }

    [Fact]
    public void OnlyChangesToTheDialsAreAllowed()
    {
        var current = BuiltInAgents.ToSettings(BuiltInSamples.Agent(), BuiltInAgents.DefaultDials(BuiltInSamples.Agent()), []);
        var dialsOnly = current with { Enabled = true, Model = "other", Workspaces = ["Shop"], ApprovalMode = AgentApprovalMode.Ask, Limits = current.Limits with { DailyTokenBudget = 1 } };
        var owned = current with { Instructions = "Do something else.", Tools = ["code_read"], Limits = current.Limits with { MaxTurns = 99 } };

        Assert.Empty(BuiltInAgents.OwnedChanges(current, dialsOnly));
        Assert.Equal(["instructions", "tools", "max turns"], BuiltInAgents.OwnedChanges(current, owned));
    }

    [Fact]
    public void WhatIsNewsFromItComesWithTheManifest()
    {
        var manifest = BuiltInSamples.Agent() with { News = " News: a broken rule. " };
        var settings = BuiltInAgents.ToSettings(manifest, BuiltInAgents.DefaultDials(manifest), []);

        Assert.Equal("News: a broken rule.", settings.News);
        Assert.Equal(["what it tells you about"], BuiltInAgents.OwnedChanges(settings, settings with { News = "All." }));
        Assert.True(BuiltInSamples.Catalog(manifest).IsValid);
        Assert.False(BuiltInSamples.Catalog(manifest with { News = new string('x', AgentRules.MaxNewsLength + 1) }).IsValid);
        // One saved before there was any gets it with the next start.
        Assert.Equal(BuiltInChange.Update, Assert.Single(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(manifest), [BuiltInSamples.Saved(1, BuiltInSamples.Agent())])).Change);
    }

    [Fact]
    public void ACopyGetsAFreeNameWithoutThePrefix()
    {
        var taken = new HashSet<string> { "memory-steward-copy", "memory-steward-copy-2" };

        Assert.Equal("memory-steward-copy-3", BuiltInAgents.CopyName("wm-memory-steward", taken.Contains));
        Assert.Equal("planner-copy", BuiltInAgents.CopyName("wm-planner", _ => false));
        Assert.True(BuiltInAgents.CopyName("wm-" + new string('a', 38), _ => false).Length <= AgentRules.MaxNameLength);
    }
}

public sealed class BuiltInSyncTests
{
    [Fact]
    public void AMissingBuiltInIsCreated()
    {
        var plan = BuiltInSync.PlanAgents(BuiltInSamples.Catalog(BuiltInSamples.Agent()), []);

        var step = Assert.Single(plan);
        Assert.Equal(BuiltInChange.Create, step.Change);
        Assert.Equal("wm-memory-steward", step.Id);
    }

    [Fact]
    public void AnInvalidCatalogPlansNothing()
    {
        var saved = BuiltInSamples.Saved(1, BuiltInSamples.Agent());

        Assert.Empty(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(BuiltInSamples.Agent(schema: 9)), [saved]));
    }

    [Fact]
    public void AnOwnAgentWithTheSameNameIsAConflict()
    {
        var own = AgentSamples.Definition(4, AgentSamples.Settings("wm-memory-steward"));

        var step = Assert.Single(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(BuiltInSamples.Agent()), [own]));

        Assert.Equal(BuiltInChange.Conflict, step.Change);
        Assert.Contains("Rename it", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSameManifestIsUnchangedWhateverTheDials()
    {
        var manifest = BuiltInSamples.Agent();
        var saved = BuiltInSamples.Saved(1, manifest, new BuiltInDials(true, "claude-opus-5-5", 1, ["Shop"], AgentApprovalMode.Ask));

        Assert.Equal(BuiltInChange.Unchanged, Assert.Single(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(manifest), [saved])).Change);
    }

    [Fact]
    public void ANewVersionOrAnOwnedChangeIsAnUpdate()
    {
        var saved = BuiltInSamples.Saved(1, BuiltInSamples.Agent());

        Assert.Equal(BuiltInChange.Update, Assert.Single(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(BuiltInSamples.Agent(version: 2)), [saved])).Change);
        Assert.Equal(BuiltInChange.Update, Assert.Single(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(BuiltInSamples.Agent(instructions: "New.")), [saved])).Change);
    }

    [Fact]
    public void ChangedCallsAreAnUpdate()
    {
        var steward = BuiltInSamples.Agent();
        var planner = BuiltInSamples.Agent("wm-planner", tools: ["agents", "code_read"], calls: ["wm-memory-steward"]);
        var savedSteward = BuiltInSamples.Saved(1, steward);
        var plannerWithoutCall = BuiltInSamples.Saved(2, planner);
        var plannerWithCall = BuiltInSamples.Saved(2, planner, delegates: [1]);
        var catalog = BuiltInSamples.Catalog(steward, planner);

        Assert.Equal(BuiltInChange.Update, BuiltInSync.PlanAgents(catalog, [savedSteward, plannerWithoutCall]).Single(step => step.Id == "wm-planner").Change);
        Assert.Equal(BuiltInChange.Unchanged, BuiltInSync.PlanAgents(catalog, [savedSteward, plannerWithCall]).Single(step => step.Id == "wm-planner").Change);
    }

    [Fact]
    public void ABuiltInNoLongerShippedIsRetiredOnceAndComesBackAsAnUpdate()
    {
        var gone = BuiltInSamples.Saved(3, BuiltInSamples.Agent("wm-old"));
        var retired = BuiltInSamples.Saved(3, BuiltInSamples.Agent("wm-old"), retired: true);

        Assert.Equal(BuiltInChange.Retire, Assert.Single(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(), [gone])).Change);
        Assert.Empty(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(), [retired]));
        Assert.Equal(BuiltInChange.Update, Assert.Single(BuiltInSync.PlanAgents(BuiltInSamples.Catalog(BuiltInSamples.Agent("wm-old")), [retired])).Change);
    }

    [Fact]
    public void CallsResolveToSavedIdsAndSkipUnknownNames()
    {
        var planner = BuiltInSamples.Agent("wm-planner", calls: ["wm-memory-steward", "wm-later"]);

        Assert.Equal([5L], BuiltInSync.ResolveCalls(planner, name => name == "wm-memory-steward" ? 5 : null));
    }

    [Fact]
    public void JobsAreCreatedUpdatedKeepingTheDialsAndDeletedWhenGone()
    {
        var manifest = BuiltInSamples.Agent(jobs:
        [
            new BuiltInJob("weekday-pass", "0 9 * * 1-5", null, "Refresh the flows."),
            new BuiltInJob("hourly-repairs", null, 60, "Fix repairs.", Enabled: false),
        ]);
        AgentJob Job(long id, AgentJobSettings settings, bool builtIn) => new(id, 1, settings, null, null, BuiltInSamples.Now, BuiltInSamples.Now, "t", builtIn);
        var saved = new[]
        {
            Job(10, AgentSamples.Job("weekday-pass", "0 8 * * 1-5", null, "Asia/Calcutta", "Refresh the flows.", enabled: false), builtIn: true),
            Job(11, AgentSamples.Job("retired-job", null, 30), builtIn: true),
            Job(12, AgentSamples.Job("my-own", null, 30), builtIn: false),
        };

        var plan = BuiltInSync.PlanJobs(manifest, saved, "UTC", BuiltInSamples.Now);

        var update = Assert.Single(plan, step => step.Change == BuiltInJobChange.Update);
        Assert.Equal(10, update.JobId);
        Assert.Equal("0 9 * * 1-5", update.Settings!.Cron);
        Assert.False(update.Settings.Enabled);
        Assert.Equal("Asia/Calcutta", update.Settings.TimeZone);
        var create = Assert.Single(plan, step => step.Change == BuiltInJobChange.Create);
        Assert.Equal("hourly-repairs", create.Settings!.Name);
        Assert.False(create.Settings.Enabled);
        Assert.Equal(11, Assert.Single(plan, step => step.Change == BuiltInJobChange.Delete).JobId);
    }

    [Fact]
    public void AnUnchangedJobPlansNothing()
    {
        var manifest = BuiltInSamples.Agent(jobs: [new BuiltInJob("weekday-pass", "0 9 * * 1-5", null, "Refresh the flows.")]);
        var saved = new AgentJob(10, 1, AgentSamples.Job("weekday-pass", "0 9 * * 1-5", null, "UTC", "Refresh the flows.", enabled: false), null, null, BuiltInSamples.Now, BuiltInSamples.Now, "t", BuiltIn: true);

        Assert.Empty(BuiltInSync.PlanJobs(manifest, [saved], "UTC", BuiltInSamples.Now));
    }
}

public sealed class BuiltInTriggerRulesTests
{
    private static BuiltInTriggerTarget Target(bool enabled = true, string[]? workspaces = null, string on = BuiltInTriggerKinds.MemoryRepairs, int cooldown = 60) =>
        new(1, "wm-memory-steward", enabled, workspaces ?? [], new BuiltInTrigger(on, "Repair the memory of {workspace}.", cooldown));

    private static IReadOnlyList<NewAgentTask> Match(BuiltInTriggerTarget target, DateTimeOffset? last = null) =>
        BuiltInTriggerRules.Match(BuiltInTriggerKinds.MemoryRepairs, "Shop", [target], _ => last, BuiltInSamples.Now);

    [Fact]
    public void AMatchingTriggerQueuesAnEventTaskForTheWorkspace()
    {
        var task = Assert.Single(Match(Target()));

        Assert.Equal(1, task.AgentId);
        Assert.Equal("Repair the memory of Shop.", task.Prompt);
        Assert.Equal("Shop", task.Workspace);
        Assert.Equal(AgentTaskSources.Event, task.Source);
        Assert.Equal(AgentPriorities.Job, task.Priority);
        Assert.Equal("trigger:memory.repairs:shop", task.DedupeKey);
    }

    [Fact]
    public void ASwitchedOffAgentAnotherKindOrAnotherWorkspaceQueueNothing()
    {
        Assert.Empty(Match(Target(enabled: false)));
        Assert.Empty(Match(Target(on: BuiltInTriggerKinds.IndexCompleted)));
        Assert.Empty(Match(Target(workspaces: ["Api"])));
        Assert.Single(Match(Target(workspaces: ["shop"])));
    }

    [Fact]
    public void TheCooldownHoldsUntilItHasPassed()
    {
        Assert.Empty(Match(Target(cooldown: 60), BuiltInSamples.Now.AddMinutes(-59)));
        Assert.Single(Match(Target(cooldown: 60), BuiltInSamples.Now.AddMinutes(-60)));
    }

    [Fact]
    public void CooldownKeysAreCaseInsensitivePerAgentAndWorkspace()
    {
        Assert.Equal(BuiltInTriggerRules.CooldownKey(1, "memory.repairs", "Shop"), BuiltInTriggerRules.CooldownKey(1, "memory.repairs", "SHOP "));
        Assert.NotEqual(BuiltInTriggerRules.CooldownKey(1, "memory.repairs", "Shop"), BuiltInTriggerRules.CooldownKey(2, "memory.repairs", "Shop"));
    }
}
