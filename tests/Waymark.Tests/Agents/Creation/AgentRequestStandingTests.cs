using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

/// <summary>What a request is still worth when time passed since it was made: the maker, the rules, the agent or the stored plan changed meanwhile.</summary>
public sealed class AgentRequestStandingTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AMakerThatMayNoLongerCreateGetsNothing()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (maker, caller) = await h.MakerAsync(_ct);
        await h.Requests.CreateAsync(caller, [CreationHarness.Spec()], 0, _ct);
        var id = Assert.Single(h.Requests.Waiting).Id;
        await h.Life.SetMayCreateAsync(maker.Id, false, _ct);

        var decided = await h.Requests.ApproveAsync(id, null, _ct);

        Assert.Equal((false, false), (decided.Done, decided.StillWaits));
        Assert.Contains("planner may no longer create", decided.Problem, StringComparison.Ordinal);
        Assert.Empty(h.Requests.Waiting);
        Assert.Null(await h.Agents.Agents.GetByNameAsync("tmp-scan", _ct));
        Assert.Contains("ended before the owner decided: the owner no longer lets you", await h.Requests.StatusAsync(caller, id, 0, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatTheMakerLostItselfIsNotPassedOn()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var reviewer = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer"));
        var (maker, caller) = await h.MakerAsync(_ct, delegates: [reviewer.Id]);
        await h.Requests.CreateAsync(caller, [CreationHarness.Spec() with { Tools = ["code_read"], MayCall = ["reviewer"] }], 0, _ct);
        var id = Assert.Single(h.Requests.Waiting).Id;
        await h.Agents.Agents.UpdateAsync(maker.Id, maker.Settings with { Tools = ["agents"], Workspaces = ["Api"], Delegates = [] }, "admin", DateTimeOffset.UtcNow, _ct);

        var refused = await h.Requests.ApproveAsync(id, null, _ct);

        Assert.Equal((false, true), (refused.Done, refused.StillWaits));
        Assert.Contains("planner no longer has code_read itself", refused.Problem, StringComparison.Ordinal);
        Assert.Contains("planner no longer works in Shop itself", refused.Problem, StringComparison.Ordinal);
        Assert.Contains("planner may no longer call reviewer itself", refused.Problem, StringComparison.Ordinal);

        // Given back, the same request goes through.
        await h.Agents.Agents.UpdateAsync(maker.Id, maker.Settings, "admin", DateTimeOffset.UtcNow, _ct);
        Assert.True((await h.Requests.ApproveAsync(id, null, _ct)).Done);
    }

    [Fact]
    public async Task AnAppTheMakerMayNoLongerUseIsNotPassedOn()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (_, main) = await h.ConnectedAsync(_ct);
        var (maker, caller) = await h.MakerAsync(_ct, delegates: [main.Id]);
        await h.Requests.CreateAsync(caller, [CreationHarness.Spec() with { Workspaces = null, Connector = "Tickets" }], 0, _ct);
        await h.Agents.Agents.UpdateAsync(maker.Id, maker.Settings with { Delegates = [] }, "admin", DateTimeOffset.UtcNow, _ct);

        var refused = await h.Requests.ApproveAsync(Assert.Single(h.Requests.Waiting).Id, null, _ct);

        Assert.Contains("may no longer use Tickets", refused.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatTheOwnerSwitchedOffMeanwhileIsNotMade()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec(), CreationHarness.Spec("stays") with { Lifetime = "permanent" });
        await h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Instructions = "New." }], 0, _ct);
        var (create, update) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id);
        Assert.Empty(await h.Settings.SaveAsync(CreationHarness.Policy with { Temporary = AgentCreationMode.Off, Edits = false }, _ct));

        var both = await h.Requests.ApproveAsync(create, null, _ct);
        var change = await h.Requests.ApproveAsync(update, null, _ct);

        Assert.Contains("Creating temporary agents is switched off", both.Problem, StringComparison.Ordinal);
        Assert.Contains("Changes to agents are switched off", change.Problem, StringComparison.Ordinal);
        Assert.All([both, change], result => Assert.Equal((false, true), (result.Done, result.StillWaits)));

        // The one of a kind that is still allowed can be picked alone.
        Assert.True((await h.Requests.ApproveAsync(create, [1], _ct)).Done);
        Assert.Null(await h.Agents.Agents.GetByNameAsync("tmp-scan", _ct));
    }

    [Fact]
    public async Task ARequestOfACancelledTaskGoesWithIt()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (_, caller) = await h.MakerAsync(_ct);
        await h.Requests.CreateAsync(caller, [CreationHarness.Spec()], 0, _ct);
        var id = Assert.Single(h.Requests.Waiting).Id;
        await h.Agents.Tasks.CompleteAsync(
            caller.Grant!.TaskId, new AgentTaskOutcome(AgentTaskStatus.Cancelled, null, "Cancelled.", AgentUsage.Zero, 0, 0, null, AgentEndReason.CancelledByOwner), h.Clock.GetUtcNow(), _ct);

        await h.Requests.SweepAsync(_ct);

        Assert.Empty(h.Requests.Waiting);
        Assert.Contains("the task that asked was cancelled", await h.Requests.StatusAsync(CreationHarness.Claude, id, 0, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestOutlivesATaskThatEndedOnItsOwn()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var (_, caller) = await h.MakerAsync(_ct);
        await h.Requests.CreateAsync(caller, [CreationHarness.Spec()], 0, _ct);
        await h.Agents.Tasks.CompleteAsync(
            caller.Grant!.TaskId, new AgentTaskOutcome(AgentTaskStatus.Succeeded, "Asked for one.", null, AgentUsage.Zero, 1, 1, null, AgentEndReason.Done), h.Clock.GetUtcNow(), _ct);

        await h.Requests.SweepAsync(_ct);

        Assert.True((await h.Requests.ApproveAsync(Assert.Single(h.Requests.Waiting).Id, null, _ct)).Done);
    }

    [Fact]
    public async Task OtherChangesToTheSameAgentLeaveTheBellWithTheApprovedOne()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "other", workspaces: ["Shop"]));
        await h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Instructions = "One." }], 0, _ct);
        await h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Instructions = "Two." }], 0, _ct);
        await h.Requests.UpdateAsync(CreationHarness.Claude, "other", [new AgentSpec { Instructions = "Three." }], 0, _ct);
        var (first, second, third) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id, h.Requests.Waiting[2].Id);

        Assert.True((await h.Requests.ApproveAsync(first, null, _ct)).Done);

        Assert.Equal([third], h.Requests.Waiting.Select(request => request.Id));
        Assert.Contains("was changed or deleted since you asked", await h.Requests.StatusAsync(CreationHarness.Claude, second, 0, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASweepEndsWhatTheOwnersOwnChangeMadeOutdatedAndWhatALostMakerAsked()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        await h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Description = "Other." }], 0, _ct);
        var (maker, caller) = await h.MakerAsync(_ct);
        await h.Requests.CreateAsync(caller, [CreationHarness.Spec()], 0, _ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("mine"));
        await h.Agents.Agents.UpdateAsync(agent.Id, agent.Settings with { Instructions = "The owner's own." }, "admin", DateTimeOffset.UtcNow, _ct);
        await h.Agents.Agents.DeleteAsync(maker.Id, _ct);

        await h.Requests.SweepAsync(_ct);

        Assert.Equal("tmp-mine", Assert.Single(h.Requests.Waiting).Items[0].Plan.Settings.Name);
    }

    [Fact]
    public async Task AChangeThatDoesNotTouchASwitchedOffWorkspaceCanBeApproved()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        await h.Agents.Workspaces.SetEnabledAsync(1, false, _ct);
        await h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Model = "large" }], 0, _ct);

        var decided = await h.Requests.ApproveAsync(Assert.Single(h.Requests.Waiting).Id, null, _ct);

        Assert.True(decided.Done, decided.Problem);
        var now = (await h.Agents.Agents.GetAsync(agent.Id, _ct))!.Settings;
        Assert.Equal("fake-large", now.Model);
        Assert.Equal(["Shop"], now.Workspaces);
    }

    [Fact]
    public async Task AWorkspaceTheChangeAddsMustStillBeOn()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.Agents.Workspaces.AddAsync("Api", "/code/api", DateTimeOffset.UnixEpoch, _ct);
        await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "reviewer", workspaces: ["Shop"]));
        await h.Requests.UpdateAsync(CreationHarness.Claude, "reviewer", [new AgentSpec { Workspaces = ["Shop", "Api"] }], 0, _ct);
        await h.Agents.Workspaces.SetEnabledAsync(2, false, _ct);

        var decided = await h.Requests.ApproveAsync(Assert.Single(h.Requests.Waiting).Id, null, _ct);

        Assert.Contains("'Api' is no longer there or is switched off", decided.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"Settings\":{\"Name\":\"x\",\"ApprovalMode\":\"Sometimes\"}}")]
    public async Task ARequestThatCannotBeReadEndsAndHoldsUpNoOther(string damaged)
    {
        await using var h = await CreationHarness.CreateAsync(_ct);
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("one"));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("two"));
        var (first, second) = (h.Requests.Waiting[0].Id, h.Requests.Waiting[1].Id);
        await using (var connection = await h.Agents.Db.Connections.OpenAsync(_ct))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE agent_request_items SET plan_json = $plan WHERE request_id = $id";
            command.Parameters.AddWithValue("$plan", damaged);
            command.Parameters.AddWithValue("$id", first);
            await command.ExecuteNonQueryAsync(_ct);
        }

        // New ones are taken before any sweep ran.
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("three"));
        await h.Requests.SweepAsync(_ct);

        Assert.Equal(["tmp-two", "tmp-three"], h.Requests.Waiting.Select(request => request.Items[0].Plan.Settings.Name));
        Assert.Equal("outdated", await h.Agents.Db.ScalarTextAsync($"SELECT status FROM agent_requests WHERE id = {first}", _ct));
        Assert.Contains(h.Agents.Audit.Entries, entry => entry.Action == "agent.request.outdated" && entry.ArgsRedacted!.Contains("cannot be read", StringComparison.Ordinal));
        Assert.False((await h.Requests.ApproveAsync(first, null, _ct)).Done);
        Assert.True((await h.Requests.ApproveAsync(second, null, _ct)).Done);
    }

    [Fact]
    public async Task TheNameOnTheCardIsTheNameItGets()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Policy with { Permanent = AgentCreationMode.Auto });
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        await h.Requests.CreateAsync(new AgentToolCaller("another", null), [CreationHarness.Spec()], 0, _ct);
        var shown = h.Requests.Waiting.Select(request => (request.Id, request.Items[0].Plan.Settings.Name)).ToList();
        Assert.Equal(["tmp-scan", "tmp-scan-2"], shown.Select(card => card.Name));

        // In the other order than they were asked for.
        foreach (var (id, name) in shown.AsEnumerable().Reverse())
        {
            Assert.True((await h.Requests.ApproveAsync(id, null, _ct)).Done);
            Assert.Equal(name, (await h.Agents.Agents.ListAsync(_ct)).MaxBy(agent => agent.Id)!.Name);
        }
    }

    [Fact]
    public async Task TheSameCallSentAgainOnAutoMakesTheAgentsOnce()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto with { MaxAlive = 1 });

        var first = await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        var again = await h.CreateAgentsAsync(_ct, CreationHarness.Spec());

        Assert.Equal(first, again);
        Assert.Single(await h.Agents.Agents.ListAsync(_ct));

        // Another caller, or later: that is a wish of its own.
        await Assert.ThrowsAsync<AgentRefusedException>(() => h.Requests.CreateAsync(new AgentToolCaller("another", null), [CreationHarness.Spec()], 0, _ct));
        Assert.Empty(await h.Settings.SaveAsync(CreationHarness.Auto, _ct));
        h.Clock.Advance(AgentCreationRules.SentAgainWithin + TimeSpan.FromSeconds(1));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec());
        Assert.Equal(2, (await h.Agents.Agents.ListAsync(_ct)).Count);
    }

    [Fact]
    public async Task TheSameCallTwiceAtOnceMakesTheAgentsOnce()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);

        var answers = await Task.WhenAll(h.CreateAgentsAsync(_ct, CreationHarness.Spec()), h.CreateAgentsAsync(_ct, CreationHarness.Spec()));

        Assert.Equal(answers[0], answers[1]);
        Assert.Single(await h.Agents.Agents.ListAsync(_ct));
    }

    [Fact]
    public async Task FirstTasksCountAgainstTheOpenTasksOfACaller()
    {
        await using var h = await CreationHarness.CreateAsync(_ct, CreationHarness.Auto);
        var busy = await h.Agents.AgentAsync(_ct, AgentSamples.Settings(name: "busy"));
        for (var number = 0; number < AgentDelegation.MaxOpenPerClient - 1; number++)
        {
            await h.Agents.Tasks.EnqueueAsync(new NewAgentTask(busy.Id, "x", null, AgentTaskSources.Api, RequestedBy: "claude"), h.Clock.GetUtcNow(), _ct);
        }

        var over = await Assert.ThrowsAsync<AgentRefusedException>(() => h.CreateAgentsAsync(_ct, CreationHarness.Spec("one"), CreationHarness.Spec("two")));
        await h.CreateAgentsAsync(_ct, CreationHarness.Spec("one"), CreationHarness.Spec("two", prompt: null));

        Assert.Contains("2 more would pass the limit", over.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAuditNamesEveryRuleThatWasSaved()
    {
        await using var h = await CreationHarness.CreateAsync(_ct);

        await h.Settings.SaveAsync(CreationHarness.Policy with { AskWhenItCanChange = false }, _ct);

        var line = h.Agents.Audit.Entries.Last(entry => entry.Action == "agent.creation.saved").ArgsRedacted!;
        Assert.Contains("still ask when it can change something off", line, StringComparison.Ordinal);
        Assert.Contains("models fake-model, fake-large", line, StringComparison.Ordinal);
    }
}
