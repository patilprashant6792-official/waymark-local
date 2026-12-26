using Waymark.Core.Agents;
using Waymark.Core.Connectors;

namespace Waymark.Tests.Connectors;

public sealed class ConnectorStoreTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AConnectionIsStoredWithItsToolsItsSignInAndItsAgent()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);

        var (connector, agent) = await h.ConnectedAsync(_ct);

        Assert.Equal(connector, await h.Store.GetAsync(connector.Id, _ct));
        Assert.Equal(connector, await h.Store.GetBySlugAsync("TICKETS", _ct));
        Assert.Equal((ConnectorState.Connected, "wm-tickets"), (connector.State, connector.AgentName));
        Assert.Equal(["add_comment", "find_tickets"], (await h.Store.ListToolsAsync(agent.Id, _ct)).Select(tool => tool.RemoteName));
        Assert.Equal(("wm-tickets", true, true, ConnectorAccess.Change), (agent.Name, agent.IsConnectorMain, agent.Settings.Enabled, agent.Access));
    }

    [Fact]
    public async Task TheSignInIsNeverStoredAsTyped()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);

        var stored = await h.Agents.Db.ScalarTextAsync("SELECT value FROM connector_secrets", _ct);

        Assert.DoesNotContain("typed-value", stored, StringComparison.Ordinal);
        Assert.Equal("typed-value", await h.Store.ReadSecretAsync(connector.Id, ConnectorSecrets.Token, _ct));
        Assert.Null(await h.Store.ReadSecretAsync(connector.Id, ConnectorSecrets.Tokens, _ct));
        await h.Agents.Db.ExecuteAsync("UPDATE connector_secrets SET value = 'from another computer'", _ct);
        Assert.Null(await h.Store.ReadSecretAsync(connector.Id, ConnectorSecrets.Token, _ct));
    }

    [Fact]
    public async Task ANameThatAnotherAgentHasIsRefusedAndNothingIsStored()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        await h.Agents.AgentAsync(_ct, AgentSamplesNamed("wm-tickets"));

        Assert.Null(await h.Store.ConnectAsync(ConnectorSamples.Connection(), "test", DateTimeOffset.UtcNow, _ct));
        Assert.Equal(0, await h.Agents.Db.CountAsync("connectors", _ct));
        Assert.Equal(0, await h.Agents.Db.CountAsync("connector_secrets", _ct));
    }

    [Fact]
    public async Task ConnectingAgainKeepsTheAgentWithTheOwnersModelAndLimits()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (first, agent) = await h.ConnectedAsync(_ct);
        await h.Agents.Agents.UpdateAsync(agent.Id, agent.Settings with { Model = "mine", Limits = agent.Settings.Limits with { DailyTokenBudget = 42_000 } }, "owner", DateTimeOffset.UtcNow, _ct);
        Assert.True(await h.Store.DisconnectAsync(first.Id, false, "owner", DateTimeOffset.UtcNow, _ct));

        var (second, again) = await h.ConnectedAsync(_ct);

        Assert.Equal((first.Id, agent.Id), (second.Id, again.Id));
        Assert.Equal(("mine", 42_000L, true), (again.Settings.Model, again.Settings.Limits.DailyTokenBudget, again.Settings.Enabled));
    }

    [Fact]
    public async Task DisconnectingAShippedOneDeletesTheSignInAndKeepsItsAgentOff()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);

        Assert.True(await h.Store.DisconnectAsync(connector.Id, false, "owner", DateTimeOffset.UtcNow, _ct));
        Assert.False(await h.Store.DisconnectAsync(connector.Id, false, "owner", DateTimeOffset.UtcNow, _ct));

        Assert.Equal(ConnectorState.Disconnected, (await h.Store.GetAsync(connector.Id, _ct))!.State);
        Assert.Equal(0, await h.Agents.Db.CountAsync("connector_secrets", _ct));
        Assert.Equal(0, await h.Agents.Db.CountAsync("connector_tools", _ct));
        Assert.False((await h.Agents.Agents.GetAsync(agent.Id, _ct))!.Settings.Enabled);

        // A token that was renewed while the owner disconnected must not come back.
        await h.Store.WriteSecretAsync(connector.Id, ConnectorSecrets.Tokens, "late", DateTimeOffset.UtcNow, _ct);
        Assert.Equal(0, await h.Agents.Db.CountAsync("connector_secrets", _ct));
        Assert.False(await h.Store.SaveToolsAsync(connector.Id, new Dictionary<long, IReadOnlyList<ConnectorTool>>(), DateTimeOffset.UtcNow, _ct));
        Assert.Equal(0, await h.Agents.Db.CountAsync("connector_agent_tools", _ct));
    }

    [Fact]
    public async Task RemovingOneAddedByAddressTakesItsAgentToo()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct, slug: "shop-orders", source: ConnectorSource.Address);

        Assert.True(await h.Store.DisconnectAsync(connector.Id, true, "owner", DateTimeOffset.UtcNow, _ct));

        Assert.Null(await h.Store.GetAsync(connector.Id, _ct));
        Assert.Null(await h.Agents.Agents.GetAsync(agent.Id, _ct));
    }

    [Fact]
    public async Task TheOwnersChoiceEndsAToolsReview()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        var tools = await h.Store.ListToolsAsync(agent.Id, _ct);
        await h.Store.SaveToolsAsync(
            connector.Id, new Dictionary<long, IReadOnlyList<ConnectorTool>> { [agent.Id] = [.. tools.Select(tool => tool with { Review = ConnectorToolReview.Changed })] }, DateTimeOffset.UtcNow, _ct);

        Assert.True(await h.Store.SetToolAsync(agent.Id, "add_comment", true, false, _ct));
        Assert.False(await h.Store.SetToolAsync(agent.Id, "no_such", true, false, _ct));

        var after = await h.Store.ListToolsAsync(agent.Id, _ct);
        Assert.Equal((ConnectorToolReview.None, true, false), after.Where(tool => tool.RemoteName == "add_comment").Select(tool => (tool.Review, tool.Enabled, tool.AsksFirst)).Single());
        Assert.Equal(ConnectorToolReview.Changed, after.Single(tool => tool.RemoteName == "find_tickets").Review);
    }

    [Fact]
    public async Task AStateIsRecordedOnce()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);

        Assert.True(await h.Store.SetStateAsync(connector.Id, ConnectorState.SignedOut, "why", DateTimeOffset.UtcNow, _ct));
        Assert.False(await h.Store.SetStateAsync(connector.Id, ConnectorState.SignedOut, "why", DateTimeOffset.UtcNow, _ct));
        Assert.Equal("why", (await h.Store.GetAsync(connector.Id, _ct))!.StateDetail);
    }

    [Fact]
    public async Task TwoAppsMayHaveToolsWithTheSameName()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var shop = ConnectorSamples.Connection(slug: "shop", source: ConnectorSource.Address);
        var shopX = ConnectorSamples.Connection(slug: "shop-x", source: ConnectorSource.Address);
        static IReadOnlyList<ConnectorTool> Only(string slug, string tool) => ConnectorRules.Merge(0, slug, ConnectorAccess.Change, [ConnectorSamples.Find with { Name = tool }], null, null);

        Assert.NotNull(await h.Store.ConnectAsync(shop with { Tools = Only("shop", "x_y") }, "test", DateTimeOffset.UtcNow, _ct));
        Assert.NotNull(await h.Store.ConnectAsync(shopX with { Tools = Only("shop-x", "y") }, "test", DateTimeOffset.UtcNow, _ct));
    }

    [Fact]
    public async Task TheMigrationRunsOnAnOlderDatabaseAndKeepsItsAgents()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var agent = await h.Agents.AgentAsync(_ct);
        await h.Agents.Db.UndoConnectorsMigrationAsync(_ct);

        await h.Agents.Db.CreateMigrator().MigrateAsync(_ct);

        var kept = await h.Agents.Agents.GetAsync(agent.Id, _ct);
        Assert.Equal((agent.Name, (long?)null, false), (kept!.Name, kept.ConnectorId, kept.IsConnector));
        Assert.Empty(await h.Store.ListAsync(_ct));
    }

    [Fact]
    public async Task TheMigrationToSeveralAgentsKeepsTheAccessAndEveryChoice()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        var plain = await h.Agents.AgentAsync(_ct);
        await h.Store.SetToolAsync(agent.Id, "add_comment", true, false, _ct);
        await h.Store.SetToolAsync(agent.Id, "find_tickets", false, true, _ct);
        var before = await h.Store.ListToolsAsync(agent.Id, _ct);
        await h.Agents.Db.UndoConnectorAgentsMigrationAsync(_ct);

        await h.Agents.Db.CreateMigrator().MigrateAsync(_ct);

        var after = (await h.Agents.Agents.GetAsync(agent.Id, _ct))!;
        Assert.Equal((connector.Id, ConnectorAccess.Change, true), (after.ConnectorId!.Value, after.Access, after.IsConnectorMain));
        Assert.Equal(before, await h.Store.ListToolsAsync(agent.Id, _ct));
        Assert.Equal("typed-value", await h.Store.ReadSecretAsync(connector.Id, ConnectorSecrets.Token, _ct));
        Assert.False((await h.Agents.Agents.GetAsync(plain.Id, _ct))!.IsConnectorMain);
    }

    [Fact]
    public async Task TheMigrationForTheWindowLeavesEveryAppOutOfSight()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, _) = await h.ConnectedAsync(_ct);
        await h.Agents.Db.UndoConnectorWindowMigrationAsync(_ct);

        await h.Agents.Db.CreateMigrator().MigrateAsync(_ct);

        Assert.Equal(connector, await h.Store.GetAsync(connector.Id, _ct));
        Assert.False(connector.ShowWindow);
        Assert.True(await h.Store.SetWindowAsync(connector.Id, true, DateTimeOffset.UtcNow, _ct));
        Assert.True((await h.Store.GetAsync(connector.Id, _ct))!.ShowWindow);
    }
    private static AgentSettings AgentSamplesNamed(string name) => Waymark.Tests.Agents.AgentSamples.Settings(name: name);
}
