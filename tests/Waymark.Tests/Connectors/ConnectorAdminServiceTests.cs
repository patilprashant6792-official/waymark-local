using Waymark.Connectors.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Connectors;

namespace Waymark.Tests.Connectors;

public sealed class ConnectorAdminServiceTests
{
    private const string Page = "https://signin.example.com/authorize?client_id=1&state=one-time";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAppWithATokenConnectsAndGetsItsAgent()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        var attempt = await DoneAsync(h, new ConnectRequest("tickets", ConnectorAccess.Look, Token: " typed "));

        Assert.Equal(ConnectorAttemptStatus.Connected, attempt.Status);
        Assert.Empty(attempt.Secrets);
        var row = Assert.Single(await h.Admin.ListAsync(_ct));
        Assert.Equal(attempt.ConnectorId, row.Connector.Id);
        Assert.Equal("typed", await h.Store.ReadSecretAsync(row.Connector.Id, ConnectorSecrets.Token, _ct));
        var settings = row.Main!.Agent.Settings;
        Assert.Equal(("wm-tickets", AgentKind.Conversation, ConnectorManifests.DefaultModel, true), (settings.Name, settings.Kind, settings.Model, settings.Enabled));
        Assert.Equal(ConnectorManifests.DefaultDailyTokens, settings.Limits.DailyTokenBudget);
        Assert.Empty(settings.Tools);
        Assert.Contains(h.Agents.Audit.Entries, entry => entry.Action == "connector.connected" && entry.Target == "tickets");
        Assert.DoesNotContain(h.Agents.Audit.Entries, entry => entry.ToString().Contains("typed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMissingTokenIsSaidBeforeAnythingStarts()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        Assert.Contains("access token is missing", Assert.Single((await h.Admin.StartAsync(new ConnectRequest("tickets", ConnectorAccess.Look), _ct)).Errors), StringComparison.Ordinal);
        Assert.NotEmpty((await h.Admin.StartAsync(new ConnectRequest("tickets", ConnectorAccess.Look, Token: "two\nlines"), _ct)).Errors);
        Assert.NotEmpty((await h.Admin.StartAsync(new ConnectRequest("nothing", ConnectorAccess.Look), _ct)).Errors);
        Assert.Empty(h.App.Opened);
    }

    [Fact]
    public async Task ABrowserSignInWaitsForExactlyItsOwnAnswer()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        h.App.SignInPage = new Uri(Page);
        var attempt = (await h.Admin.StartAsync(new ConnectRequest("board", ConnectorAccess.Look), _ct)).Attempt!;
        await ConnectorHarness.UntilAsync(() => attempt.Status == ConnectorAttemptStatus.WaitingForOwner, _ct);

        Assert.Equal(Page, attempt.Page!.AbsoluteUri);
        Assert.False(h.Admin.Complete("other", "code", null, null));
        Assert.False(h.Admin.Complete(null, "code", null, null));
        Assert.False(h.Admin.Complete(string.Empty, "code", null, null));
        Assert.True(h.Admin.Complete("one-time", "code", "https://signin.example.com", null));
        await ConnectorHarness.UntilAsync(() => attempt.IsOver, _ct);

        Assert.Equal(ConnectorAttemptStatus.Connected, attempt.Status);
        Assert.Equal(new ConnectorSignInAnswer("code", "one-time", "https://signin.example.com"), h.App.Answer);
        Assert.False(h.Admin.Complete("one-time", "code", null, null));
        Assert.Equal("signed-in", await h.Store.ReadSecretAsync(attempt.ConnectorId!.Value, ConnectorSecrets.Tokens, _ct));
        Assert.Equal("http://localhost:5080/connectors/callback", h.Admin.RedirectAddress.AbsoluteUri);
    }

    [Fact]
    public async Task ARefusedSignInLeavesNothingBehind()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        h.App.SignInPage = new Uri(Page);
        var attempt = (await h.Admin.StartAsync(new ConnectRequest("board", ConnectorAccess.Look), _ct)).Attempt!;
        await ConnectorHarness.UntilAsync(() => attempt.Status == ConnectorAttemptStatus.WaitingForOwner, _ct);

        Assert.True(h.Admin.Complete("one-time", null, null, "access_denied"));
        await ConnectorHarness.UntilAsync(() => attempt.IsOver, _ct);

