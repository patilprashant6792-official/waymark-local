using Waymark.Core.Agents;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Tests.Agents.Wall;

/// <summary>The pure parts of the wall: what is alike, how it reads, and where its addresses go.</summary>
public sealed class WallTextTests
{
    [Fact]
    public void TheClosestQuestionsShareWhatNamesThings()
    {
        var questions = new[] { Question(1, "May I delete note #1240?"), Question(2, "May I delete note #977?"), Question(3, "Set the GitHub rules for develop.") };

        var close = WallRules.Candidates("Confirm that note #1240 (steward output) can be deleted", questions, 5);

        Assert.Equal(1, close[0].Id);
        Assert.DoesNotContain(close, question => question.Id == 3);
        Assert.Empty(WallRules.Candidates("the of and", questions, 5));
        Assert.Single(WallRules.Candidates("note", questions, 1));
    }

    [Fact]
    public void CuttingNeverBreaksACharacter()
    {
        Assert.Equal("abc", WallRules.Cut("abc", 3));
        Assert.Equal("ab…", WallRules.Cut("abcd", 3));
        Assert.Equal("a…", WallRules.Cut("a😀bc", 3));
        Assert.Null(WallRules.OneLine(" \n "));
        Assert.Equal("a b", WallRules.OneLine(" a\n b "));
    }

    [Theory]
    [InlineData(0, 0, true, "Nothing has come in yet")]
    [InlineData(0, 0, false, "You are up to date.")]
    [InlineData(0, 1, false, "1 report is new. Nobody waits for you.")]
    [InlineData(1, 0, false, "1 question waits for you.")]
    [InlineData(3, 2, false, "3 questions wait for you, and 2 reports are new.")]
    public void TheWallBeginsWithWhatMatters(int open, int fresh, bool empty, string start) =>
        Assert.StartsWith(start, WallView.Headline(open, fresh, empty), StringComparison.Ordinal);

    [Fact]
    public void TheFirstNewsIsNotCalledNothing() => Assert.StartsWith("The first news is in", WallView.Headline(0, 0, true, sorting: true), StringComparison.Ordinal);

    [Fact]
    public void ThereAreWordsForWhatARunLeftAndHowOftenAQuestionCame()
    {
        Assert.Null(WallView.Marks(null));
        Assert.Null(WallView.Marks(new WallRunMarks(false, 0, 0)));
        Assert.Equal("On the wall, asked you 2 things, needs an answer you were asked for already", WallView.Marks(new WallRunMarks(true, 2, 1)));
        Assert.Equal(("Asked once", (string?)null), (WallView.Asked(Question(1, "x")), WallView.AskedLook(Question(1, "x"))));
        Assert.Equal(("Asked 7 times", "warn"), (WallView.Asked(Question(1, "x") with { TimesAsked = 7 }), WallView.AskedLook(Question(1, "x") with { TimesAsked = 7 })));
        Assert.Equal("hot", WallView.AskedLook(Question(1, "x") with { TimesAsked = 12 }));
        Assert.Equal("2 questions, asked 8 times in all", WallView.InAll([Question(1, "x") with { TimesAsked = 7 }, Question(2, "y")]));
        Assert.Equal("1 question", WallView.InAll([Question(1, "x")]));
        Assert.Null(WallView.Others([new WallAsker(1, "a")]));
        Assert.Equal(" and 2 more", WallView.Others([new WallAsker(1, "a"), new WallAsker(2, "b"), new WallAsker(3, "c")]));
        Assert.Equal("Wall: 2 new things, 1 question waits for you", WallView.BellLabel(new WallCounts(2, 9, 1, 0, 0)));
        Assert.Equal("Wall: nothing new, no question waits for you", WallView.BellLabel(WallCounts.None));
        Assert.True(WallView.IsLong(string.Join('\n', Enumerable.Repeat("x", 10))));
        Assert.False(WallView.IsLong("short"));
        Assert.Null(WallView.Kind(WallPostKind.Done));
        Assert.Equal("Warning", WallView.Kind(WallPostKind.Warning)!.Value.Text);
    }

