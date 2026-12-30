using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Core.Settings;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>Asking for agents and for changes to them, from the call to the owner's decision and what it leaves behind.</summary>
public sealed class AgentRequestsTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task OnAskNothingExistsUntilTheOwnerSaysYes()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);

        var asked = await h.CreateAgentsAsync(_ct, CreationHarness.Spec());

        var request = Assert.Single(h.Requests.Waiting);
        Assert.Contains($"Request {request.Id} waits for the owner (30 min left): create tmp-scan. No agent exists yet", asked, StringComparison.Ordinal);
        Assert.Empty(await h.Agents.Agents.ListAsync(_ct));

        Assert.True((await h.Requests.ApproveAsync(request.Id, null, _ct)).Done);

        var agent = Assert.Single(await h.Agents.Agents.ListAsync(_ct));
        Assert.Equal(("tmp-scan", "claude", 60, false), (agent.Name, agent.MadeBy, agent.IdleMinutes, agent.MayCreate));
        var task = Assert.Single(await h.Agents.Tasks.ListAsync(new AgentTaskQuery(agent.Id), _ct));
        Assert.Equal(("Look at the orders.", "Shop", "claude", AgentTaskSources.Api, 1), (task.Prompt, task.Workspace, task.RequestedBy, task.Source, task.ThreadTurn));
        Assert.Empty(h.Requests.Waiting);
        var after = await h.Requests.StatusAsync(CreationHarness.Claude, request.Id, 0, _ct);
        Assert.Contains($"1 agent created.", after, StringComparison.Ordinal);
        Assert.Contains($"taskId={task.Id}", after, StringComparison.Ordinal);
        Assert.Equal(["agent.request.made", "agent.request.approved", "agent.created"], h.Agents.Audit.Entries.Select(entry => entry.Action).Where(action => action.StartsWith("agent.request", StringComparison.Ordinal) || action == "agent.created"));
    }

    [Fact]
    public async Task OnAutoAReaderIsMadeAtOnceAndOneThatCouldChangeThingsStillAsks()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);

        var made = await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        var asked = await h.CreateAgentsAsync(_ct, CreationHarness.Spec("fixer") with { Tools = ["file_write"] });
        Assert.Empty(await h.Settings.SaveAsync(CreationHarness.Auto with { AskWhenItCanChange = false }, _ct));
        var also = await h.CreateAgentsAsync(_ct, CreationHarness.Spec("writer") with { Tools = ["file_write"] });

        Assert.Contains("tmp-scan: temporary", made, StringComparison.Ordinal);
        Assert.Contains("waits for the owner", asked, StringComparison.Ordinal);
        Assert.Contains("tmp-writer: temporary", also, StringComparison.Ordinal);
        Assert.Equal(["tmp-scan", "tmp-writer"], (await h.Agents.Agents.ListAsync(_ct)).Select(agent => agent.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task WhatTheOwnerSwitchedOffIsRefused()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Policy with { Permanent = AgentCreationMode.Off, Edits = false });
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer"));

        var create = await Assert.ThrowsAsync<AgentRefusedException>(() => h.CreateAgentsAsync(_ct, CreationHarness.Spec() with { Lifetime = "permanent" }));
        var update = await Assert.ThrowsAsync<AgentRefusedException>(() => h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Instructions = "New." }], 0, _ct));

        Assert.Contains("permanent agents", create.Message, StringComparison.Ordinal);
        Assert.Contains("does not let agents be changed", update.Message, StringComparison.Ordinal);
        Assert.Empty(h.Requests.Waiting);
    }

    [Fact]
    public async Task RulesThatCannotBeReadAllowNothing()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.Config.SetAsync(SettingScope.Global, SettingKeys.AgentCreation, "{\"Temporary\":\"Sometimes\"}", "test", _ct);
        await Assert.ThrowsAsync<AgentRefusedException>(() => h.CreateAgentsAsync(_ct, CreationHarness.Spec()));

        await h.Agents.Config.SetAsync(SettingScope.Global, SettingKeys.AgentCreation, "{\"Temporary\":\"Auto\",\"MaxAlive\":500}", "test", _ct);
        Assert.Equal(AgentCreationRules.ClosedPolicy, await h.Settings.GetAsync(_ct));
    }

    [Fact]
    public async Task ASavedPolicyIsReadBackAndAWrongOneIsNotSaved()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var policy = CreationHarness.Auto with { Models = [" a ", "A", "b"], IdleMinutes = 5, DailyTokens = 0 };

        Assert.Empty(await h.Settings.SaveAsync(policy, _ct));
        Assert.NotEmpty(await h.Settings.SaveAsync(policy with { MaxAlive = 0 }, _ct));

        var saved = await h.Settings.GetAsync(_ct);
        Assert.Equal(["a", "b"], saved.Models);
        Assert.Equal(policy with { Models = saved.Models }, saved);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task ACallHoldsOneToFiveAgents(int count)
    {
        await using var h = await CreationHarness.CreateAsync(_ct);

        await Assert.ThrowsAsync<ArgumentException>(() => h.CreateAgentsAsync(_ct, [.. Enumerable.Range(1, count).Select(number => CreationHarness.Spec($"scan-{number}"))]));
        await Assert.ThrowsAsync<ArgumentException>(() => h.Requests.CreateAsync(CreationHarness.Claude, null, 0, _ct));
    }

    [Fact]
    public async Task OneWrongAgentStopsTheWholeCallAndIsNamed()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => h.CreateAgentsAsync(_ct, CreationHarness.Spec(), CreationHarness.Spec("second") with { Workspaces = ["Nowhere"] }));
        var twice = await Assert.ThrowsAsync<ArgumentException>(() => h.CreateAgentsAsync(_ct, CreationHarness.Spec() with { Lifetime = "permanent" }, CreationHarness.Spec() with { Lifetime = "permanent" }));

        Assert.Contains("Nothing was created. second: workspaces", error.Message, StringComparison.Ordinal);
        Assert.Contains("Two of the agents are named 'scan'", twice.Message, StringComparison.Ordinal);
        Assert.Empty(await h.Agents.Agents.ListAsync(_ct));
    }

    [Fact]
    public async Task TwoOfOneNameGetNumbers()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);

        await h.CreateAgentsAsync(_ct, CreationHarness.Spec(), CreationHarness.Spec());
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec());

        Assert.Equal(["tmp-scan", "tmp-scan-2", "tmp-scan-3"], (await h.Agents.Agents.ListAsync(_ct)).Select(agent => agent.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheOwnerCanLeaveSomeOut()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("one"), CreationHarness.Spec("two"), CreationHarness.Spec("three"));
        var request = Assert.Single(h.Requests.Waiting);

        var none = await h.Requests.ApproveAsync(request.Id, [], _ct);
        var some = await h.Requests.ApproveAsync(request.Id, [0, 2], _ct);

        Assert.Equal((false, true), (none.Done, none.StillWaits));
        Assert.True(some.Done);
        Assert.Equal(["tmp-one", "tmp-three"], (await h.Agents.Agents.ListAsync(_ct)).Select(agent => agent.Name).Order(StringComparer.Ordinal));
        var report = await h.Requests.StatusAsync(CreationHarness.Claude, request.Id, 0, _ct);
        Assert.Contains("2 agents created", report, StringComparison.Ordinal);
        Assert.Contains("The owner left out: tmp-two", report, StringComparison.Ordinal);
        Assert.Contains("taskIds='", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoClicksMakeTheAgentsOnce()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        var id = h.Requests.Waiting[0].Id;

        var decided = await Task.WhenAll(h.Requests.ApproveAsync(id, null, _ct), h.Requests.ApproveAsync(id, null, _ct));

        Assert.Single(decided, result => result.Done);
        Assert.Single(await h.Agents.Agents.ListAsync(_ct));
        Assert.False(await h.Requests.DenyAsync(id, _ct));
        Assert.Contains("already decided", await h.Requests.WithdrawAsync(CreationHarness.Claude, id, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANoAndTakingItBackLeaveNothing()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("one"));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("two"));
        var (first, second) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id);

        Assert.True(await h.Requests.DenyAsync(first, _ct));
        Assert.Contains("was taken back", await h.Requests.WithdrawAsync(CreationHarness.Claude, second, _ct), StringComparison.Ordinal);

        Assert.Contains("the owner said no", await h.Requests.StatusAsync(CreationHarness.Claude, first, 0, _ct), StringComparison.Ordinal);
        Assert.False((await h.Requests.ApproveAsync(second, null, _ct)).Done);
        Assert.Empty(await h.Agents.Agents.ListAsync(_ct));
    }

    [Fact]
    public async Task ARequestRunsOutOfTimeOnItsOwnAndWhenApprovedTooLate()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("one"));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("two"));
        var (first, second) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id);
        h.Clock.Advance(h.Agents.Options.RequestTimeout);

        var late = await h.Requests.ApproveAsync(first, null, _ct);
        await h.Requests.SweepAsync(_ct);

        Assert.Equal((false, false), (late.Done, late.StillWaits));
        Assert.Empty(h.Requests.Waiting);
        Assert.Contains("nobody decided in time", await h.Requests.StatusAsync(CreationHarness.Claude, second, 0, _ct), StringComparison.Ordinal);
        Assert.Empty(await h.Agents.Agents.ListAsync(_ct));

        // A decided one can be looked up for an hour.
        h.Clock.Advance(AgentCreationRules.KeepDecided + TimeSpan.FromSeconds(1));
        await h.Requests.SweepAsync(_ct);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Requests.StatusAsync(CreationHarness.Claude, second, 0, _ct));
    }

    [Fact]
    public async Task ARestartKeepsWhatWaits()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec());

        using var restarted = h.NewRequests();
        Assert.Empty(restarted.Waiting);
        await restarted.SweepAsync(_ct);

        Assert.True((await restarted.ApproveAsync(Assert.Single(restarted.Waiting).Id, null, _ct)).Done);
        Assert.Single(await h.Agents.Agents.ListAsync(_ct));
    }

    [Fact]
    public async Task TheSameCallSentAgainDoesNotAskTwice()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);

        var first = await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        var again = await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        await h.Requests.CreateAsync(new AgentToolCaller("another", null), [CreationHarness.Spec()], 0, _ct);

        Assert.Equal(first, again);
        Assert.Equal(2, h.Requests.Waiting.Count);
    }

    [Fact]
    public async Task OnlySoManyRequestsMayWait()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        for (var number = 0; number < AgentCreationRules.MaxWaiting; number++)
        {
            await h.CreateAgentsAsync(_ct, CreationHarness.Spec($"scan-{number}"));
        }

        await Assert.ThrowsAsync<AgentRefusedException>(() => h.CreateAgentsAsync(_ct, CreationHarness.Spec("one-more")));
        // Sent again, one that waits is still answered.
        Assert.Contains("waits for the owner", await h.CreateAgentsAsync(_ct, CreationHarness.Spec("scan-0")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MoreTemporaryAgentsThanAllowedAreRefusedWhenAskedAndWhenApproved()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Policy with { MaxAlive = 2 });
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("one"), CreationHarness.Spec("two"));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("three"));
        var (pair, third) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id);
        Assert.True((await h.Requests.ApproveAsync(pair, null, _ct)).Done);

        var over = await h.Requests.ApproveAsync(third, null, _ct);
        var asked = await Assert.ThrowsAsync<AgentRefusedException>(() => h.CreateAgentsAsync(_ct, CreationHarness.Spec("four")));

        Assert.Equal((false, true), (over.Done, over.StillWaits));
        Assert.Contains("There may be 2 temporary agents at once", over.Problem, StringComparison.Ordinal);
        Assert.Contains("tmp-one, tmp-two", asked.Message, StringComparison.Ordinal);
        // The failed approval changed nothing: once there is room it goes through.
        await h.Agents.Agents.DeleteAsync((await h.Agents.Agents.GetByNameAsync("tmp-one", _ct))!.Id, _ct);
        Assert.True((await h.Requests.ApproveAsync(third, null, _ct)).Done);
        // One that stays does not count.
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("stays") with { Lifetime = "permanent" });
    }

    [Fact]
    public async Task WhatIsGoneWhenTheOwnerSaysYesIsSaidAndTheRequestStays()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var reviewer = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer"));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec() with { MayCall = ["reviewer"] });
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("stays") with { Lifetime = "permanent" });
        var (first, second) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id);
        await h.Agents.Agents.DeleteAsync(reviewer.Id, _ct);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "stays"));

        var called = await h.Requests.ApproveAsync(first, null, _ct);
        var named = await h.Requests.ApproveAsync(second, null, _ct);
        await h.Agents.Workspaces.SetEnabledAsync(1, false, _ct);
        var closed = await h.Requests.ApproveAsync(second, null, _ct);

        Assert.Contains("no longer exists", called.Problem, StringComparison.Ordinal);
        Assert.Contains("'stays' already exists", named.Problem, StringComparison.Ordinal);
        Assert.Contains("'Shop' is no longer there", closed.Problem, StringComparison.Ordinal);
        Assert.All([called, named, closed], result => Assert.True(result.StillWaits));
        Assert.Equal(2, h.Requests.Waiting.Count);
    }

    [Fact]
    public async Task AnAppsAgentIsMadeWithTheAppsToolsAndNotOnceTheAppIsGone()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);
        var spec = CreationHarness.Spec("triage") with { Workspaces = null, Connector = "Tickets", Access = "look" };
        await h.CreateAgentsAsync(_ct, spec);
        await h.CreateAgentsAsync(_ct, spec with { Name = "later" });
        var (first, second) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id);

        Assert.True((await h.Requests.ApproveAsync(first, null, _ct)).Done);
        var made = (await h.Agents.Agents.GetByNameAsync("tmp-triage", _ct))!;
        Assert.Equal((connector.Id, ConnectorAccess.Look, false, true), (made.ConnectorId, made.Access, made.IsConnectorMain, made.IsTemporary));
        Assert.NotEmpty(await h.Connectors.ListToolsAsync(made.Id, _ct));

        await h.Connectors.DisconnectAsync(connector.Id, false, "test", h.Clock.GetUtcNow(), _ct);
        var gone = await h.Requests.ApproveAsync(second, null, _ct);
        Assert.False(gone.Done);
        Assert.Contains("Tickets is no longer connected", gone.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWaitEndsAsSoonAsTheOwnerDecides()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        var id = h.Requests.Waiting[0].Id;

        var waiting = h.Requests.StatusAsync(CreationHarness.Claude, id, 45, _ct);
        await h.Requests.ApproveAsync(id, null, _ct);

        Assert.Contains("1 agent created", await waiting.WaitAsync(TimeSpan.FromSeconds(20), _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhereAgentsDoNotRunNoneIsCreated()
    {
        await using var off = await CreationHarness.CreateAsync(_ct, options: AgentOptions.Defaults() with { Enabled = false });
        await using var stdio = await CreationHarness.CreateAsync(_ct, options: AgentOptions.Defaults() with { McpAvailable = false });

        Assert.Contains("switched off", (await Assert.ThrowsAsync<AgentRefusedException>(() => off.CreateAgentsAsync(_ct, CreationHarness.Spec()))).Message, StringComparison.Ordinal);
        Assert.Contains("--stdio", (await Assert.ThrowsAsync<AgentRefusedException>(() => stdio.CreateAgentsAsync(_ct, CreationHarness.Spec()))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyAnAgentTheOwnerAllowsCreatesAgentsAndThenGivesThemWork()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var (maker, caller) = await h.MakerAsync(_ct);

        await h.Requests.CreateAsync(caller, [CreationHarness.Spec()], 0, _ct);

        var made = (await h.Agents.Agents.GetByNameAsync("tmp-scan", _ct))!;
        Assert.Equal((maker.ClientId, maker.Id), (made.MadeBy, made.MadeByAgentId));
        var task = Assert.Single(await h.Agents.Tasks.ListAsync(new AgentTaskQuery(made.Id), _ct));
        Assert.Equal((AgentTaskSources.Agent, 1, caller.Grant!.TaskId), (task.Source, task.Depth, task.ParentTaskId));
        // Without being on the owner's list, because it made it.
        Assert.Contains("tmp-scan", await h.Agents.Delegation().ListAsync(caller, null, null, null, _ct), StringComparison.Ordinal);

        await h.Life.SetMayCreateAsync(maker.Id, false, _ct);
        var stopped = await Assert.ThrowsAsync<AgentRefusedException>(() => h.Requests.CreateAsync(caller, [CreationHarness.Spec()], 0, _ct));
        Assert.Contains("does not let the agent 'planner'", stopped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentSeesOnlyItsOwnRequestsAndThoseOfADeletedOneDoNothing()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        var (maker, caller) = await h.MakerAsync(_ct);
        await h.Requests.CreateAsync(caller, [CreationHarness.Spec("mine")], 0, _ct);
        var (other, mine) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Requests.StatusAsync(caller, other, 0, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Requests.WithdrawAsync(caller, other, _ct));
        Assert.Contains("waits", await h.Requests.StatusAsync(caller, mine, 0, _ct), StringComparison.Ordinal);
        Assert.Contains("waits", await h.Requests.StatusAsync(CreationHarness.Claude, mine, 0, _ct), StringComparison.Ordinal);

        await h.Agents.Agents.DeleteAsync(maker.Id, _ct);
        var decided = await h.Requests.ApproveAsync(mine, null, _ct);
        Assert.Equal((false, false), (decided.Done, decided.StillWaits));
        Assert.Empty(await h.Agents.Agents.ListAsync(_ct));
    }

    [Fact]
    public async Task WorkGoesNoDeeperThanTheOwnersLimit()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto, AgentOptions.Defaults() with { MaxDepth = 0 });
        var (_, caller) = await h.MakerAsync(_ct);

        var refused = await Assert.ThrowsAsync<AgentRefusedException>(() => h.Requests.CreateAsync(caller, [CreationHarness.Spec()], 0, _ct));

        Assert.Contains("0 levels deep", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangeAlwaysWaitsAndKeepsWhatIsTheOwners()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto with { AskWhenItCanChange = false });
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));

        var asked = await h.Requests.UpdateAsync(CreationHarness.Claude, " reviewer ", [new AgentSpec { Instructions = "Look twice." }], 0, _ct);
        Assert.Contains("Nothing has changed yet", asked, StringComparison.Ordinal);
        var request = Assert.Single(h.Requests.Waiting);

        // The owner's own limits and switch, set meanwhile, are not laid over.
        await h.Agents.Agents.UpdateAsync(agent.Id, agent.Settings with { Limits = new AgentLimits(7, 90, 1234), Enabled = false }, "admin", DateTimeOffset.UtcNow, _ct);
        Assert.True((await h.Requests.ApproveAsync(request.Id, null, _ct)).Done);

        var changed = (await h.Agents.Agents.GetAsync(agent.Id, _ct))!;
        Assert.Equal(("Look twice.", new AgentLimits(7, 90, 1234), false, "claude"), (changed.Settings.Instructions, changed.Settings.Limits, changed.Settings.Enabled, changed.ChangedBy));
        Assert.Equal("claude", (await h.Life.VersionsAsync(agent.Id, _ct))[0].ChangedBy);
        Assert.Contains("'reviewer' was changed", await h.Requests.StatusAsync(CreationHarness.Claude, request.Id, 0, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangeToAnAgentThatIsNoLongerTheSameIsNotLaidOverIt()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        await h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Description = "Other." }], 0, _ct);
        var id = h.Requests.Waiting[0].Id;
        await h.Agents.Agents.UpdateAsync(agent.Id, agent.Settings with { Instructions = "The owner's own." }, "admin", DateTimeOffset.UtcNow, _ct);

        var decided = await h.Requests.ApproveAsync(id, null, _ct);

        Assert.Equal((false, false), (decided.Done, decided.StillWaits));
        Assert.Equal("The owner's own.", (await h.Agents.Agents.GetAsync(agent.Id, _ct))!.Settings.Instructions);
        Assert.Contains("was changed or deleted since you asked", await h.Requests.StatusAsync(CreationHarness.Claude, id, 0, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletingAnAgentTakesTheRequestToChangeItAlong()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        await h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Description = "Other." }], 0, _ct);
        var id = h.Requests.Waiting[0].Id;

        await h.Agents.Agents.DeleteAsync(agent.Id, _ct);
        await h.Requests.SweepAsync(_ct);

        Assert.Empty(h.Requests.Waiting);
        Assert.False((await h.Requests.ApproveAsync(id, null, _ct)).Done);
    }

    [Fact]
    public async Task AnAgentChangesOnlyWhatItMade()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        var (_, caller) = await h.MakerAsync(_ct);
        await h.Requests.CreateAsync(caller, [CreationHarness.Spec()], 0, _ct);

        Assert.Contains("waits", await h.Requests.UpdateAsync(caller, "tmp-scan", [new AgentSpec { Instructions = "New." }], 0, _ct), StringComparison.Ordinal);
        await Assert.ThrowsAsync<AgentRefusedException>(() => h.Requests.UpdateAsync(caller, "reviewer", [new AgentSpec { Instructions = "New." }], 0, _ct));
    }

    [Fact]
    public async Task AChangeNeedsOneAgentAndOneEntry()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));

        await Assert.ThrowsAsync<ArgumentException>(() => h.Requests.UpdateAsync(CreationHarness.Claude, null, [new AgentSpec()], 0, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [], 0, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec()], 0, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Requests.UpdateAsync(CreationHarness.Claude, "nobody", [new AgentSpec { Model = "large" }], 0, _ct));
    }

    [Fact]
    public async Task AnAuditTrailThatFailsDoesNotLoseTheWork()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        h.Agents.Audit.FailWith = new InvalidOperationException("disk full");

        Assert.Contains("1 agent created", await h.CreateAgentsAsync(_ct, CreationHarness.Spec()), StringComparison.Ordinal);
    }
}
