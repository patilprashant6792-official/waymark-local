using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Ui;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>What the Team side of Base camp says about one agent and about hundreds, and in which order.</summary>
public sealed class AgentTeamViewTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static AgentDefinition Agent(long id = 1, string name = "reviewer", bool on = true, long budget = 1_000_000, IReadOnlyList<string>? workspaces = null) =>
        AgentSamples.Definition(id, AgentSamples.Settings(name: name, enabled: on, workspaces: workspaces, limits: AgentRules.DefaultLimits with { DailyTokenBudget = budget }));

    private static AgentDefinition BuiltIn(long id = 2, string name = "wm-keeper", bool retired = false) => Agent(id, name) with { BuiltIn = new BuiltInAgentInfo(name, 1, retired) };

    private static AgentDefinition OfApp(long id = 3, string name = "wm-tickets") => Agent(id, name) with { ConnectorId = 9 };

    private static AgentDefinition Temporary(long id = 4, string name = "tmp-scan") => Agent(id, name) with { IdleMinutes = 30, MadeBy = "client" };

    private static AgentOverviewRow Row(
        AgentDefinition agent, int queued = 0, int running = 0, AgentTaskStatus? last = null, TimeSpan? ago = null, long tokens = 0, string? waiting = null, string? brief = null, AgentHoldFix fix = AgentHoldFix.None) =>
        new(agent, new AgentTaskSummary(agent.Id, queued, running, last, ago is { } time ? Now - time : null, tokens), waiting, brief, fix);

    private static AgentTeamMember Member(AgentOverviewRow row, AgentTeamFacts? facts = null) => AgentTeamView.Member(row, facts ?? new AgentTeamFacts(), Now);

    private static AgentNow Work(long agent, string? intent = "read Loans.cs", string? workspace = "Shop") => new(agent, 77, "Review the last change", "code_read", intent, workspace);

    [Fact]
    public void EachAgentHasOneGroupWithItsOwnColour()
    {
        var groups = new[] { Temporary(), BuiltIn(), Agent(), OfApp() }.Select(AgentTeamView.GroupOf).ToList();

        Assert.Equal([AgentTeamGroup.Temporary, AgentTeamGroup.Waymark, AgentTeamGroup.Yours, AgentTeamGroup.Connectors], groups);
        Assert.Equal(4, groups.Select(AgentTeamView.Css).Distinct().Count());
        Assert.Equal(4, groups.Select(AgentTeamView.Title).Distinct().Count());
        Assert.Equal(4, groups.Select(AgentTeamView.Hint).Distinct().Count());
        Assert.Equal(4, AgentTeamView.BandOrder.Distinct().Count());
    }

    [Fact]
    public void ATemporaryAgentOfAnAppIsTemporaryFirst() => Assert.Equal(AgentTeamGroup.Temporary, AgentTeamView.GroupOf(OfApp() with { IdleMinutes = 5 }));

    [Fact]
    public void UnderItsNameStandsWhoseItIs()
    {
        Assert.Equal("Yours", AgentTeamView.KindOf(Agent(), null));
        Assert.Equal("From Waymark", AgentTeamView.KindOf(BuiltIn(), null));
        Assert.Equal("Retired by Waymark", AgentTeamView.KindOf(BuiltIn(retired: true), null));
        Assert.Equal("For Tickets", AgentTeamView.KindOf(OfApp(), "Tickets"));
        Assert.Equal("For a connector", AgentTeamView.KindOf(OfApp(), null));
        Assert.Equal("Temporary", AgentTeamView.KindOf(Temporary(), null));
    }

    [Fact]
    public void AWorkingAgentLeadsToItsRunAndSaysWhereItWorks()
    {
        var member = Member(Row(Agent(), running: 1), new AgentTeamFacts(Now: Work(1)));

        Assert.Equal(AgentTeamMode.Working, member.Mode);
        Assert.Equal("agents/1?task=77", member.LiveHref);
        Assert.Equal("In Shop: read Loans.cs", AgentTeamView.DoingText(member));
        Assert.Equal("Working", AgentTeamView.StateText(member, Now));
        Assert.Equal("reviewer, working. In Shop: read Loans.cs. Watch its run", AgentTeamView.MarkLabel(member, Now));
    }

    [Fact]
    public void WithoutACallYetItSaysWhatItWasAsked()
    {
        Assert.Equal("Review the last change", AgentTeamView.DoingText(Member(Row(Agent(), running: 1), new AgentTeamFacts(Now: Work(1, null, null)))));
        Assert.Equal("In Tickets: Review the last change", AgentTeamView.DoingText(Member(Row(OfApp(), running: 1), new AgentTeamFacts(Now: Work(3, "", null), App: "Tickets"))));
        Assert.Null(AgentTeamView.DoingText(Member(Row(Agent()))));
    }

    [Fact]
    public void AnAgentThatAsksInTheMiddleOfItsWorkNeedsTheOwnerAndStillLeadsToItsRun()
    {
        var member = Member(Row(Agent(), running: 1), new AgentTeamFacts(CallsWaiting: 2, Now: Work(1)));

        Assert.Equal(AgentTeamMode.NeedsYou, member.Mode);
        Assert.Equal("2 calls wait for you", member.Need!.Brief);
        Assert.Contains("who=1", member.Need.Href, StringComparison.Ordinal);
        Assert.NotNull(member.LiveHref);
        Assert.True(AgentTeamView.Fits(member, AgentTeamFilter.Working) && AgentTeamView.Fits(member, AgentTeamFilter.NeedsYou));
    }

    [Theory]
    [InlineData(AgentHoldFix.AddKey, "Check the key", "setup#setup-agents")]
    [InlineData(AgentHoldFix.SignIn, "Sign in", "connectors/connect/tickets")]
    [InlineData(AgentHoldFix.ConnectApp, "Connect it", "connectors/connect/tickets")]
    [InlineData(AgentHoldFix.RaiseBudget, "Raise it", "agents/3/model")]
    [InlineData(AgentHoldFix.RaiseSharedBudget, "Raise it", "agents/rules")]
    public void EachHoldOffersItsRemedy(AgentHoldFix fix, string button, string href)
    {
        var need = AgentTeamView.NeedOf(Row(OfApp(), queued: 2, waiting: "It cannot work.", fix: fix), new AgentTeamFacts(Slug: "tickets"), Now);

        Assert.Equal((button, href, false), (need!.Fix, need.Href, need.Failed));
    }

    [Fact]
    public void AnAppThatIsNotKnownLeadsToAllConnectors() =>
        Assert.Equal(ConnectorLinks.All, AgentTeamView.NeedOf(Row(OfApp(), fix: AgentHoldFix.SignIn), new AgentTeamFacts(), Now)!.Href);

    [Fact]
    public void AFailedRunSaysWhenAndLeadsToIt()
    {
        var failed = AgentSamples.Task(id: 55, status: AgentTaskStatus.Failed) with { Error = "The model was overloaded.", FinishedUtc = Now.AddMinutes(-5) };
        var known = Member(Row(Agent(), last: AgentTaskStatus.Failed, ago: TimeSpan.FromMinutes(5)), new AgentTeamFacts(LastFailed: failed));
        var older = Member(Row(Agent(), last: AgentTaskStatus.Failed));

        Assert.Equal(AgentTeamMode.Failed, known.Mode);
        Assert.Equal("agents/1?task=55", known.Need!.Href);
        Assert.Equal(AgentSections.TrailHref(who: 1), older.Need!.Href);
        Assert.Equal("Its last run failed.", older.Need.Why);
    }

    [Fact]
    public void AModelThatRetiresIsNamedWithItsDate()
    {
        var model = new AgentModelInfo("old-1", "Old 1", Retiring: true, RetiresUtc: new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero));

        var need = Member(Row(Agent()), new AgentTeamFacts(Model: model)).Need!;

        Assert.Equal("Model retires soon", need.Brief);
        Assert.Contains("1 Mar 2027", need.Why, StringComparison.Ordinal);
        Assert.Equal(AgentSections.ModelHref(1), need.Href);
    }

    [Fact]
    public void AnAgentThatIsOffNeedsNothing()
    {
        var off = Member(Row(Agent(on: false), queued: 1, last: AgentTaskStatus.Failed, fix: AgentHoldFix.AddKey), new AgentTeamFacts(Questions: 1));

        Assert.Null(off.Need);
        Assert.Equal(AgentTeamMode.Off, off.Mode);
        Assert.Equal("Off, 1 task waits", AgentTeamView.StateText(off, Now));
        Assert.Equal("Off", AgentTeamView.StateText(Member(Row(Agent(on: false))), Now));
    }

    [Fact]
    public void WhatOnlyPassesByItselfNeedsNobody()
    {
        var paused = Member(Row(Agent(), queued: 1, waiting: "A rate limit until 12:10.", brief: "Rate limit"));

        Assert.Null(paused.Need);
        Assert.Equal("Rate limit", AgentTeamView.StateText(paused, Now));
        Assert.Equal("2 queued", AgentTeamView.StateText(Member(Row(Agent(), queued: 2)), Now));
        Assert.Equal("Ready", AgentTeamView.StateText(Member(Row(Agent())), Now));
    }

    [Fact]
    public void EachModeLooksDifferent()
    {
        var modes = Enum.GetValues<AgentTeamMode>();

        Assert.Equal(modes.Length, modes.Select(AgentTeamView.ModeCss).Distinct().Count());
        Assert.Equal(modes.Length, modes.Select(AgentTeamView.StateOf).Distinct().Count());
    }

    [Fact]
    public void ATemporaryAgentCountsDownAndStandsStillWhileItWorks()
    {
        var idle = Row(Temporary(), last: AgentTaskStatus.Succeeded, ago: TimeSpan.FromMinutes(9));
        var busy = Row(Temporary(5), running: 1);

        Assert.Equal("Ends in 21 min", AgentTeamView.EndsText(idle, Now));
        Assert.Equal(70, AgentTeamView.EndsPercent(idle, Now));
        Assert.Equal("Ends in 21 min", AgentTeamView.StateText(Member(idle), Now));
        Assert.Null(AgentTeamView.EndsText(busy, Now));
        Assert.Equal(100, AgentTeamView.EndsPercent(busy, Now));
        Assert.Equal("Next one ends in 21 min", AgentTeamView.NextEndText([Member(idle), Member(busy)], Now));
        Assert.Null(AgentTeamView.NextEndText([Member(busy)], Now));
        Assert.Null(AgentTeamView.EndsText(Row(Agent(), last: AgentTaskStatus.Succeeded, ago: TimeSpan.Zero), Now));
    }

    [Fact]
    public void WhereItWorksDependsOnWhoseItIs()
    {
        Assert.Equal("Every workspace", AgentTeamView.WorksIn(Member(Row(Agent())), []));
        Assert.Equal("Shop, Lab", AgentTeamView.WorksIn(Member(Row(Agent(workspaces: ["Shop", "Lab"]))), []));
        Assert.Equal("Shop", AgentTeamView.WorksIn(Member(Row(BuiltIn())), ["Shop"]));
        Assert.Equal("No workspace lets it in yet", AgentTeamView.WorksIn(Member(Row(BuiltIn())), []));
        Assert.Equal("Tickets only", AgentTeamView.WorksIn(Member(Row(OfApp()), new AgentTeamFacts(App: "Tickets")), []));
        Assert.Equal("Its app only", AgentTeamView.WorksIn(Member(Row(OfApp())), []));
    }

    [Fact]
    public void TheSentenceSaysWhoNeedsTheOwnerAndWhoWorks()
    {
        var calm = Member(Row(Agent()));
        var asks = Member(Row(Agent(2, "asker")), new AgentTeamFacts(Questions: 1));
        var works = Member(Row(Agent(3, "worker"), running: 1), new AgentTeamFacts(Now: Work(3)));

        Assert.Equal("Everyone who is on is ready. Nobody needs you.", AgentTeamView.Sentence([calm]));
        Assert.Equal("1 of 3 agents needs you. The rest get on without you. 1 is at work now.", AgentTeamView.Sentence([calm, asks, works]));
        Assert.StartsWith("2 of 2 agents need you.", AgentTeamView.Sentence([asks, asks]), StringComparison.Ordinal);
        Assert.Equal("Nobody is on. Switch on the ones you want to work.", AgentTeamView.Sentence([Member(Row(Agent(on: false)))]));
        Assert.Equal("Nobody is on. Switch on the ones you want to work.", AgentTeamView.Sentence([]));
        Assert.Equal("1 needs you · 1 working", AgentTeamView.BandText([calm, asks, works]));
        Assert.Equal("1 on", AgentTeamView.BandText([calm]));
        Assert.Empty(AgentTeamView.BandText([]));
    }

    [Fact]
    public void EveryFilterHasAnAddressThatLeadsBackToIt()
    {
        foreach (var filter in Enum.GetValues<AgentTeamFilter>())
        {
            Assert.Equal(filter, AgentTeamView.FilterOf(AgentTeamView.SlugOf(filter)));
        }

        Assert.Equal(AgentTeamFilter.Working, AgentTeamView.FilterOf("WORKING"));
        Assert.Equal(AgentTeamFilter.Everyone, AgentTeamView.FilterOf("nonsense"));
        Assert.Equal("agents?view=team&show=working", AgentSections.TeamHref(AgentTeamFilter.Working));
        Assert.Equal(AgentSections.Team, AgentSections.TeamHref(AgentTeamFilter.Everyone));
    }

    [Fact]
    public void ThoseThatNeedTheOwnerLeadOutOfEveryGroup()
    {
        var members = new[] { Member(Row(OfApp(), fix: AgentHoldFix.SignIn)), Member(Row(Agent())), Member(Row(BuiltIn())), Member(Row(Temporary())) };

        var sections = AgentTeamView.Sections(members, null, AgentTeamFilter.Everyone, AgentTeamSort.NeedsYou);

        Assert.Equal(["Needs you", "Temporary", "From Waymark", "Yours"], sections.Select(section => section.Title));
        Assert.Equal(3, Assert.Single(sections[0].Members).Id);
        Assert.Empty(AgentTeamView.SpentText(sections[0], default));
        Assert.Equal(4, sections.Select(section => section.Id).Distinct().Count());
    }

    [Fact]
    public void AnyOtherOrderKeepsEachAgentInItsGroup()
    {
        var members = new[] { Member(Row(OfApp(), fix: AgentHoldFix.SignIn)), Member(Row(Agent())) };

        Assert.Equal(["Yours", "For your connectors"], AgentTeamView.Sections(members, null, AgentTeamFilter.Everyone, AgentTeamSort.Name).Select(section => section.Title));
        Assert.Equal(["Yours"], AgentTeamView.Sections(members, AgentTeamGroup.Yours, AgentTeamFilter.Everyone, AgentTeamSort.NeedsYou).Select(section => section.Title));
        Assert.Equal(["For your connectors"], AgentTeamView.Sections(members, null, AgentTeamFilter.NeedsYou, AgentTeamSort.NeedsYou).Select(section => section.Title));
        Assert.Empty(AgentTeamView.Sections(members, null, AgentTeamFilter.Working, AgentTeamSort.NeedsYou));
        Assert.Empty(AgentTeamView.Sections([], null, AgentTeamFilter.Everyone, AgentTeamSort.NeedsYou));
    }

    [Fact]
    public void TheOrdersPutTheirOwnFirst()
    {
        var quiet = Member(Row(Agent(1, "b-quiet"), last: AgentTaskStatus.Succeeded, ago: TimeSpan.FromDays(2), tokens: 9));
        var recent = Member(Row(Agent(2, "c-recent"), last: AgentTaskStatus.Succeeded, ago: TimeSpan.FromMinutes(1), tokens: 1));
        var works = Member(Row(Agent(3, "d-works"), running: 1), new AgentTeamFacts(Now: Work(3)));
        var off = Member(Row(Agent(4, "a-off", on: false)));
        AgentTeamMember[] all = [quiet, off, works, recent];

        Assert.Equal([4, 1, 2, 3], AgentTeamView.Sorted(all, AgentTeamSort.Name).Select(member => member.Id));
        Assert.Equal(1, AgentTeamView.Sorted(all, AgentTeamSort.Cost)[0].Id);
        Assert.Equal([3, 2, 1, 4], AgentTeamView.Sorted(all, AgentTeamSort.LastWorked).Select(member => member.Id));
        Assert.Equal([3, 2, 1, 4], AgentTeamView.Sorted(all, AgentTeamSort.NeedsYou).Select(member => member.Id));
        Assert.Equal(4, Enum.GetValues<AgentTeamSort>().Select(AgentTeamView.SortText).Distinct().Count());
    }

    [Fact]
    public void TokensAreSaidAgainstTheBudgetThatCounts()
    {
        var temporary = AgentTeamView.Sections([Member(Row(Temporary(), tokens: 120_000))], null, AgentTeamFilter.Everyone, AgentTeamSort.Name)[0];

        Assert.Equal("525k of 1M", AgentTeamView.TokensText(Row(Agent(), tokens: 525_000)));
        Assert.Equal("525k", AgentTeamView.TokensText(Row(Agent(budget: 0), tokens: 525_000)));
        Assert.Equal("200k of 2M shared tokens today", AgentTeamView.SpentText(temporary, (200_000, 2_000_000)));
        Assert.Equal("120k tokens today", AgentTeamView.SpentText(temporary, (200_000, 0)));
    }

    [Fact]
    public void TheDayIsSaidInDollarsOnceItsCostIsKnown()
    {
        var first = Row(Agent(1, "a"), tokens: 525_000) with { CostToday = new AgentCost(200_000_000) };
        var second = Row(Agent(2, "b"), tokens: 9_000) with { CostToday = new AgentCost(190_000_000, Estimated: true) };
        var third = Row(Agent(3, "c"), tokens: 900_000);
        AgentTeamMember[] members = [Member(second), Member(third), Member(first)];
        var yours = AgentTeamView.Sections(members, null, AgentTeamFilter.Everyone, AgentTeamSort.Name)[0];
        var temporary = AgentTeamView.Sections([Member(Row(Temporary(), tokens: 120_000) with { CostToday = new AgentCost(200_000_000) })], null, AgentTeamFilter.Everyone, AgentTeamSort.Name)[0];

        Assert.Equal("$0.20", AgentTeamView.TodayText(first));
        Assert.Equal(AgentTeamView.TokensText(third), AgentTeamView.TodayText(third));
        Assert.Equal("about $0.39 today", AgentTeamView.SpentText(yours, (0, 0)));
        Assert.Equal("$0.20 · 200k of 2M shared tokens today", AgentTeamView.SpentText(temporary, (200_000, 2_000_000)));
        Assert.Equal([1, 2, 3], AgentTeamView.Sorted(members, AgentTeamSort.Cost).Select(member => member.Id));
        Assert.Null(AgentTeamView.CostOf([Member(third)]));
    }

    [Fact]
    public void TheDetailsShowTheOnePickedElseTheFirstOfTheList()
    {
        AgentTeamMember[] members = [Member(Row(Agent(1, "b"))), Member(Row(Agent(2, "a")))];
        var sections = AgentTeamView.Sections(members, null, AgentTeamFilter.Everyone, AgentTeamSort.Name);

        Assert.Equal(1, AgentTeamView.Picked(members, sections, 1)!.Id);
        Assert.Equal(2, AgentTeamView.Picked(members, sections, null)!.Id);
        Assert.Equal(2, AgentTeamView.Picked(members, sections, 99)!.Id);
        Assert.Equal(1, AgentTeamView.Picked(members, [], null)!.Id);
        Assert.Null(AgentTeamView.Picked([], [], 1));
    }

    [Fact]
    public void HundredsOfAgentsAreSortedIntoTheirGroupsOnce()
    {
        var members = Enumerable.Range(1, 400).Select(id => Member(Row((id % 4) switch { 0 => Temporary(id, $"tmp-{id}"), 1 => BuiltIn(id, $"wm-{id}"), 2 => Agent(id, $"own-{id}"), _ => OfApp(id, $"app-{id}") }))).ToList();

        var sections = AgentTeamView.Sections(members, null, AgentTeamFilter.Everyone, AgentTeamSort.NeedsYou);

        Assert.Equal(4, sections.Count);
        Assert.Equal(400, sections.SelectMany(section => section.Members).Select(member => member.Id).Distinct().Count());
    }
}