    [Theory]
    [InlineData(null, false, AgentsSide.Wall)]
    [InlineData(null, true, AgentsSide.Trail)]
    [InlineData("trail", false, AgentsSide.Trail)]
    [InlineData("Team", true, AgentsSide.Team)]
    [InlineData("wall", true, AgentsSide.Wall)]
    [InlineData("attic", false, AgentsSide.Wall)]
    public void ThePageOpensOnTheWallAndOldLinksOnTheTrail(string? view, bool namesRuns, AgentsSide side) => Assert.Equal(side, AgentSections.SideOf(view, namesRuns));

    [Fact]
    public void TheAddressesNameTheirSide()
    {
        Assert.Equal(["agents", "agents?view=trail", "agents?view=team"], Enum.GetValues<AgentsSide>().Select(AgentSections.SideHref));
        Assert.Equal("agents?view=wall&who=3", AgentSections.WallHref(3));
        Assert.Equal("agents", AgentSections.WallHref(null));
    }

    [Fact]
    public void ANewsItemSaysWhatHappenedAndLeadsToIt()
    {
        WallEvent One(WallEventKind kind, long? post = null, long? question = null, bool blocking = false) => new(1, kind, post, question, "steward", "x", 12, blocking, DateTimeOffset.UnixEpoch);

        Assert.Equal(("steward reported", "agents#post-4"), Read(One(WallEventKind.Post, post: 4)));
        Assert.Equal(("steward asks", "agents#question-7"), Read(One(WallEventKind.Question, question: 7)));
        Assert.Equal("steward asks, and waits for you", WallView.News(One(WallEventKind.Question, question: 7, blocking: true)));
        Assert.Equal("Asked 12 times now", WallView.News(One(WallEventKind.Repeat, question: 7)));
        Assert.Equal("steward replied to you", WallView.News(One(WallEventKind.Reply, post: 4)));
        Assert.Equal("steward could not reply", WallView.News(One(WallEventKind.ReplyFailed, post: 4)));
        Assert.Equal(("Your answer did not settle it", "agents"), Read(One(WallEventKind.CameBack)));
        static (string, string) Read(WallEvent one) => (WallView.News(one), WallView.NewsHref(one));
    }

    [Theory]
    [InlineData(0, 0, "No run ended today")]
    [InlineData(1, 0, "1 run today")]
    [InlineData(1, 1, "1 run today, a quiet one")]
    [InlineData(3, 3, "3 runs today, all quiet")]
    [InlineData(31, 27, "31 runs today, 27 of them quiet")]
    public void TheTimelineSumsUpTheDay(int runs, int quiet, string text) => Assert.Equal(text, WallView.Today(new AgentTrailCount(runs, quiet, 1)));

    [Fact]
    public void TheRowAboveTheWallHasEveryoneWithSomethingToShowAndTheOneChosen()
    {
        AgentOverviewRow Row(long id, string name, int running = 0, AgentTaskStatus last = AgentTaskStatus.Succeeded) =>
            new(AgentSamples.Definition() with { Id = id, Settings = AgentSamples.Settings(name) with { Enabled = true } }, new AgentTaskSummary(id, 0, running, last, null, 0), null);

        AgentOverviewRow[] rows = [Row(1, "idle"), Row(2, "reporter"), Row(3, "asker"), Row(4, "worker", running: 1), Row(5, "broken", last: AgentTaskStatus.Failed), Row(6, "chosen")];

        var members = WallView.Members(rows, new Dictionary<long, int> { [3] = 2 }, [2], new Dictionary<long, string>(), 6, [2]);

        // Who waits for the owner leads, then who works and who has something new.
        Assert.Equal(["asker", "worker", "reporter", "broken", "chosen"], members.Select(member => member.Name));
        Assert.Equal(["need", "work", "fresh", "fail", null], members.Select(member => member.Ring));
        Assert.Equal(2, members[0].Waiting);
        Assert.Equal("2 questions from asker for you", members[0].Title);
        Assert.StartsWith("worker works now", members[1].Title, StringComparison.Ordinal);
        Assert.Equal("reporter has something new", members[2].Title);
        Assert.Equal("The last run of broken failed", members[3].Title);
        Assert.Equal("Only what chosen reports", members[4].Title);
    }

    [Fact]
    public void WithoutNewsNobodyIsFresh() =>
        Assert.False(Assert.Single(WallView.Members([new(AgentSamples.Definition(), new AgentTaskSummary(1, 0, 0, null, null, 0), null)], new Dictionary<long, int>(), [AgentSamples.Definition().Id], new Dictionary<long, string>(), null)).Fresh);

