using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>What a described agent becomes, and everything that is refused before the owner is asked.</summary>
public sealed class AgentPlannerTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private async Task<AgentPlan> PlanAsync(CreationHarness h, AgentSpec spec, AgentDefinition? maker = null, AgentGrant? grant = null)
    {
        var result = await h.Planner.PlanCreateAsync(spec, CreationHarness.Policy, maker, grant, _ct);
        Assert.True(result.Plan is not null, string.Join(" ", result.Errors));
        Assert.Empty(result.Errors);
        return result.Plan;
    }

    private async Task<string> RefusedAsync(CreationHarness h, AgentSpec spec, AgentDefinition? maker = null, AgentGrant? grant = null)
    {
        var result = await h.Planner.PlanCreateAsync(spec, CreationHarness.Policy, maker, grant, _ct);
        Assert.Null(result.Plan);
        return string.Join(" ", result.Errors);
    }

    [Fact]
    public async Task WithoutMoreItIsATemporaryReaderThatTalksOnTheFirstModel()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);

        var plan = await PlanAsync(h, CreationHarness.Spec() with { Workspaces = ["shop"] });

        Assert.Equal(("tmp-scan", "fake-model", "fake", AgentKind.Conversation, AgentApprovalMode.Ask), (plan.Settings.Name, plan.Settings.Model, plan.Settings.Provider, plan.Settings.Kind, plan.Settings.ApprovalMode));
        // The workspace as Waymark spells it, and the first task works there.
        Assert.Equal(["Shop"], plan.Settings.Workspaces);
        Assert.Equal((60, "Shop", "Look at the orders.", false), (plan.IdleMinutes, plan.Workspace, plan.Prompt, plan.CanChange));
        Assert.Contains("code_read", plan.Settings.Tools);
        Assert.DoesNotContain("file_write", plan.Settings.Tools);
        // It spends from the shared budget, so it has none of its own.
        Assert.Equal(0, plan.Settings.Limits.DailyTokenBudget);
        Assert.True(plan.Settings.Enabled);
    }

    [Fact]
    public async Task APermanentOneKeepsItsNameAndGetsItsOwnBudget()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);

        var plan = await PlanAsync(h, CreationHarness.Spec() with { Lifetime = "Permanent", Model = "large", Kind = "task", Tools = ["code_read", "file_write"], Prompt = null });

        Assert.Equal(("scan", "fake-large", AgentKind.Task, (int?)null, (string?)null, true), (plan.Settings.Name, plan.Settings.Model, plan.Settings.Kind, plan.IdleMinutes, plan.Prompt, plan.CanChange));
        Assert.Equal(AgentRules.DefaultLimits, plan.Settings.Limits);
        Assert.Equal(["code_read", "file_write"], plan.Settings.Tools);
    }

    [Fact]
    public async Task AnAgentThatMayCallOthersGetsTheToolForIt()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var reviewer = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer"));

        var plan = await PlanAsync(h, CreationHarness.Spec() with { Tools = ["code_read"], MayCall = ["Reviewer"] });

        Assert.Equal([reviewer.Id], plan.Settings.Delegates);
        Assert.Equal(["agents", "code_read"], plan.Settings.Tools.Order(StringComparer.Ordinal));
    }

    public static TheoryData<string, string> Wrong => new()
    {
        { "{\"name\":\"Bad name\"}", "name must be" },
        { "{\"name\":\"wm-mine\"}", "kept for Waymark" },
        { "{\"name\":\"tmp-wm-mine\"}", "kept for Waymark" },
        { "{\"name\":\"tmp-stay\",\"lifetime\":\"permanent\"}", "kept for temporary agents" },
        { "{\"name\":\"taken\",\"lifetime\":\"permanent\"}", "already exists" },
        { "{\"description\":\" \"}", "description:" },
        { "{\"instructions\":\"\"}", "nstructions" },
        { "{\"model\":\"opus\"}", "the owner allows fake-model, fake-large" },
        { "{\"kind\":\"robot\"}", "kind is" },
        { "{\"lifetime\":\"forever\"}", "lifetime is" },
        { "{\"minutes\":4}", "minutes is 5 to 60" },
        { "{\"minutes\":61}", "minutes is 5 to 60" },
        { "{\"minutes\":10,\"lifetime\":\"permanent\"}", "goes with a temporary agent" },
        { "{\"preset\":\"everything\"}", "preset is one of" },
        { "{\"tools\":[\"no_such_tool\"]}", "not Waymark tools: no_such_tool" },
        { "{\"workspaces\":[]}", "never gets every workspace" },
        { "{\"workspaces\":[\"Nowhere\"]}", "'Nowhere'" },
        { "{\"mayCall\":[\"nobody\"]}", "no agent named 'nobody'" },
        { "{\"access\":\"look\"}", "access goes with connector" },
        { "{\"prompt\":\" \"}", "prompt:" },
        { "{\"budget\":5,\"approvalMode\":\"auto\"}", "There is no field 'budget', 'approvalMode'" },
        { "{\"connector\":\"Nothing\",\"workspaces\":null}", "no connected app 'Nothing'" },
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task WhatIsWrongIsSaidByItsField(string changed, string says)
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "taken"));
        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("{\"name\":\"scan\",\"description\":\"Scans.\",\"instructions\":\"Read.\",\"workspaces\":[\"Shop\"]}")!;
        foreach (var (name, value) in JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(changed)!)
        {
            fields[name] = value;
        }

        var spec = JsonSerializer.Deserialize<AgentSpec>(JsonSerializer.Serialize(fields), JsonSerializerOptions.Web)!;

        Assert.Contains(says, await RefusedAsync(h, spec), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHiddenSecretsMarkerIsNeverSaved()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var marker = "[" + "redacted:token]";

        Assert.Contains("instructions holds", await RefusedAsync(h, CreationHarness.Spec() with { Instructions = "Use " + marker }), StringComparison.Ordinal);
        Assert.Contains("prompt holds", await RefusedAsync(h, CreationHarness.Spec(prompt: "Use " + marker)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWorkspaceThatIsOffIsNotGiven()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.Workspaces.SetEnabledAsync(1, false, _ct);

        Assert.Contains("switched on named 'Shop'", await RefusedAsync(h, CreationHarness.Spec()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAppsAgentHasTheAppsToolsAndNothingElse()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);
        var spec = CreationHarness.Spec("triage") with { Workspaces = null, Connector = "tickets", Access = "change" };

        var plan = await PlanAsync(h, spec);

        Assert.Equal((connector.Id, "Tickets", ConnectorAccess.Change, true), (plan.ConnectorId, plan.ConnectorName, plan.Access, plan.CanChange));
        Assert.Empty(plan.Settings.Tools);
        Assert.False((await PlanAsync(h, spec with { Access = null })).CanChange);
        Assert.Contains("nothing else", await RefusedAsync(h, spec with { Tools = ["code_read"] }), StringComparison.Ordinal);
        Assert.Contains("access is", await RefusedAsync(h, spec with { Access = "all" }), StringComparison.Ordinal);
        Assert.NotEmpty((await h.Planner.ConnectorToolsAsync(plan, _ct))!);
    }

    [Fact]
    public async Task AnAgentGivesNoMoreThanItHas()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.Workspaces.AddAsync("Api", "/code/api", DateTimeOffset.UnixEpoch, _ct);
        var reviewer = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer"));
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "stranger"));
        await h.ConnectedAsync(_ct);
        var (maker, caller) = await h.MakerAsync(_ct, delegates: [reviewer.Id]);

        // A preset is cut to what the maker has itself.
        Assert.Equal(["code_grep", "code_read"], (await PlanAsync(h, CreationHarness.Spec(), maker, caller.Grant)).Settings.Tools);
        Assert.Equal([reviewer.Id], (await PlanAsync(h, CreationHarness.Spec() with { MayCall = ["reviewer"] }, maker, caller.Grant)).Settings.Delegates);
        Assert.Contains("do not have file_write yourself", await RefusedAsync(h, CreationHarness.Spec() with { Tools = ["file_write"] }, maker, caller.Grant), StringComparison.Ordinal);
        Assert.Contains("do not work in Api", await RefusedAsync(h, CreationHarness.Spec() with { Workspaces = ["Api"] }, maker, caller.Grant), StringComparison.Ordinal);
        Assert.Contains("may not call 'stranger'", await RefusedAsync(h, CreationHarness.Spec() with { MayCall = ["stranger"] }, maker, caller.Grant), StringComparison.Ordinal);
        Assert.Contains("already call one there", await RefusedAsync(h, CreationHarness.Spec() with { Workspaces = null, Connector = "Tickets" }, maker, caller.Grant), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentMayUseAnAppItMayAlreadyCallUpToThatAccess()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (_, main) = await h.ConnectedAsync(_ct, ConnectorAccess.Look);
        var (maker, caller) = await h.MakerAsync(_ct, delegates: [main.Id]);
        var spec = CreationHarness.Spec() with { Workspaces = null, Connector = "Tickets" };

        await PlanAsync(h, spec, maker, caller.Grant);

        Assert.Contains("may do as much", await RefusedAsync(h, spec with { Access = "change" }, maker, caller.Grant), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangeTouchesOnlyWhatIsNamed()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", tools: ["code_read"], workspaces: ["Shop"]));

        var result = await h.Planner.PlanUpdateAsync(agent, new AgentSpec { Tools = ["code_read", "file_write"] }, CreationHarness.Policy, null, null, _ct);

        Assert.Empty(result.Errors);
        Assert.Equal((agent.Id, true), (result.Plan!.TargetId, result.Plan.CanChange));
        Assert.True(AgentCreationRules.SameWork(agent.Settings with { Tools = ["code_read", "file_write"] }, result.Plan.Settings));
        Assert.True(AgentCreationRules.SameWork(agent.Settings, result.Plan.Before!));
    }

    [Fact]
    public async Task AnEmptyToolListNextToAPresetIsThePreset()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", tools: ["file_write"], workspaces: ["Shop"]));

        var result = await h.Planner.PlanUpdateAsync(agent, new AgentSpec { Tools = [], Preset = "reader" }, CreationHarness.Policy, null, null, _ct);

        Assert.Empty(result.Errors);
        Assert.DoesNotContain("file_write", result.Plan!.Settings.Tools);
        // For a new agent an empty list still means the starting set, as leaving it out does.
        Assert.Contains("code_read", (await PlanAsync(h, CreationHarness.Spec() with { Tools = [] })).Settings.Tools);
    }

    [Fact]
    public async Task WhatSavingWouldRefuseIsSaidBeforeTheOwnerIsAsked()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", tools: ["code_read", "old_tool"], workspaces: ["Shop", "Gone"]));

        var result = await h.Planner.PlanUpdateAsync(agent, new AgentSpec { Model = "large" }, CreationHarness.Policy, null, null, _ct);
        var repaired = await h.Planner.PlanUpdateAsync(agent, new AgentSpec { Tools = ["code_read"], Workspaces = ["Shop"] }, CreationHarness.Policy, null, null, _ct);

        Assert.Contains("no longer exist: old_tool", string.Join(" ", result.Errors), StringComparison.Ordinal);
        Assert.Contains("no longer exist: Gone", string.Join(" ", result.Errors), StringComparison.Ordinal);
        Assert.Empty(repaired.Errors);
    }

    [Fact]
    public async Task ANameTooLongForTheMarkIsRefusedAndNeverCut()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var longest = new string('a', AgentCreationRules.MaxTemporaryName);

        Assert.Equal("tmp-" + longest, (await PlanAsync(h, CreationHarness.Spec(longest))).Settings.Name);
        Assert.Equal("tmp-" + longest, (await PlanAsync(h, CreationHarness.Spec("tmp-" + longest))).Settings.Name);
        Assert.Contains("at most 32 characters for a temporary agent", await RefusedAsync(h, CreationHarness.Spec(longest + "b")), StringComparison.Ordinal);
        Assert.Equal(longest + "b", (await PlanAsync(h, CreationHarness.Spec(longest + "b") with { Lifetime = "permanent" })).Settings.Name);
    }

    public static TheoryData<AgentSpec, string> WrongChanges => new()
    {
        { new AgentSpec(), "changes nothing" },
        { new AgentSpec { Name = "other", Prompt = "Go.", Minutes = 5 }, "name, minutes, prompt cannot be changed" },
        { new AgentSpec { MayCall = ["reviewer"] }, "cannot call itself" },
        { new AgentSpec { Workspaces = [] }, "never gets every workspace" },
        { new AgentSpec { Description = "" }, "description:" },
        { new AgentSpec { Model = "opus" }, "the owner allows" },
        { new AgentSpec { Tools = [] }, "tools: an agent needs at least one" },
        { new AgentSpec { Tools = [" ", null!], Instructions = "New." }, "tools: an agent needs at least one" },
    };

    [Theory]
    [MemberData(nameof(WrongChanges))]
    public async Task AChangeThatCannotBeIsRefusedBeforeTheOwnerSeesIt(AgentSpec spec, string says)
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));

        var result = await h.Planner.PlanUpdateAsync(agent, spec, CreationHarness.Policy, null, null, _ct);

        Assert.Null(result.Plan);
        Assert.Contains(says, string.Join(" ", result.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OfWaymarksOwnAgentsOnlyTheModelChanges()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = (await h.Agents.AgentAsync(_ct)) with { BuiltIn = new BuiltInAgentInfo("wm-x", 1, false) };

        var model = await h.Planner.PlanUpdateAsync(agent, new AgentSpec { Model = "large" }, CreationHarness.Policy, null, null, _ct);
        var more = await h.Planner.PlanUpdateAsync(agent, new AgentSpec { Instructions = "Else.", Tools = ["code_read"] }, CreationHarness.Policy, null, null, _ct);

        Assert.Equal("fake-large", model.Plan!.Settings.Model);
        Assert.Contains("comes with Waymark, so its instructions, tools cannot be changed", string.Join(" ", more.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatIsNewsFromAnAgentCanBeSaidAndChangedButNotOfWaymarksOwn()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        Assert.Empty((await PlanAsync(h, CreationHarness.Spec())).Settings.News);
        Assert.Equal("News: a fault.", (await PlanAsync(h, CreationHarness.Spec() with { News = " News: a fault. " })).Settings.News);
        Assert.Contains("at most 1,000", await RefusedAsync(h, CreationHarness.Spec() with { News = new string('x', AgentRules.MaxNewsLength + 1) }), StringComparison.Ordinal);
        Assert.Contains("news holds", await RefusedAsync(h, CreationHarness.Spec() with { News = "[" + "redacted:token]" }), StringComparison.Ordinal);

        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        var changed = await h.Planner.PlanUpdateAsync(agent, new AgentSpec { News = "News: a risk." }, CreationHarness.Policy, null, null, _ct);
        var refused = await h.Planner.PlanUpdateAsync(agent with { BuiltIn = new BuiltInAgentInfo("wm-x", 1, false) }, new AgentSpec { News = "News: a risk." }, CreationHarness.Policy, null, null, _ct);

        Assert.Equal("News: a risk.", changed.Plan!.Settings.News);
        Assert.Contains("so its news cannot be changed", string.Join(" ", refused.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OfAnAppsMainAgentToo()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (_, main) = await h.ConnectedAsync(_ct);

        var model = await h.Planner.PlanUpdateAsync(main, new AgentSpec { Model = "large" }, CreationHarness.Policy, null, null, _ct);
        var more = await h.Planner.PlanUpdateAsync(main, new AgentSpec { Workspaces = ["Shop"] }, CreationHarness.Policy, null, null, _ct);

        Assert.Empty(model.Errors);
        Assert.Contains("works in a connected app", string.Join(" ", more.Errors), StringComparison.Ordinal);
    }
}
