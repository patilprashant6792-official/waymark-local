using Waymark.Core.Agents;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>New work waits behind a button while the owner reads, and their place never passes a run they were not shown.</summary>
public sealed class AgentTrailArrivalsTests
{
    private static AgentTrailRun Run(long no) => new(no, false, AgentSamples.Task(id: 100 + no, status: AgentTaskStatus.Succeeded));

    private static AgentTask Open(long no) => AgentSamples.Task(id: 100 + no);

    [Fact]
    public void APageThatShowsNothingTakesEverythingIn()
    {
        var page = new AgentTrailArrivals();

        page.Read([], []);
        Assert.Equal(0, page.CompleteTo([]));

        page.Read([Run(1)], [Open(2)]);
        Assert.True(page.Shows(101) && page.Shows(102));
        Assert.Equal(0, page.Waiting([Run(1)], [Open(2)]));
    }

    [Fact]
    public void WhatStartsWhileTheOwnerReadsWaitsUntilTheyAsk()
    {
        var page = new AgentTrailArrivals();
        page.Read([Run(1)], []);

        page.Read([Run(1), Run(2)], [Open(3)]);

        Assert.False(page.Shows(102) || page.Shows(103));
        Assert.Equal(2, page.Waiting([Run(1), Run(2)], [Open(3)]));
        // It ended meanwhile: still one piece of work.
        Assert.Equal(2, page.Waiting([Run(1), Run(2), Run(3)], [Open(3)]));

        page.TakeIn([Run(1), Run(2)], [Open(3)]);
        Assert.Equal(0, page.Waiting([Run(1), Run(2), Run(3)], []));
    }

    [Fact]
    public void WorkThatWasOnThePageStaysThereWhenItEnds()
    {
        var page = new AgentTrailArrivals();
        page.Read([Run(1)], [Open(2)]);

        page.Read([Run(1), Run(2)], []);

        Assert.True(page.Shows(102));
        Assert.Equal(2, page.CompleteTo([Run(1), Run(2)]));
    }

    [Fact]
    public void ThePlaceStopsBeforeARunThatWaits()
    {
        var page = new AgentTrailArrivals();
        page.Read([Run(1)], [Open(3)]);
        AgentTrailRun[] runs = [Run(1), Run(2), Run(3)];

        page.Read(runs, []);
        Assert.Equal(1, page.CompleteTo(runs));

        page.TakeIn(102);
        Assert.Equal(3, page.CompleteTo(runs));
    }
}
