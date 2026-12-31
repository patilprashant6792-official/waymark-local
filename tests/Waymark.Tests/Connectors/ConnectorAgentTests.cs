using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Connectors;

/// <summary>What is different about the agent of a connected app: its tools, its approvals, its transcript, its place and its settings.</summary>
public sealed class ConnectorAgentTests
{
    private const string FindTool = "con_tickets_find_tickets";
    private const string CommentTool = "con_tickets_add_comment";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ItsRunHasTheAppsToolsAndAChangeWaitsWithItsWholeText()
    {
        var body = new string('x', 3_000);
        await using var h = await ConnectorHarness.CreateAsync(_ct, ScriptedProvider.Of(
            AgentSamples.CallTurn(("c1", FindTool, "{}")),
            AgentSamples.CallTurn(("c2", CommentTool, $"{{\"body\":\"{body}\",\"workspace\":\"theirs\"}}")),
            AgentSamples.TextTurn("Commented.")));
        h.Agents.Factory.Host = FakeToolHost.With(FindTool, CommentTool);
        var (_, agent) = await h.ConnectedAsync(_ct);
        var task = await h.Agents.ClaimedTaskAsync(agent, _ct, workspace: null);

        await h.Executor().RunAsync(task, _ct);

        Assert.Equal(AgentTaskStatus.Succeeded, (await h.Agents.Tasks.GetAsync(task.Id, _ct))!.Status);
        Assert.True(h.Agents.Factory.Grant!.Tools.SetEquals([FindTool, CommentTool, WallRules.ToolName]));
        Assert.Null(h.Agents.Factory.Grant.Workspaces);
        var asked = Assert.Single(h.Agents.Approvals.Requests);
        Assert.Equal((CommentTool, new AgentToolLabel("Comment on a ticket", "Tickets"), (string?)null), (asked.Tool, asked.Label, asked.Workspace));
        Assert.Contains(body, asked.Arguments, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatTheAppReturnsIsNotKeptInTheTranscript()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, ScriptedProvider.Of(AgentSamples.CallTurn(("c1", FindTool, "{}")), AgentSamples.TextTurn("Found it.")));
        h.Agents.Factory.Host = new FakeToolHost([AgentSamples.Spec(FindTool)], (_, _) => new AgentToolOutput("private words", false));
        var (_, agent) = await h.ConnectedAsync(_ct);
        var task = await h.Agents.ClaimedTaskAsync(agent, _ct, workspace: null);

        await h.Executor().RunAsync(task, _ct);

        var steps = (await h.Agents.Tasks.ListStepsAsync(task.Id, 100, _ct)).Select(step => step.Step).ToList();
        Assert.Equal("13 characters from Tickets. The content is not kept here.", steps.Single(step => step.Kind == AgentStepKind.ToolResult).Text);
        Assert.DoesNotContain(steps, step => step.Text.Contains("private words", StringComparison.Ordinal));
        Assert.Contains("connected to Tickets", steps[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangeSetToRunWithoutAskingDoesNotWait()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, ScriptedProvider.Of(AgentSamples.CallTurn(("c1", CommentTool, "{}")), AgentSamples.TextTurn("done")));
        h.Agents.Factory.Host = FakeToolHost.With(CommentTool);
        var (_, agent) = await h.ConnectedAsync(_ct);
        await h.Store.SetToolAsync(agent.Id, "add_comment", true, false, _ct);

        await h.Executor().RunAsync(await h.Agents.ClaimedTaskAsync(agent, _ct, workspace: null), _ct);

        Assert.Empty(h.Agents.Approvals.Requests);
        Assert.Equal(CommentTool, Assert.Single(h.Agents.Factory.Host.Calls).Name);
    }

    [Fact]
    public async Task ARunOfASignedOutAppFailsWithTheReason()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        var task = await h.Agents.ClaimedTaskAsync(agent, _ct, workspace: null);
        await h.Store.SetStateAsync(connector.Id, ConnectorState.SignedOut, null, DateTimeOffset.UtcNow, _ct);

        await h.Executor().RunAsync(task, _ct);

        var ended = (await h.Agents.Tasks.GetAsync(task.Id, _ct))!;
        Assert.Equal(AgentTaskStatus.Failed, ended.Status);
        Assert.Contains("Tickets is signed out", ended.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASignedOutAppHoldsTheQueueInsteadOfFailingIt()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        var worker = new AgentWorker(
            h.Agents.Agents, h.Agents.Tasks, h.Agents.Jobs, h.Agents.Queue, h.Agents.Providers, h.Agents.Keys, h.Agents.Health, h.Executor(), h.Agents.Runs, h.Agents.Signal,
            h.Agents.Config, h.Agents.Events, TimeProvider.System, h.Agents.Options, h.Agents.Workspaces, h.Agents.Wall, Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentWorker>.Instance, h.Readiness);
        Assert.Empty(await worker.ExcludedAgentsAsync(_ct));
        Assert.Null(await h.Readiness.HoldAsync(agent, 0, _ct));

        await h.Store.SetStateAsync(connector.Id, ConnectorState.SignedOut, null, DateTimeOffset.UtcNow, _ct);

        Assert.Equal([agent.Id], await worker.ExcludedAgentsAsync(_ct));
        Assert.Equal("Tickets is signed out", (await h.Readiness.HoldAsync(agent, 0, _ct))!.Brief);
        Assert.Null(await h.Readiness.ConnectorHoldAsync(await h.Agents.AgentAsync(_ct), _ct));
    }

    [Fact]
    public async Task WorkForItCarriesNoWorkspaceWhateverTheCallerNames()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct);

