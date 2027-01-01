using Waymark.Core.Connectors;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Connectors;

/// <summary>What the owner chooses for one agent of an app: a draft until it is saved, and then one write.</summary>
public sealed class ConnectorPermissionsTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static ConnectorTool Tool(string name, ConnectorToolKind kind, bool on = true, bool asks = true, ConnectorToolReview review = ConnectorToolReview.None) =>
        new(1, name, "con_x_" + name, name + " label", "Does " + name + ".", "{}", "f", kind, on, asks, review);

    private static ConnectorAgentRow Row(ConnectorAccess access, params ConnectorTool[] tools) => new(AgentSamples.Definition() with { ConnectorId = 1, Access = access }, null, tools, 0, null);

    private static ConnectorTool Find(bool on = true) => Tool("find", ConnectorToolKind.Look, on, false);

    [Fact]
    public void AnUntouchedDraftChangesNothing()
    {
        var saved = Row(ConnectorAccess.Change, Find(), Tool("add", ConnectorToolKind.Change));
        var draft = new ConnectorPermissions(ConnectorAccess.Change);

        Assert.False(draft.Changes(saved));
        Assert.Empty(draft.Decided(saved));
        Assert.Equal(saved.Tools, draft.Applied(saved).Tools);
    }

    [Fact]
    public void ChoosingAndChoosingBackIsNoChange()
    {
        var saved = Row(ConnectorAccess.Change, Tool("add", ConnectorToolKind.Change));
        var draft = new ConnectorPermissions(ConnectorAccess.Change);

        draft.Choose(saved.Tools, ConnectorToolChoice.On);
        Assert.Equal(new ConnectorChoice("add", true, false), Assert.Single(draft.Decided(saved)));

        draft.Choose(saved.Tools, ConnectorToolChoice.Asks);
        Assert.False(draft.Changes(saved));
    }

    [Fact]
    public void AToolSwitchedOffRemembersWhetherItAsked()
    {
        var saved = Row(ConnectorAccess.Change, Tool("add", ConnectorToolKind.Change, asks: false));
        var draft = new ConnectorPermissions(ConnectorAccess.Change);

        draft.Choose(saved.Tools, ConnectorToolChoice.Off);

        Assert.Equal(new ConnectorChoice("add", false, false), Assert.Single(draft.Decided(saved)));
    }

    [Fact]
    public void DecidingOnAToolThatWaitsCountsAlsoWhenItStaysOff()
    {
        var saved = Row(ConnectorAccess.Look, Tool("new", ConnectorToolKind.Look, review: ConnectorToolReview.New));
        var draft = new ConnectorPermissions(ConnectorAccess.Look);

        draft.Choose(saved.Tools, ConnectorToolChoice.Off);

        Assert.Single(draft.Decided(saved));
        Assert.Equal(0, draft.Applied(saved).ToReview);
    }

    [Fact]
    public void OpenedUpForTheFirstTimeEveryChangeAsksFirst()
    {
        var saved = Row(ConnectorAccess.Look, Find(), Tool("add", ConnectorToolKind.Change, on: false), Tool("new", ConnectorToolKind.Change, on: false, review: ConnectorToolReview.New));
        var draft = new ConnectorPermissions(ConnectorAccess.Look);

        draft.SetAccess(ConnectorAccess.Change, saved);

        Assert.True(draft.Changes(saved));
        Assert.Equal(new ConnectorChoice("add", true, true), Assert.Single(draft.Decided(saved)));
        Assert.Equal(1, draft.Applied(saved).ToReview);
    }

    [Fact]
    public void ChoicesMadeEarlierStayWhenItIsOpenedAgain()
    {
        var saved = Row(ConnectorAccess.Look, Tool("add", ConnectorToolKind.Change, asks: false), Tool("drop", ConnectorToolKind.Change, on: false));
        var draft = new ConnectorPermissions(ConnectorAccess.Look);

        draft.SetAccess(ConnectorAccess.Change, saved);

        Assert.Empty(draft.Decided(saved));
        Assert.True(draft.Changes(saved));
    }

    [Fact]
    public void AToolTheAppDroppedMeanwhileIsLeftOut()
    {
        var draft = new ConnectorPermissions(ConnectorAccess.Change);
        draft.Choose([Tool("gone", ConnectorToolKind.Change)], ConnectorToolChoice.Off);

        Assert.False(draft.Changes(Row(ConnectorAccess.Change, Find())));
    }

    [Fact]
    public void WhatItMayDoIsSaidInWordsAndNumbers()
    {
        var asks = Tool("add", ConnectorToolKind.Change);
        var runs = Tool("drop", ConnectorToolKind.Change, asks: false);

        Assert.Equal("can do nothing: every tool is off", ConnectorPermissions.MayText(Row(ConnectorAccess.Change, Find(on: false))));
        Assert.Equal("only looks", ConnectorPermissions.MayText(Row(ConnectorAccess.Look, Find(), asks)));
        Assert.Equal("looks, and asks you before each change", ConnectorPermissions.MayText(Row(ConnectorAccess.Change, Find(), asks)));
        Assert.Equal("looks and changes without asking", ConnectorPermissions.MayText(Row(ConnectorAccess.Change, Find(), runs)));
        Assert.Equal("looks and changes, and asks first for 1 of 2 kinds of change", ConnectorPermissions.MayText(Row(ConnectorAccess.Change, Find(), asks, runs)));
        Assert.Equal((1, 1, 1, 1), ConnectorPermissions.Count(Row(ConnectorAccess.Change, Find(), asks, runs, Tool("off", ConnectorToolKind.Look, on: false))));
    }

    [Fact]
    public void WhatWaitsLeadsThenWhatChangesThenWhatLooks()
    {
        var row = Row(ConnectorAccess.Change, Find(), Tool("add", ConnectorToolKind.Change), Tool("new", ConnectorToolKind.Look, review: ConnectorToolReview.New));

        Assert.Equal(["To check", "Changing", "Looking"], ConnectorPermissionGroups.Of(row, null).Select(group => group.Title));
        Assert.Equal("Changing", Assert.Single(ConnectorPermissionGroups.Of(row, "DOES add")).Title);
        Assert.Empty(ConnectorPermissionGroups.Of(row, "nothing"));
        Assert.Equal(["Looking"], ConnectorPermissionGroups.Of(Row(ConnectorAccess.Look, Find(), Tool("add", ConnectorToolKind.Change)), string.Empty).Select(group => group.Title));
    }

    [Fact]
    public async Task AccessAndToolsAreSavedTogetherWithOneLineInTheTrail()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var (connector, agent) = await h.ConnectedAsync(_ct, ConnectorAccess.Look);
        var other = await h.AddedAsync(connector.Id, _ct);

        Assert.True(await h.Admin.SavePermissionsAsync(agent.Id, ConnectorAccess.Change, [new ConnectorChoice("add_comment", true, false), new ConnectorChoice("find_tickets", false, false), new ConnectorChoice("gone", true, true)], _ct));

        var row = (await h.Admin.GetAsync(connector.Id, _ct))!.Agents;
        var mine = row.Single(one => one.Agent.Id == agent.Id);
        Assert.Equal(ConnectorAccess.Change, mine.Agent.Access);
        Assert.Equal("looks and changes without asking", ConnectorPermissions.MayText(mine));
        Assert.False(mine.Tools.Single(tool => tool.RemoteName == "find_tickets").Enabled);
        Assert.Equal(ConnectorAccess.Look, row.Single(one => one.Agent.Id == other.Id).Agent.Access);
        var entry = Assert.Single(h.Agents.Audit.Entries, entry => entry.Action == "connector.permissions");
        Assert.Contains("add_comment runs without asking", entry.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentThatIsGoneOrHasNoAppIsNotSaved()
    {
        await using var h = await ConnectorHarness.CreateAsync(_ct);
        var plain = await h.Agents.AgentAsync(_ct);

        Assert.False(await h.Admin.SavePermissionsAsync(999, ConnectorAccess.Change, [], _ct));
        Assert.False(await h.Admin.SavePermissionsAsync(plain.Id, ConnectorAccess.Change, [], _ct));
        Assert.False(await h.Store.SavePermissionsAsync(plain.Id, ConnectorAccess.Change, [], _ct));
        Assert.Empty(h.Agents.Audit.Entries);
    }
}
