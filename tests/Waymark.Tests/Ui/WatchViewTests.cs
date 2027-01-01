using Waymark.Core.Agents;
using Waymark.Core.Commands;
using Waymark.Core.LiveFeed;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;
using Waymark.Tests.Commands;
using Waymark.Tests.Support;

namespace Waymark.Tests.Ui;

/// <summary>The switch between Home and Base camp: what each half says, and where it leads.</summary>
public sealed class WatchViewTests
{
    private const string Curator = AgentRules.ClientPrefix + "curator";

    private static readonly DateTimeOffset Now = new(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);

    private static ActivityItem Call(string? actor) => new(1, LogKind.Tool, "code_read", Now) { Actor = actor };

    private static CommandRun Held(string actor) => FakeCommandRuns.Run(1, CommandRunStatus.WaitingApproval, Now) with { Actor = actor };

    [Fact]
    public void ClaudeIsIdleWhenOnlyItsAgentsWork()
    {
        Assert.Equal(new WatchNow(StatusState.Off, "Idle"), WatchView.Claude(false, [], []));
        Assert.Equal(new WatchNow(StatusState.Off, "Idle"), WatchView.Claude(false, [Call(Curator)], [Held(Curator)]));
    }

    [Fact]
    public void ClaudeWorksWhileAClientsCallIsUnderWay()
    {
        Assert.Equal(new WatchNow(StatusState.Working, "Working", true), WatchView.Claude(false, [Call(Curator), Call("claude")], []));
        Assert.Equal(new WatchNow(StatusState.Working, "Working", true), WatchView.Claude(false, [Call(null)], []));
    }

    [Fact]
    public void WhatWaitsForTheOwnerIsSaidBeforeTheWork()
    {
        Assert.Equal(new WatchNow(StatusState.Attention, "1 needs your OK"), WatchView.Claude(false, [Call("claude")], [Held("claude"), Held(Curator)]));
        Assert.Equal(new WatchNow(StatusState.Attention, "2 need your OK"), WatchView.Claude(false, [], [Held("claude"), Held("claude")]));
    }

    [Theory]
    [InlineData(0, 0, 0, "Idle", StatusState.Off, false)]
    [InlineData(1, 0, 0, "1 working", StatusState.Working, true)]
    [InlineData(2, 0, 3, "2 working · 3 to answer", StatusState.Working, true)]
    [InlineData(2, 1, 3, "2 working · 1 needs your OK · 3 to answer", StatusState.Attention, false)]
    [InlineData(0, 0, 1, "1 to answer", StatusState.Attention, false)]
    public void TheCampSaysWhoWorksAndWhatWantsTheOwner(int working, int calls, int questions, string text, StatusState state, bool live) =>
        Assert.Equal(new WatchNow(state, text, live), WatchView.Camp(false, working, calls, [], questions));

    [Fact]
    public void AnAgentsHeldCommandCountsForTheCampOnly() =>
        Assert.Equal(new WatchNow(StatusState.Attention, "2 need your OK"), WatchView.Camp(false, 0, 1, [Held(Curator), Held("claude")], 0));

    [Fact]
    public void APauseIsSaidOnBothHalves()
    {
        Assert.Equal("Paused", WatchView.Claude(true, [Call("claude")], [Held("claude")]).Text);
        Assert.Equal("Paused", WatchView.Camp(true, 2, 1, [], 3).Text);
    }

    [Fact]
    public void TheSwitchLeadsToTheLineAndTheWallAtFirst()
    {
        var places = new WatchPlaces();

        Assert.Equal("./", places.HrefOf(WatchSide.Claude));
        Assert.Equal(AgentSections.Wall, places.HrefOf(WatchSide.Camp));
    }

    [Theory]
    [InlineData("?view=terminal&terminal=7", "./?view=terminal")]
    [InlineData("?group=code", "./?group=code")]
    [InlineData("?terminal=7#x", "./")]
    [InlineData("?view=", "./")]
    [InlineData("?view=a%26b%3Dc", "./?view=a%26b%3Dc")]
    public void HomeIsRememberedByItsView(string address, string href)
    {
        var places = new WatchPlaces();

        places.Remember(address);

        Assert.Equal(href, places.HrefOf(WatchSide.Claude));
        Assert.Equal(AgentSections.Wall, places.HrefOf(WatchSide.Camp));
    }

    [Theory]
    [InlineData("agents?view=team&show=working", "agents?view=team")]
    [InlineData("agents?view=trail&run=12#run-12", "agents?view=trail")]
    [InlineData("agents#question-4", "agents")]
    [InlineData("agents/", "agents")]
    public void TheCampIsRememberedByItsSideOnly(string address, string href)
    {
        var places = new WatchPlaces();

        places.Remember(address);

        Assert.Equal(href, places.HrefOf(WatchSide.Camp));
        Assert.Equal("./", places.HrefOf(WatchSide.Claude));
    }

    [Theory]
    [InlineData("agents/5/settings?view=x")]
    [InlineData("audit?view=live")]
    public void AnotherPageChangesNothing(string address)
    {
        var places = new WatchPlaces();
        places.Remember("?view=terminal");
        places.Remember("agents?view=team");

        places.Remember(address);

        Assert.Equal("./?view=terminal", places.HrefOf(WatchSide.Claude));
        Assert.Equal("agents?view=team", places.HrefOf(WatchSide.Camp));
    }

    [Fact]
    public async Task ACommandUnderWayNamesWhoAskedForIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var h = await CommandHarness.CreateAsync(ct);
        await h.SetGateAsync("dotnet.build", CommandGate.Ask);

        await h.Coordinator.SubmitAsync(h.Submission("dotnet.build", (_, _) => throw new InvalidOperationException("It waits for the owner.")), ct);

        Assert.Equal("claude", Assert.Single(h.Activity.Current()).Actor);
    }
}
