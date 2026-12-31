using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Connectors;

/// <summary>Apps can be connected before a model provider key is saved: everyone is told why nothing starts, nothing is lost, and saving the key is enough.</summary>
public sealed class ConnectorNoKeyTests
{
    private static readonly AgentToolCaller Client = new("claude", null);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithoutAKeyEveryPageHasTheReasonAndTheWayOut()
    {
        await using var h = await WithoutKeyAsync();
        var (connector, _) = await h.ConnectedAsync(_ct);
        var added = await h.AddedAsync(connector.Id, _ct);

        var row = (await h.Admin.GetAsync(connector.Id, _ct))!;

        Assert.Equal(2, row.Agents.Count);
        Assert.All(row.Agents, agent => Assert.Equal(("No provider key", AgentHoldFix.AddKey), (agent.Hold, agent.Fix)));
        var why = row.Agents.Single(agent => agent.Agent.Id == added.Id).Why;
        Assert.EndsWith("key: add one on the Setup page.", why, StringComparison.Ordinal);
        Assert.Equal($"tickets-triage is added, but it cannot work yet. {why}", ConnectorsView.AddedText(added.Name, why));
        Assert.Equal(why, ConnectorsView.StateDetail(row));
        Assert.EndsWith(": No provider key", ConnectorsView.State(row).Text, StringComparison.Ordinal);
        var overview = (await h.Agents.Admin().OverviewAsync(_ct)).Single(agent => agent.Agent.Id == added.Id);
        Assert.Equal((AgentHoldFix.AddKey, "No provider key"), (overview.Fix, AgentsView.StateOf(overview).Text));
    }

    [Fact]
    public async Task WorkWaitsUntilTheKeyIsSavedAndThenStarts()
    {
        await using var h = await WithoutKeyAsync();
        var (_, agent) = await h.ConnectedAsync(_ct);
        var worker = Worker(h);

        // Asked to wait 45 seconds: it answers at once, since waiting cannot help.
        var told = await h.Agents.Delegation().RunAsync(Client, agent.Name, "Find it.", null, null, 45, _ct).WaitAsync(TimeSpan.FromSeconds(20), _ct);

        Assert.Contains("key: add one on the Setup page.", told, StringComparison.Ordinal);
        Assert.Equal([agent.Id], await worker.ExcludedAgentsAsync(_ct));
        Assert.Equal(AgentTaskStatus.Queued, Assert.Single(await h.Agents.Tasks.ListAsync(new AgentTaskQuery(agent.Id), _ct)).Status);

        await h.Agents.Admin().SaveKeyAsync("fake", "key-for-the-test", _ct);

        Assert.Empty(await worker.ExcludedAgentsAsync(_ct));
        Assert.Null(await h.Readiness.HoldAsync(agent, 0, _ct));
        Assert.NotNull(await h.Agents.Tasks.ClaimNextAsync(await worker.ExcludedAgentsAsync(_ct), DateTimeOffset.UtcNow, _ct));
    }

    [Fact]
    public async Task ClaudeIsToldBeforeItAsks()
    {
        await using var h = await WithoutKeyAsync();
        var telling = new ConnectorTelling(h.Store, h.Agents.Agents, NullLogger<ConnectorTelling>.Instance, readiness: h.Readiness);
        Assert.Equal(string.Empty, await telling.OverviewAsync(_ct));
        var (connector, agent) = await h.ConnectedAsync(_ct);
        Assert.Contains("They cannot work yet", await telling.OverviewAsync(_ct), StringComparison.Ordinal);

        // An agent that is off, or an app that is signed out, has a reason of its own in its line.
        await h.Agents.Agents.SetEnabledAsync(agent.Id, false, "test", DateTimeOffset.UtcNow, _ct);
        Assert.DoesNotContain("They cannot work yet", await telling.OverviewAsync(_ct), StringComparison.Ordinal);
        await h.Agents.Agents.SetEnabledAsync(agent.Id, true, "test", DateTimeOffset.UtcNow, _ct);
        await h.Store.SetStateAsync(connector.Id, ConnectorState.SignedOut, null, DateTimeOffset.UtcNow, _ct);
        Assert.DoesNotContain("They cannot work yet", await telling.OverviewAsync(_ct), StringComparison.Ordinal);
        await h.Store.SetStateAsync(connector.Id, ConnectorState.Connected, null, DateTimeOffset.UtcNow, _ct);

        await h.Agents.Admin().SaveKeyAsync("fake", "key-for-the-test", _ct);
        Assert.DoesNotContain("They cannot work yet", await telling.OverviewAsync(_ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentWhoseAppWasDisconnectedSaysToConnectItNotToSwitchItOn()
    {
        await using var h = await WithoutKeyAsync();
        var (connector, before) = await h.ConnectedAsync(_ct);
        await h.Admin.DisconnectAsync(connector.Id, _ct);
        var agent = (await h.Agents.Agents.GetAsync(before.Id, _ct))!;
        Assert.False(agent.Settings.Enabled);

        var hold = (await h.Readiness.HoldAsync(agent, 0, _ct))!;
        var on = (await h.Readiness.HoldAsync(agent with { Settings = agent.Settings with { Enabled = true } }, 0, _ct))!;

        Assert.Equal((AgentHoldFix.ConnectApp, "Tickets is not connected. Connect it on the Connectors page."), (hold.Fix, hold.Owner));
        Assert.Equal(hold, on);
    }

    [Fact]
    public async Task AnAgentTheOwnerSwitchedOffSaysOnlyThat()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct);
        var off = agent with { Settings = agent.Settings with { Enabled = false } };
        Assert.Equal(AgentHoldFix.None, (await h.Readiness.HoldAsync(off, 0, _ct))!.Fix);

        await h.Store.SetStateAsync(connector.Id, ConnectorState.SignedOut, null, DateTimeOffset.UtcNow, _ct);
        Assert.StartsWith("Switched off", (await h.Readiness.HoldAsync(off, 0, _ct))!.Owner, StringComparison.Ordinal);
        Assert.Equal(AgentHoldFix.SignIn, (await h.Readiness.HoldAsync(agent, 0, _ct))!.Fix);
    }

    private async Task<ConnectorHarness> WithoutKeyAsync()
    {
        var h = await ConnectorHarness.CreateAsync(_ct);
        await h.Agents.Keys.ClearAsync("fake", "test", _ct);
        return h;
    }

    private static AgentWorker Worker(ConnectorHarness h) => new(
        h.Agents.Agents, h.Agents.Tasks, h.Agents.Jobs, h.Agents.Queue, h.Agents.Providers, h.Agents.Keys, h.Agents.Health, h.Executor(), h.Agents.Runs, h.Agents.Signal,
            h.Agents.Config, h.Agents.Events, TimeProvider.System, h.Agents.Options, h.Agents.Workspaces, h.Agents.Wall, NullLogger<AgentWorker>.Instance, h.Readiness);
}
