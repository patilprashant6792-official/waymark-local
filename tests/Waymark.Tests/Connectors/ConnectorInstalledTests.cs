using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Connectors.Abstractions;
using Waymark.Core.Connectors;
using Waymark.Host.Connectors;
using Waymark.Host.Edge;
using Waymark.Host.Ui;

namespace Waymark.Tests.Connectors;

/// <summary>An app Waymark installs, from the owner's click to its agent, an update and its end.</summary>
public sealed class ConnectorInstalledTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static ConnectorCatalog Catalog(string version = "1.2.3", bool perAgent = false) => new([ConnectorSamples.Installed(version: version, perAgent: perAgent), ConnectorSamples.Manifest("docs", "none", null)], []);

    [Fact]
    public async Task OneClickInstallsStartsAndConnects()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog());
        var address = h.Catalog.Find("browser")!.Address;

        var attempt = await DoneAsync(h);

        Assert.Equal((ConnectorAttemptStatus.Connected, null), (attempt.Status, attempt.Error));
        Assert.Equal([address], h.Programs.Installed);
        Assert.NotNull(Assert.Single(h.App.Opened).Program);
        Assert.False(h.App.Opened[0].Local);
        var row = Assert.Single(await h.Admin.ListAsync(_ct));
        Assert.Equal((address, true, true), (row.Connector.Address, row.Connector.IsProgram, row.Connector.IsLocal));
        Assert.Equal(("wm-browser", ConnectorAccess.Look), (row.Main!.Agent.Name, row.Main.Agent.Access));
        Assert.Contains("a program on this computer", row.Main.Agent.Settings.Instructions, StringComparison.Ordinal);
        Assert.Null(h.Admin.UpdateOf(row.Connector));
        await ConnectorHarness.UntilAsync(() => h.Programs.Kept.Contains(("browser", address)), _ct);

        // Its agent's call starts the program again and reaches it.
        Assert.False((await h.Hub.CallAsync(row.Main.Agent.Id, "con_browser_find_tickets", null, _ct)).IsError);
        Assert.All(h.App.Opened, target => Assert.NotNull(target.Program));
    }

    [Fact]
    public async Task AFailedInstallLeavesNothingBehind()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog());
        h.Programs.FailInstall.Enqueue(new ConnectorUnavailableException("No Node.js."));

        var attempt = await DoneAsync(h);

        Assert.Equal((ConnectorAttemptStatus.Failed, "No Node.js."), (attempt.Status, attempt.Error));
        Assert.Empty(h.App.Opened);
        Assert.Empty(await h.Admin.ListAsync(_ct));
        await ConnectorHarness.UntilAsync(() => h.Programs.Kept.Contains(("browser", null)), _ct);
    }

    [Fact]
    public async Task CancellingWhileItInstallsEndsIt()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog());
        h.Programs.During = ct => Task.Delay(Timeout.Infinite, ct);
        var attempt = (await h.Admin.StartAsync(new ConnectRequest("browser", ConnectorAccess.Look), _ct)).Attempt!;
        await ConnectorHarness.UntilAsync(() => h.Programs.Installed.Count == 1, _ct);
        Assert.Contains("Installing @acme/browser 1.2.3", attempt.Step, StringComparison.Ordinal);

        h.Admin.Cancel(attempt.Id);
        await ConnectorHarness.UntilAsync(() => attempt.IsOver, _ct);

        Assert.Equal("You cancelled it.", attempt.Error);
        Assert.Empty(await h.Admin.ListAsync(_ct));
    }

    [Fact]
    public async Task ASecondTryWaitsUntilTheFirstHasTidiedUp()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog());
        var release = new TaskCompletionSource();
        h.Programs.During = _ => release.Task;
        h.Programs.FailInstall.Enqueue(new ConnectorUnavailableException("First."));
        var first = (await h.Admin.StartAsync(new ConnectRequest("browser", ConnectorAccess.Look), _ct)).Attempt!;
        await ConnectorHarness.UntilAsync(() => h.Programs.Installed.Count == 1, _ct);
        var second = (await h.Admin.StartAsync(new ConnectRequest("browser", ConnectorAccess.Look), _ct)).Attempt!;
        await Task.Delay(100, _ct);
        Assert.Single(h.Programs.Installed);

        release.SetResult();
        await ConnectorHarness.UntilAsync(() => first.IsOver && second.IsOver, _ct);

        Assert.Equal((ConnectorAttemptStatus.Failed, ConnectorAttemptStatus.Connected), (first.Status, second.Status));
        await ConnectorHarness.UntilAsync(() => h.Programs.Kept.Count == 2, _ct);
        Assert.Null(h.Programs.Kept[0].Address);
        Assert.NotNull(h.Programs.Kept[1].Address);
    }

    [Fact]
    public async Task AnUpdateIsOfferedKeepsTheChoicesAndAFailedOneKeepsTheOldVersion()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog("2.0.0"));
        var older = ConnectorSamples.Installed();
        var connection = ConnectorSamples.Connection(ConnectorAccess.Change, "browser") with { Address = older.Address, SignIn = ConnectorSignIn.None, Secrets = new Dictionary<string, string>() };
        var connector = (await h.Store.ConnectAsync(connection, "test", DateTimeOffset.UtcNow, _ct))!;
        var agent = (await h.Admin.GetAsync(connector.Id, _ct))!.Main!.Agent;
        await h.Store.SetToolAsync(agent.Id, "add_comment", true, false, _ct);
        Assert.Equal("@acme/browser 2.0.0", h.Admin.UpdateOf(connector));

        h.Programs.FailInstall.Enqueue(new ConnectorUnavailableException("Offline."));
        Assert.Equal(ConnectorAttemptStatus.Failed, (await DoneAsync(h)).Status);
        await ConnectorHarness.UntilAsync(() => h.Programs.Kept.Contains(("browser", older.Address)), _ct);
        Assert.Equal(older.Address, (await h.Admin.GetAsync(connector.Id, _ct))!.Connector.Address);

        Assert.Equal(ConnectorAttemptStatus.Connected, (await DoneAsync(h)).Status);
        var row = (await h.Admin.GetAsync(connector.Id, _ct))!;
        Assert.Null(h.Admin.UpdateOf(row.Connector));
        Assert.Equal(ConnectorAccess.Change, row.Main!.Agent.Access);
        Assert.False(row.Main.Tools.Single(tool => tool.RemoteName == "add_comment").AsksFirst);
    }

    [Fact]
    public async Task DisconnectingDeletesTheProgram()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog());
        await DoneAsync(h);
        await ConnectorHarness.UntilAsync(() => h.Programs.Kept.Count == 1, _ct);
        var connector = Assert.Single(await h.Admin.ListAsync(_ct)).Connector;

        Assert.True(await h.Admin.DisconnectAsync(connector.Id, _ct));

        Assert.Equal(("browser", null), h.Programs.Kept[^1]);
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task AgentsShareAProgramUnlessItHoldsOneThingAtATime(bool perAgent, int sessions)
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog(perAgent: perAgent));
        await DoneAsync(h);
        var row = Assert.Single(await h.Admin.ListAsync(_ct));
        var other = await h.AddedAsync(row.Connector.Id, _ct, "browser-two");
        var before = h.App.Opened.Count;

        await h.Hub.CallAsync(row.Main!.Agent.Id, "con_browser_find_tickets", null, _ct);
        await h.Hub.CallAsync(other.Id, "con_browser_find_tickets", null, _ct);
        await h.Hub.CallAsync(row.Main.Agent.Id, "con_browser_find_tickets", null, _ct);

        Assert.Equal(sessions, h.App.Opened.Count - before);
    }

    [Fact]
    public async Task TheWindowIsShownFromTheNextCallOnUntilTheAppIsDisconnected()
    {
        var hidden = ConnectorSamples.Installed();
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: new([hidden with { Local = hidden.Local! with { Args = ["--headless"] } }], []));
        await DoneAsync(h);
        var row = Assert.Single(await h.Admin.ListAsync(_ct));
        Assert.True(h.Admin.HasWindow(row.Connector));
        await h.Hub.CallAsync(row.Main!.Agent.Id, "con_browser_find_tickets", null, _ct);
        var closed = h.App.Closed;

        Assert.True(await h.Admin.SetWindowAsync(row.Connector.Id, true, _ct));
        Assert.Equal(closed + 1, h.App.Closed);
        await h.Hub.CallAsync(row.Main.Agent.Id, "con_browser_find_tickets", null, _ct);
        Assert.True((await h.Admin.GetAsync(row.Connector.Id, _ct))!.Connector.ShowWindow);
        Assert.True(await h.Admin.SetWindowAsync(row.Connector.Id, false, _ct));
        await h.Hub.CallAsync(row.Main.Agent.Id, "con_browser_find_tickets", null, _ct);
        Assert.Equal([false, false, true, false], h.Programs.Windows);

        // Installing again keeps the choice, disconnecting forgets it.
        await h.Admin.SetWindowAsync(row.Connector.Id, true, _ct);
        await DoneAsync(h);
        Assert.True((await h.Admin.GetAsync(row.Connector.Id, _ct))!.Connector.ShowWindow);
        await h.Admin.DisconnectAsync(row.Connector.Id, _ct);
        Assert.False((await h.Store.GetAsync(row.Connector.Id, _ct))!.ShowWindow);
        Assert.False(await h.Admin.SetWindowAsync(row.Connector.Id, true, _ct));
    }

    [Fact]
    public async Task AnAppWithoutAWindowHasNoSwitch()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog());
        await DoneAsync(h);
        var connector = Assert.Single(await h.Admin.ListAsync(_ct)).Connector;
        var (site, _) = await h.ConnectedAsync(_ct);

        Assert.False(h.Admin.HasWindow(connector));
        Assert.False(await h.Admin.SetWindowAsync(connector.Id, true, _ct));
        Assert.False(await h.Admin.SetWindowAsync(site.Id, true, _ct));
        Assert.False(await h.Admin.SetWindowAsync(999, true, _ct));
        Assert.False((await h.Store.GetAsync(connector.Id, _ct))!.ShowWindow);
    }

    [Theory]
    [InlineData("http://localhost:5080/approvals", true)]
    [InlineData("http://127.0.0.1:5081", true)]
    [InlineData("http://localhost:50801/", false)]
    [InlineData("https://no-such-site.example/", false)]
    public async Task AnAgentIsToldWhyWaymarksOwnPagesDoNotOpen(string url, bool own)
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog());
        await DoneAsync(h);
        var agent = Assert.Single(await h.Admin.ListAsync(_ct)).Main!.Agent;
        h.App.Says = "net::ERR_NAME_NOT_RESOLVED";

        var answer = await h.Hub.CallAsync(agent.Id, "con_browser_find_tickets", new Dictionary<string, JsonElement> { ["url"] = JsonSerializer.SerializeToElement(url) }, _ct);

        Assert.StartsWith("net::ERR_NAME_NOT_RESOLVED", answer.Text, StringComparison.Ordinal);
        Assert.Equal(own, answer.Text.Contains("is Waymark itself", StringComparison.Ordinal));
    }
    [Fact]
    public async Task ClaudeIsToldWhatTheOwnerCouldAdd()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct, catalog: Catalog());
        var telling = new ConnectorTelling(h.Store, h.Agents.Agents, NullLogger<ConnectorTelling>.Instance, h.Catalog, new EdgeOptions(5080, 5081));

        var before = await telling.OverviewAsync(_ct);
        Assert.Contains("http://localhost:5080/connectors/connect/<id>", before, StringComparison.Ordinal);
        Assert.Contains("  - browser: Opens pages.", before, StringComparison.Ordinal);
        Assert.Contains("to read and search: docs (Find tickets)", before, StringComparison.Ordinal);
        Assert.DoesNotContain("Connected apps.", before, StringComparison.Ordinal);

        await DoneAsync(h);
        var after = await telling.OverviewAsync(_ct);
        Assert.Contains("wm-browser: Browser.", after, StringComparison.Ordinal);
        Assert.DoesNotContain("  - browser:", after, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePagesSayWhatIsInstalledAndDeleted()
    {
        var app = ConnectorSamples.Installed().Local! with { Needs = "Google Chrome" };
        var connector = ConnectorRulesTests.Connector() with { SignIn = ConnectorSignIn.None, Address = ConnectorSamples.Installed().Address };

        Assert.StartsWith("Needs Google Chrome. Runs on Node.js 20.0.0 or newer: ", ConnectorsView.NeedsText(app), StringComparison.Ordinal);
        Assert.StartsWith("Runs on Node.js", ConnectorsView.NeedsText(app with { Needs = null }), StringComparison.Ordinal);
        Assert.Equal("Acme · 5 MB", ConnectorsView.InstallText(app));
        Assert.Contains("installed program", ConnectorsView.DisconnectNote(connector), StringComparison.Ordinal);
        Assert.Contains("installed program", ConnectorsView.DisconnectQuestion(connector, ["a"]), StringComparison.Ordinal);
    }

    private async Task<ConnectorAttempt> DoneAsync(ConnectorHarness h)
    {
        var started = await h.Admin.StartAsync(new ConnectRequest("browser", ConnectorAccess.Look), _ct);
        Assert.Empty(started.Errors);
        await ConnectorHarness.UntilAsync(() => started.Attempt!.IsOver, _ct);
        return started.Attempt!;
    }
}
