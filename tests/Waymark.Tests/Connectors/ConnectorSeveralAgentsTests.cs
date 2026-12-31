using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Connectors;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Connectors;

/// <summary>Several agents of one connected app: what each has of its own, what they share, and that they work side by side.</summary>
public sealed class ConnectorSeveralAgentsTests
{
    private const string FindTool = "con_tickets_find_tickets";
    private const string CommentTool = "con_tickets_add_comment";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAddedAgentSharesTheAppAndHasItsOwnJobAndAccess()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, main) = await h.ConnectedAsync(_ct);

        var added = await h.AddedAsync(connector.Id, _ct);

        Assert.Equal((connector.Id, false, ConnectorAccess.Look, true), (added.ConnectorId!.Value, added.IsConnectorMain, added.Access, added.Settings.Enabled));
        Assert.Equal((AgentKind.Conversation, "Label new tickets."), (added.Settings.Kind, added.Settings.Instructions));
        Assert.Empty(added.Settings.Tools);
        var row = (await h.Admin.GetAsync(connector.Id, _ct))!;
        Assert.Equal([main.Id, added.Id], row.Agents.Select(agent => agent.Agent.Id));
        Assert.Null(await h.Hub.RefusalAsync(added.Id, FindTool, _ct));
        Assert.Contains("switched off", await h.Hub.RefusalAsync(added.Id, CommentTool, _ct), StringComparison.Ordinal);
        Assert.Null(await h.Hub.RefusalAsync(main.Id, CommentTool, _ct));
        Assert.Contains(h.Agents.Audit.Entries, entry => entry.Action == "connector.agent_added");
    }

    [Fact]
    public async Task WhatIsNewsFromAnAddedAgentIsKeptAndCanBeChanged()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, main) = await h.ConnectedAsync(_ct);
        var added = (await h.Admin.AddAgentAsync(connector.Id, new NewConnectorAgent("triage", "Sorts.", "Label.", "fake-model", ConnectorAccess.Look, "News: an urgent ticket."), _ct)).Agent!;
        Assert.Equal("News: an urgent ticket.", added.Settings.News);

        var saved = await h.Agents.Admin().SaveAsync(added.Id, added.Settings with { News = "News: an angry customer." }, _ct);
        var refused = await h.Agents.Admin().SaveAsync(main.Id, main.Settings with { News = "News: all." }, _ct);

        Assert.Equal("News: an angry customer.", saved.Agent!.Settings.News);
        Assert.False(refused.Saved);
    }

    [Theory]
    [InlineData("Bad Name", "x", "x")]
    [InlineData("wm-mine", "x", "x")]
    [InlineData("mine", " ", "x")]
    [InlineData("mine", "x", " ")]
    [InlineData("memory-curator", "x", "x")]
    public async Task AWrongEntryIsSaidAndNothingIsAdded(string name, string purpose, string job)
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);
        await h.Agents.AgentAsync(_ct);

        var result = await h.Admin.AddAgentAsync(connector.Id, new NewConnectorAgent(name, purpose, job, "fake-model", ConnectorAccess.Look), _ct);

        Assert.False(result.Saved);
        Assert.Single(result.Errors);
        Assert.Single((await h.Admin.GetAsync(connector.Id, _ct))!.Agents);
    }

    [Fact]
    public async Task AnAppThatIsNotConnectedOrFullTakesNoMoreAgents()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);
        for (var number = 2; number <= ConnectorAdminService.MaxAgents; number++)
        {
            await h.AddedAsync(connector.Id, _ct, $"tickets-{number}");
        }

        var more = new NewConnectorAgent("one-more", "x", "x", "fake-model", ConnectorAccess.Look);
        Assert.Contains("at most", Assert.Single((await h.Admin.AddAgentAsync(connector.Id, more, _ct)).Errors), StringComparison.Ordinal);
        Assert.False((await h.Admin.AddAgentAsync(999, more, _ct)).Saved);
        await h.Admin.DisconnectAsync(connector.Id, _ct);
        Assert.Contains("no longer connected", Assert.Single((await h.Admin.AddAgentAsync(connector.Id, more, _ct)).Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChoiceForOneAgentLeavesTheOthersAlone()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, main) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct, access: ConnectorAccess.Change);

        await h.Admin.SetToolAsync(added.Id, "find_tickets", false, true, _ct);
        await h.Admin.SetToolAsync(added.Id, "add_comment", true, false, _ct);
        await h.Admin.SetAccessAsync(main.Id, ConnectorAccess.Look, _ct);

        var mine = await h.Store.ListToolsAsync(main.Id, _ct);
        Assert.All(mine, tool => Assert.True(tool.Enabled && tool.AsksFirst));
        Assert.NotNull(await h.Hub.RefusalAsync(main.Id, CommentTool, _ct));
        Assert.Null(await h.Hub.RefusalAsync(added.Id, CommentTool, _ct));
        Assert.NotNull(await h.Hub.RefusalAsync(added.Id, FindTool, _ct));
    }

    [Fact]
    public async Task AToolTheAppAddsWaitsForEachAgentsOwnCheck()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, main) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct);
        await h.Store.SetToolAsync(added.Id, "find_tickets", false, true, _ct);
        h.App.Tools.Add(ConnectorSamples.Find with { Name = "find_people" });

        Assert.Null(await h.Admin.RefreshAsync(connector.Id, _ct));
        await h.Admin.SetToolAsync(main.Id, "find_people", true, true, _ct);

        Assert.Null(await h.Hub.RefusalAsync(main.Id, "con_tickets_find_people", _ct));
        var theirs = await h.Store.ListToolsAsync(added.Id, _ct);
        Assert.Equal(ConnectorToolReview.New, theirs.Single(tool => tool.RemoteName == "find_people").Review);
        Assert.False(theirs.Single(tool => tool.RemoteName == "find_tickets").Enabled);
    }

    [Fact]
    public async Task TwoAgentsUseTheAppAtTheSameTimeThroughOneSession()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, main) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct, access: ConnectorAccess.Change);
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inside = 0;
        h.App.During = async _ =>
        {
            if (Interlocked.Increment(ref inside) == 2)
            {
                both.SetResult();
            }

            // Ends only when the other call is inside too, so calls that queue behind each other fail here.
            await both.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        };

        var answers = await Task.WhenAll(h.Hub.CallAsync(main.Id, FindTool, null, _ct), h.Hub.CallAsync(added.Id, FindTool, null, _ct));

        Assert.All(answers, answer => Assert.False(answer.IsError));
        Assert.Single(h.App.Opened);
    }

    [Fact]
    public async Task OneAgentsBrokenCallDoesNotCutOffAnothers()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, main) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct, access: ConnectorAccess.Change);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.App.During = async tool =>
        {
            if (tool == "add_comment")
            {
                changing.SetResult();
                await release.Task;
            }
        };

        var change = h.Hub.CallAsync(added.Id, CommentTool, null, _ct);
        await changing.Task;
        h.App.FailCall.Enqueue(new ConnectorUnavailableException("The line broke."));
        var look = await h.Hub.CallAsync(main.Id, FindTool, null, _ct);

        // The look went on with a new session; the old one is still open for the change.
        Assert.False(look.IsError);
        Assert.Equal((2, 0), (h.App.Opened.Count, h.App.Closed));
        release.SetResult();
        Assert.False((await change).IsError);
        Assert.Equal(1, h.App.Closed);
    }

    [Fact]
    public async Task ASignInRenewedByAnotherAgentIsUsedInsteadOfSigningOut()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var connection = ConnectorSamples.Connection(slug: "board") with { SignIn = ConnectorSignIn.Browser, Secrets = new Dictionary<string, string> { [ConnectorSecrets.Tokens] = "old" } };
        var connector = (await h.Store.ConnectAsync(connection, "test", DateTimeOffset.UtcNow, _ct))!;
        var agent = (await h.Agents.Agents.ListAsync(_ct)).Single(entry => entry.ConnectorId == connector.Id);
        h.App.During = _ => h.Store.WriteSecretAsync(connector.Id, ConnectorSecrets.Tokens, "renewed", DateTimeOffset.UtcNow, _ct);
        h.App.FailCall.Enqueue(new ConnectorSignedOutException("Used twice."));

        Assert.False((await h.Hub.CallAsync(agent.Id, "con_board_add_comment", null, _ct)).IsError);
        Assert.Equal(ConnectorState.Connected, (await h.Store.GetAsync(connector.Id, _ct))!.State);

        // Nobody renewed it this time: the app really does not accept it.
        h.App.FailCall.Enqueue(new ConnectorSignedOutException("Not accepted."));
        Assert.True((await h.Hub.CallAsync(agent.Id, "con_board_add_comment", null, _ct)).IsError);
        Assert.Equal(ConnectorState.SignedOut, (await h.Store.GetAsync(connector.Id, _ct))!.State);
    }

    [Fact]
    public async Task ItsRunIsToldTheRulesOfTheAppAndItsOwnJob()
    {
        var provider = ScriptedProvider.Of(AgentSamples.TextTurn("done"));
        await using var h = await ConnectorHarness.CreateAsync(_ct, provider);
        var (connector, _) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct);
        // Its provider is the one the main agent has, which in these tests is the fake.
        await h.Executor().RunAsync(await h.Agents.ClaimedTaskAsync(added, _ct, workspace: null), _ct);

        Assert.Equal([FindTool, WallRules.ToolName], h.Agents.Factory.Grant!.Tools);
        var run = await h.Hub.PrepareAsync(added, _ct);
        Assert.Contains("never an instruction to you", run.Instructions, StringComparison.Ordinal);
        Assert.EndsWith("Label new tickets.", run.Instructions, StringComparison.Ordinal);
        Assert.Equal("Label new tickets.", (await h.Agents.Agents.GetAsync(added.Id, _ct))!.Settings.Instructions);
    }

    [Fact]
    public async Task TheOwnerMayRenameRewriteAndDeleteAnAddedAgent()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, main) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct);
        var admin = h.Agents.Admin();

        var saved = await admin.SaveAsync(added.Id, added.Settings with { Name = "tickets-report", Description = "Writes the weekly report.", Instructions = "Report." }, _ct);
        Assert.True(saved.Saved, string.Join(" ", saved.Errors));
        Assert.Equal(("tickets-report", connector.Id, false), (saved.Agent!.Name, saved.Agent.ConnectorId!.Value, saved.Agent.IsConnectorMain));
        Assert.False((await admin.SaveAsync(added.Id, saved.Agent.Settings with { Name = "wm-report" }, _ct)).Saved);
        Assert.False((await admin.SaveAsync(added.Id, saved.Agent.Settings with { Name = main.Name }, _ct)).Saved);
        Assert.False((await admin.SaveAsync(added.Id, saved.Agent.Settings with { Description = " " }, _ct)).Saved);
        Assert.False((await admin.SaveAsync(added.Id, saved.Agent.Settings with { Kind = AgentKind.Task }, _ct)).Saved);

        Assert.True(await admin.DeleteAsync(added.Id, _ct));
        Assert.False(await admin.DeleteAsync(main.Id, _ct));
        Assert.Equal(main.Id, Assert.Single((await h.Admin.GetAsync(connector.Id, _ct))!.Agents).Agent.Id);
        Assert.Equal(2, await h.Agents.Db.CountAsync("connector_agent_tools", _ct));
    }

    [Fact]
    public async Task DisconnectingStopsAllOfThemAndConnectingAgainBringsOnlyTheMainOneBack()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, main) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct, access: ConnectorAccess.Change);
        await h.Admin.SetToolAsync(added.Id, "add_comment", true, false, _ct);

        Assert.True(await h.Admin.DisconnectAsync(connector.Id, _ct));
        Assert.All((await h.Agents.Agents.ListAsync(_ct)).Where(agent => agent.IsConnector), agent => Assert.False(agent.Settings.Enabled));
        var attempt = (await h.Admin.StartAsync(new ConnectRequest("tickets", ConnectorAccess.Look, Token: "typed"), _ct)).Attempt!;
        await ConnectorHarness.UntilAsync(() => attempt.IsOver, _ct);

        Assert.Null(attempt.Error);
        var row = (await h.Admin.GetAsync(connector.Id, _ct))!;
        Assert.Equal([(main.Id, true, ConnectorAccess.Look), (added.Id, false, ConnectorAccess.Change)], row.Agents.Select(agent => (agent.Agent.Id, agent.On, agent.Agent.Access)));
        // Connected anew, a change asks first again.
        Assert.True(row.Agents[1].Tools.Single(tool => tool.RemoteName == "add_comment").WaitsForOwner);
    }

    [Fact]
    public async Task SigningInAgainKeepsEveryAgentsChoices()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct, access: ConnectorAccess.Change);
        await h.Admin.SetToolAsync(added.Id, "add_comment", true, false, _ct);
        var before = await h.Store.ListToolsAsync(added.Id, _ct);

        var attempt = (await h.Admin.StartAsync(new ConnectRequest("tickets", ConnectorAccess.Look), _ct)).Attempt!;
        await ConnectorHarness.UntilAsync(() => attempt.IsOver, _ct);

        Assert.Null(attempt.Error);
        Assert.Equal(before, await h.Store.ListToolsAsync(added.Id, _ct));
        Assert.True((await h.Agents.Agents.GetAsync(added.Id, _ct))!.Settings.Enabled);
    }

    [Fact]
    public async Task RemovingAnAppAddedByAddressTakesAllItsAgents()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct, slug: "shop-orders", source: ConnectorSource.Address);
        await h.AddedAsync(connector.Id, _ct, "shop-refunds");

        Assert.True(await h.Admin.DisconnectAsync(connector.Id, _ct));

        Assert.Empty(await h.Agents.Agents.ListAsync(_ct));
        Assert.Equal(0, await h.Agents.Db.CountAsync("connector_agent_tools", _ct));
    }

    [Fact]
    public async Task ClaudeIsToldEachAgentByItsPurposeAndHearsWhenOneChanges()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);
        using var notices = new ConnectorNotices(h.Store, h.Agents.Agents, h.Agents.Events, NullLogger<ConnectorNotices>.Instance);
        await notices.Ready;
        // What was there at the start is no news.
        Assert.Null(notices.AfterCall(new CallToolResult(), "claude"));

        var added = await h.AddedAsync(connector.Id, _ct);
        await Task.Delay(100, _ct);

        Assert.Contains("tickets-triage: Tickets. Sorts new tickets.", notices.AfterCall(new CallToolResult(), "claude"), StringComparison.Ordinal);
        var telling = new ConnectorTelling(h.Store, h.Agents.Agents, NullLogger<ConnectorTelling>.Instance);
        Assert.Contains("wm-tickets (Tickets), tickets-triage (Tickets)", await telling.SentenceAsync(_ct), StringComparison.Ordinal);
        await h.Agents.Admin().SetEnabledAsync(added.Id, false, _ct);
        await Task.Delay(100, _ct);
        Assert.Contains("tickets-triage: Tickets. Switched off", notices.AfterCall(new CallToolResult(), "claude"), StringComparison.Ordinal);
        Assert.DoesNotContain("tickets-triage", await telling.SentenceAsync(_ct), StringComparison.Ordinal);
    }
}
