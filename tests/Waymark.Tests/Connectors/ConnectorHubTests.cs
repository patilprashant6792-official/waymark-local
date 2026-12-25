using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;
using Waymark.Host.Connectors;

namespace Waymark.Tests.Connectors;

public sealed class ConnectorHubTests
{
    private const string FindTool = "con_tickets_find_tickets";
    private const string CommentTool = "con_tickets_add_comment";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task OnlyTheConnectorsOwnAgentMayCallItsTools()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct);
        var (_, other) = await h.ConnectedAsync(_ct, slug: "board");
        var plain = await h.Agents.AgentAsync(_ct);

        Assert.Null(await h.Hub.RefusalAsync(agent.Id, FindTool, _ct));
        Assert.Contains("There is no tool", await h.Hub.RefusalAsync(null, FindTool, _ct), StringComparison.Ordinal);
        Assert.Contains("does not have", await h.Hub.RefusalAsync(plain.Id, FindTool, _ct), StringComparison.Ordinal);
        Assert.Contains("does not belong", await h.Hub.RefusalAsync(other.Id, FindTool, _ct), StringComparison.Ordinal);
        Assert.Empty(await h.Hub.ToolsOfAsync(plain.Id, _ct));
        Assert.Equal(2, (await h.Hub.ToolsOfAsync(agent.Id, _ct)).Count);
    }

    [Fact]
    public async Task WhatTheOwnerSwitchesOffIsRefusedAtOnce()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct);

        await h.Admin.SetToolAsync(agent.Id, "find_tickets", false, true, _ct);
        Assert.Contains("switched off", await h.Hub.RefusalAsync(agent.Id, FindTool, _ct), StringComparison.Ordinal);

        await h.Admin.SetAccessAsync(agent.Id, ConnectorAccess.Look, _ct);
        Assert.Contains("switched off", await h.Hub.RefusalAsync(agent.Id, CommentTool, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallsShareOneSessionThatCarriesTheSignInAndTheAccess()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        await h.Store.WriteSecretAsync(connector.Id, ConnectorSecrets.Field("X-Org"), "acme", DateTimeOffset.UtcNow, _ct);

        Assert.Equal("answer of find_tickets", (await h.Hub.CallAsync(agent.Id, FindTool, null, _ct)).Text);
        await h.Hub.CallAsync(agent.Id, CommentTool, null, _ct);

        var target = Assert.Single(h.App.Opened);
        Assert.Equal(("acme", "false"), (target.Headers["X-Org"], target.Headers["X-Read-Only"]));
        Assert.Null(target.Page);
        Assert.Equal("typed-value", await target.Secrets.ReadAsync(ConnectorSecrets.Token, _ct));

        // This app is told by a header whether changes are allowed, so an agent that may only look gets a session without it.
        await h.Admin.SetAccessAsync(agent.Id, ConnectorAccess.Look, _ct);
        await h.Hub.CallAsync(agent.Id, FindTool, null, _ct);
        Assert.Equal(2, h.App.Opened.Count);
        Assert.False(h.App.Opened[1].Headers.ContainsKey("X-Read-Only"));
    }

    [Fact]
    public async Task LookingIsTriedOnceMoreButAChangeNeverIs()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct);

        h.App.FailCall.Enqueue(new ConnectorUnavailableException("The line broke."));
        var look = await h.Hub.CallAsync(agent.Id, FindTool, null, _ct);
        h.App.FailCall.Enqueue(new ConnectorUnavailableException("The line broke."));
        var change = await h.Hub.CallAsync(agent.Id, CommentTool, null, _ct);

        Assert.False(look.IsError);
        Assert.True(change.IsError);
        Assert.Contains("may have happened", change.Text, StringComparison.Ordinal);
        Assert.Equal(["find_tickets", "find_tickets", "add_comment"], h.App.Called);
    }

    [Fact]
    public async Task ALookThatFailsTwiceSaysSo()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct);
        h.App.FailOpen.Enqueue(new ConnectorUnavailableException("Down."));
        h.App.FailOpen.Enqueue(new ConnectorUnavailableException("Down."));

        Assert.Equal(new ConnectorCallResult("Down.", true), await h.Hub.CallAsync(agent.Id, FindTool, null, _ct));
    }

    [Fact]
    public async Task ASignOutIsRecordedAndHoldsTheAgent()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        h.App.FailCall.Enqueue(new ConnectorSignedOutException("Not accepted."));

        var answer = await h.Hub.CallAsync(agent.Id, FindTool, null, _ct);

        Assert.True(answer.IsError);
        Assert.Contains("tell the owner to sign in again", answer.Text, StringComparison.Ordinal);
        Assert.Equal((ConnectorState.SignedOut, "Not accepted."), ((await h.Store.GetAsync(connector.Id, _ct))!.State, (await h.Store.GetAsync(connector.Id, _ct))!.StateDetail));
        Assert.Contains("signed out", await h.Hub.RefusalAsync(agent.Id, FindTool, _ct), StringComparison.Ordinal);
        Assert.Contains("signed out", (await h.Hub.PrepareAsync(agent, _ct)).Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOldToolListIsReadAgainBeforeARun()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct, at: DateTimeOffset.UtcNow - ConnectorHub.ToolsFreshFor);
        h.App.Tools.Add(ConnectorSamples.Find with { Name = "find_people" });

        var run = await h.Hub.PrepareAsync(agent, _ct);

        Assert.Null(run.Problem);
        Assert.DoesNotContain(run.Tools, tool => tool.RemoteName == "find_people");
        Assert.Equal(ConnectorToolReview.New, (await h.Store.ListToolsAsync(agent.Id, _ct)).Single(tool => tool.RemoteName == "find_people").Review);
        await h.Hub.PrepareAsync(agent, _ct);
        Assert.Single(h.App.Opened);
    }

    [Fact]
    public async Task AnAppThatIsDownDoesNotStopTheRun()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct, at: DateTimeOffset.UtcNow.AddDays(-1));
        h.App.FailOpen.Enqueue(new ConnectorUnavailableException("Down."));

        var run = await h.Hub.PrepareAsync(agent, _ct);

        Assert.Null(run.Problem);
        Assert.Equal(2, run.Tools.Count);
    }

    [Fact]
    public async Task WithEveryToolOffThereIsNothingToRun()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct, ConnectorAccess.Look);
        await h.Store.SetToolAsync(agent.Id, "find_tickets", false, true, _ct);

        Assert.Contains("Every tool of Tickets is off", (await h.Hub.PrepareAsync(agent, _ct)).Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCallersOwnCancellationIsNotTurnedIntoAnAnswer()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (_, agent) = await h.ConnectedAsync(_ct);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Hub.CallAsync(agent.Id, FindTool, null, stop.Token));
    }
}