        await h.Agents.Delegation().RunAsync(new AgentToolCaller("claude", null), agent.Name, "Find it.", "Shop", null, 0, _ct);

        Assert.Null(Assert.Single(await h.Agents.Tasks.ListAsync(new AgentTaskQuery(agent.Id), _ct)).Workspace);
    }

    [Fact]
    public async Task SeveralTasksAreReportedInOneAnswer()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, first) = await h.ConnectedAsync(_ct);
        var (_, second) = await h.ConnectedAsync(_ct, slug: "board");
        var caller = new AgentToolCaller("claude", null);
        var service = h.Agents.Delegation();
        await service.RunAsync(caller, first.Name, "One.", null, null, 0, _ct);
        await service.RunAsync(caller, second.Name, "Two.", null, null, 0, _ct);
        var ids = (await h.Agents.Tasks.ListAsync(new AgentTaskQuery(), _ct)).Select(task => task.Id).ToList();

        var text = await service.StatusOfSeveralAsync(caller, string.Join(", ", ids), 0, _ct);

        Assert.All(ids, id => Assert.Contains($"#{id}", text, StringComparison.Ordinal));
        await Assert.ThrowsAsync<ArgumentException>(() => service.StatusOfSeveralAsync(caller, "1,x", 0, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.StatusOfSeveralAsync(caller, " , ", 0, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.StatusOfSeveralAsync(caller, string.Join(',', Enumerable.Range(1, 11)), 0, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.StatusOfSeveralAsync(caller, "999999", 0, _ct));
    }

    [Fact]
    public async Task TheOwnerMaySetItsModelAndLimitsAndNothingElse()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct);
        var admin = h.Agents.Admin();

        var saved = await admin.SaveAsync(agent.Id, agent.Settings with { Model = "bigger", Limits = agent.Settings.Limits with { DailyTokenBudget = 5_000 } }, _ct);
        var renamed = await admin.SaveAsync(agent.Id, agent.Settings with { Name = "other" }, _ct);
        var armed = await admin.SaveAsync(agent.Id, agent.Settings with { Tools = ["code_read"] }, _ct);

        Assert.True(saved.Saved, string.Join(" ", saved.Errors));
        Assert.Equal(("bigger", 5_000L, agent.ConnectorId), (saved.Agent!.Settings.Model, saved.Agent.Settings.Limits.DailyTokenBudget, saved.Agent.ConnectorId));
        Assert.False(renamed.Saved);
        Assert.False(armed.Saved);
        Assert.Empty((await h.Agents.Agents.GetAsync(agent.Id, _ct))!.Settings.Tools);
    }

    [Fact]
    public async Task ItCannotBeDeletedOrCopiedOnItsOwn()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct);
        var admin = h.Agents.Admin();

        Assert.False(await admin.DeleteAsync(agent.Id, _ct));
        Assert.False((await admin.DuplicateAsync(agent.Id, _ct)).Saved);
        Assert.NotNull(await h.Agents.Agents.GetAsync(agent.Id, _ct));
    }

    [Fact]
    public void ItsPromptNamesTheAppAsItsPlaceAndNoWaymarkGuides()
    {
        var agent = AgentSamples.Definition() with { ConnectorId = 1 };

        foreach (var prompt in new[] { AgentPrompt.ComposeConversation(agent, null), AgentPrompt.Compose(agent, AgentSamples.Task(workspace: null), DateTimeOffset.UnixEpoch) })
        {
            Assert.Contains("the one app you are connected to", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("any workspace", prompt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("guide: true", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("memory_recall", prompt, StringComparison.Ordinal);
        }
    }
}