    [Theory]
    [InlineData("wm-memory-steward", "memory-steward")]
    [InlineData("my-wm-agent", "my-wm-agent")]
    [InlineData("wm-", "wm-")]
    public void AFaceHasAShortName(string name, string shown) => Assert.Equal(shown, WallView.ShortName(name));

    [Theory]
    [InlineData("The export works.", "The export works.\n\nIt is tested.", "It is tested.")]
    [InlineData("The export works", "**The export works.**\nIt is tested.", "It is tested.")]
    [InlineData("The export works", "## the export works", "")]
    [InlineData("The export works", "The export works, but slowly.", "The export works, but slowly.")]
    [InlineData("The export works", "", "")]
    public void AReportDoesNotSayItsTitleTwice(string title, string body, string rest) => Assert.Equal(rest, WallView.Rest(Post(title, body)));

    [Theory]
    [InlineData("", 0)]
    [InlineData("o", 0)]
    [InlineData("oa", 0)]
    [InlineData("oao", 0)]
    [InlineData("oaoa", 2)]
    [InlineData("oaoao", 2)]
    [InlineData("ooo", 1)]
    public void EarlierCommentsFoldButAReplyKeepsItsQuestion(string authors, int folded) =>
        Assert.Equal(folded, WallView.Folded([.. authors.Select((who, at) => new WallComment(at + 1, 1, who == 'o', "x", null, null, WallCommentStatus.Replied, null, DateTimeOffset.UnixEpoch))]));
    [Fact]
    public void ATimeIsHowLongAgoUntilADateSaysMore()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(10);

        Assert.Equal("3 h ago", WallView.When(now.AddHours(-3), now));
        Assert.Equal("47 h ago", WallView.When(now.AddHours(-47), now));
        Assert.Equal(DisplayFormat.DayAndClock(now.AddDays(-2)), WallView.When(now.AddDays(-2), now));
    }

    [Fact]
    public void TheWallsToolsAreNobodysToGive()
    {
        ToolDescriptor[] tools = [AgentSamples.Tool("agents"), AgentSamples.Tool(WallRules.ToolName, isInternal: true), AgentSamples.Tool(WallRules.ReviewTool, isInternal: true), AgentSamples.Tool(WallRules.DecideTool, isInternal: true)];

        Assert.Equal(["agents"], AgentToolProfiles.Offered(tools).Select(tool => tool.Name));
        Assert.Equal(["agents"], AgentToolProfiles.Resolve(AgentToolProfiles.Orchestrator, tools));
        Assert.All(tools, tool => Assert.Equal(ToolGroup.Agents, ToolGroups.Of(tool.Name)));
        Assert.True(BuiltInAgents.WorksWithoutWorkspace("wm-herald"));
        Assert.False(BuiltInAgents.WorksWithoutWorkspace("wm-memory-steward"));
    }

    [Theory]
    [InlineData("The CSV export cannot be started yet: its button is not connected.", null)]
    [InlineData("Three notes and 12 flows disagree about refunds.", null)]
    [InlineData("Issue #482 is fixed in Shop.", null)]
    [InlineData("The README says the app needs Node.js 20, the code needs 22.", null)]
    [InlineData("See https://example.com/docs/setup.html for the new steps; it runs on localhost:47100 now.", null)]
    [InlineData("Login and/or sign-up skips the check since 10:37.", null)]
    [InlineData("Five repairs (notes #1209, #1213) are resolved.", "notes #1209")]
    [InlineData("Follow-up to task #736.", "task #736")]
    [InlineData("The check is missing in src/Orders/OrderService.cs.", "src/Orders/OrderService.cs")]
    [InlineData("It is in src\\Orders\\Pay.ts now.", "src\\Orders\\Pay.ts")]
    [InlineData("OrderService.cs:42 swallows the error.", "OrderService.cs:42")]
    [InlineData("", null)]
    public void WhatOnlyTheAgentCanReadIsFoundAndPlainWordsAreNot(string text, string? mark) => Assert.Equal(mark, WallRules.MarkOfWork(text));

    private static WallPost Post(string title, string body) =>
        new(1, "Shop", 1, "steward", null, WallPostKind.Done, title, body, WallPostStatus.Published, null, null, null, 1, DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch);
    private static WallQuestion Question(long id, string text) =>
        new(id, "Shop", text, WallQuestionStatus.Open, false, [], 1, 0, null, null, null, null, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
}