        Assert.Equal((ConnectorAttemptStatus.Failed, "You did not allow it on the app's page."), (attempt.Status, attempt.Error));
        Assert.Empty(await h.Store.ListAsync(_ct));
    }

    [Theory]
    [InlineData("http://signin.example.com/authorize?state=x")]
    [InlineData("https://signin.example.com/authorize")]
    public async Task ASignInPageThatCannotBeTrustedIsNotShown(string page)
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        h.App.SignInPage = new Uri(page);

        var attempt = await DoneAsync(h, new ConnectRequest("board", ConnectorAccess.Look));

        Assert.Equal(ConnectorAttemptStatus.Failed, attempt.Status);
        Assert.Null(attempt.Page);
    }

    [Fact]
    public async Task CancellingEndsTheWait()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        h.App.SignInPage = new Uri(Page);
        var attempt = (await h.Admin.StartAsync(new ConnectRequest("board", ConnectorAccess.Look), _ct)).Attempt!;
        await ConnectorHarness.UntilAsync(() => attempt.Status == ConnectorAttemptStatus.WaitingForOwner, _ct);

        h.Admin.Cancel(attempt.Id);
        await ConnectorHarness.UntilAsync(() => attempt.IsOver, _ct);

        Assert.Null(h.Admin.Attempt(attempt.Id));
        Assert.False(h.Admin.Complete("one-time", "code", null, null));
    }

    [Fact]
    public async Task AnAppThatFailsOrOffersNothingIsNotConnected()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        h.App.FailOpen.Enqueue(new ConnectorUnavailableException("Down."));

        Assert.Equal("Down.", (await DoneAsync(h, new ConnectRequest("docs", ConnectorAccess.Look))).Error);
        h.App.Tools.Clear();
        Assert.Contains("no tools", (await DoneAsync(h, new ConnectRequest("docs", ConnectorAccess.Look))).Error, StringComparison.Ordinal);
        Assert.Empty(await h.Store.ListAsync(_ct));
    }

    [Fact]
    public async Task AnOpenAppThatAsksForASignInSaysThatWaymarkHasNone()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        h.App.FailOpen.Enqueue(new ConnectorSignedOutException("The app does not accept the sign-in any more."));

        Assert.Contains("open apps only", (await DoneAsync(h, ByAddress("shop"))).Error, StringComparison.Ordinal);
        Assert.Empty(await h.Store.ListAsync(_ct));
    }

    [Fact]
    public async Task AnAppThatCannotChangeAnythingIsConnectedToLook()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        await DoneAsync(h, new ConnectRequest("docs", ConnectorAccess.Change));

        Assert.Equal(ConnectorAccess.Look, Assert.Single(await h.Admin.ListAsync(_ct)).Main!.Agent.Access);
    }

    [Fact]
    public async Task SigningInAgainKeepsTheOwnersChoicesAndTheStoredToken()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        await h.Store.SetToolAsync(agent.Id, "add_comment", true, false, _ct);
        await h.Store.SetStateAsync(connector.Id, ConnectorState.SignedOut, "why", DateTimeOffset.UtcNow, _ct);

        // The page does not ask for the access again; whatever it sends, the agent's own stays.
        var attempt = await DoneAsync(h, new ConnectRequest("tickets", ConnectorAccess.Look));

        Assert.Equal(ConnectorAttemptStatus.Connected, attempt.Status);
        var row = (await h.Admin.GetAsync(connector.Id, _ct))!;
        Assert.Equal((ConnectorState.Connected, agent.Id, ConnectorAccess.Change), (row.Connector.State, row.Main!.Agent.Id, row.Main.Agent.Access));
        Assert.False(row.Main.Tools.Single(tool => tool.RemoteName == "add_comment").AsksFirst);
        Assert.Equal("typed-value", await h.Store.ReadSecretAsync(connector.Id, ConnectorSecrets.Token, _ct));
    }

    [Fact]
    public async Task AnAppIsAddedByItsAddressUnderTheOwnersName()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        var attempt = await DoneAsync(h, ByAddress("shop-orders"));

        Assert.Equal(ConnectorAttemptStatus.Connected, attempt.Status);
        var row = Assert.Single(await h.Admin.ListAsync(_ct));
        Assert.Equal(("shop-orders", ConnectorSource.Address), (row.Main!.Agent.Name, row.Connector.Source));
        Assert.True(await h.Admin.DisconnectAsync(row.Connector.Id, _ct));
        Assert.Empty(await h.Admin.ListAsync(_ct));
        Assert.False(await h.Admin.DisconnectAsync(row.Connector.Id, _ct));
    }

    [Theory]
    [InlineData("Bad Name", "https://mcp.example.com", "x")]
    [InlineData("wm-mine", "https://mcp.example.com", "x")]
    [InlineData("tickets", "https://mcp.example.com", "x")]
    [InlineData("shop", "http://mcp.example.com", "x")]
    [InlineData("shop", "https://10.0.0.1", "x")]
    [InlineData("shop", "https://mcp.example.com", " ")]
    public async Task AWrongEntryIsSaidBeforeAnythingStarts(string name, string address, string does)
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        var started = await h.Admin.StartAsync(new ConnectRequest(name, ConnectorAccess.Look, Address: new NewAddress(address, does, ConnectorSignIn.None)), _ct);

        Assert.Single(started.Errors);
        Assert.Null(started.Attempt);
        Assert.Empty(h.App.Opened);
    }

    [Fact]
    public async Task AnAppOnThisComputerIsAddedWhenTheOwnerSaysSo()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        var attempt = await DoneAsync(h, Local("http://localhost:8931/mcp", true));

        Assert.Null(attempt.Error);
        var row = Assert.Single(await h.Admin.ListAsync(_ct));
        Assert.True(row.Connector.IsLocal);
        Assert.True(Assert.Single(h.App.Opened).Local);
        Assert.Contains("a program on this computer", row.Main!.Agent.Settings.Instructions, StringComparison.Ordinal);

        // Later calls go the same way.
        Assert.Null(await h.Admin.RefreshAsync(row.Connector.Id, _ct));
        Assert.All(h.App.Opened, target => Assert.True(target.Local));
    }

    [Theory]
    [InlineData("http://localhost:8931/mcp", false)]
    [InlineData("https://mcp.example.com/mcp", true)]
    [InlineData("http://192.168.1.4:8931/mcp", true)]
    [InlineData("http://localhost:5080/mcp", true)]
    [InlineData("http://localhost:5081/mcp", true)]
    public async Task AnAddressInTheWrongPlaceOrWaymarksOwnIsRefused(string address, bool local)
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        Assert.Single((await h.Admin.StartAsync(Local(address, local), _ct)).Errors);
        Assert.Empty(h.App.Opened);
    }

    [Fact]
    public async Task AnInternetAppIsNeverOpenedAsOneOnThisComputer()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        await DoneAsync(h, ByAddress("shop"));
        await DoneAsync(h, new ConnectRequest("docs", ConnectorAccess.Look));

        Assert.All(h.App.Opened, target => Assert.False(target.Local));
    }

    private static ConnectRequest Local(string address, bool local) => new("browser-tools", ConnectorAccess.Look, Address: new NewAddress(address, "Opens pages.", ConnectorSignIn.None, local));

    [Fact]
    public async Task AllowingChangesSwitchesThemOnEachAskingFirst()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct, ConnectorAccess.Look);

        Assert.True(await h.Admin.SetAccessAsync(agent.Id, ConnectorAccess.Change, _ct));

        var comment = (await h.Store.ListToolsAsync(agent.Id, _ct)).Single(tool => tool.RemoteName == "add_comment");
        Assert.True(comment.IsUsable(ConnectorAccess.Change) && comment.WaitsForOwner);
        Assert.False(await h.Admin.SetAccessAsync(999, ConnectorAccess.Change, _ct));
        Assert.False(await h.Admin.SetToolAsync(999, "x", true, true, _ct));
        Assert.NotNull(await h.Admin.RefreshAsync(999, _ct));
        Assert.Null(await h.Admin.RefreshAsync(connector.Id, _ct));
    }

    [Fact]
    public async Task DisconnectingAShippedOneTakesItOffTheListAndClosesItsSession()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        await h.Hub.CallAsync(agent.Id, "con_tickets_find_tickets", null, _ct);

        Assert.True(await h.Admin.DisconnectAsync(connector.Id, _ct));

        Assert.Empty(await h.Admin.ListAsync(_ct));
        Assert.Null(await h.Admin.GetAsync(connector.Id, _ct));
        Assert.Equal(1, h.App.Closed);
        Assert.Contains(h.Agents.Audit.Entries, entry => entry.Action == "connector.disconnected");
    }

    private static ConnectRequest ByAddress(string name) => new(name, ConnectorAccess.Look, Address: new NewAddress("https://mcp.example.com/mcp", "Finds orders.", ConnectorSignIn.None));

    private async Task<ConnectorAttempt> DoneAsync(ConnectorHarness h, ConnectRequest request)
    {
        var started = await h.Admin.StartAsync(request, _ct);
        Assert.Empty(started.Errors);
        await ConnectorHarness.UntilAsync(() => started.Attempt!.IsOver, _ct);
        return started.Attempt!;
    }
}
