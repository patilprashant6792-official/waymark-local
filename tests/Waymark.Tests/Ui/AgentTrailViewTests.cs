using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>The words and the order of the trail: what is folded, what is never moved, and what the map says.</summary>
public sealed class AgentTrailViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, string> Clients = new(StringComparer.Ordinal) { ["wm_abc"] = "Claude" };

    private static AgentTrailRun Run(long no, bool quiet = false, long? parent = null, DateTimeOffset? at = null, AgentTaskStatus status = AgentTaskStatus.Succeeded, long agent = 1) =>
        new(no, quiet, AgentSamples.Task(id: 100 + no, status: status, parentTaskId: parent) with { AgentId = agent, StartedUtc = Now, FinishedUtc = at ?? Now.AddMinutes(no) });

    private static AgentJob Job(long id, long agentId, string name, DateTimeOffset? next, bool enabled = true) =>
        new(id, agentId, AgentSamples.Job(name: name, enabled: enabled), null, next, Now, Now, "test");

    private static AgentOverviewRow Row(long id, string name, bool enabled = true) =>
        new(AgentSamples.Definition(id, AgentSamples.Settings(name: name, enabled: enabled)), new AgentTaskSummary(id, 0, 0, null, null, 0), null);

    private static StoredAgentStep Step(int seq, AgentStepKind kind, string text, string? tool = null, bool isError = false) =>
        new(seq, 1, seq, new AgentStep(kind, text, tool, isError), Now.AddSeconds(seq));

    [Theory]
    [InlineData(6, 0, 3, false, "Since you were here, three agents made 6 runs.")]
    [InlineData(8, 2, 2, false, "Since you were here, two agents made 8 runs: 6 to read and 2 quiet checks that found nothing new.")]
    [InlineData(1, 1, 1, false, "Since you were here, one agent made 1 quiet check that found nothing new.")]
    [InlineData(2, 1, 1, true, "In the last day, one agent made 2 runs: 1 to read and 1 quiet check that found nothing new.")]
    [InlineData(40, 0, 13, false, "Since you were here, 13 agents made 40 runs.")]
    public void TheHeadlineSaysWhatHappened(int runs, int quiet, int agents, bool first, string expected) =>
        Assert.Equal(expected, AgentTrailView.Headline(new AgentTrailCount(runs, quiet, agents), first, Now));

    [Fact]
    public void ATrailWithNothingNewSaysSo()
    {
        var none = new AgentTrailCount(0, 0, 0);

        Assert.StartsWith("You have seen everything your agents did. Nothing new since ", AgentTrailView.Headline(none, false, Now), StringComparison.Ordinal);
        Assert.StartsWith("Nobody has walked here yet.", AgentTrailView.Headline(none, true, null), StringComparison.Ordinal);
    }

    [Fact]
    public void AFilterHasItsOwnHeadline()
    {
        Assert.Equal("Two runs failed today.", AgentTrailView.FilteredHeadline(2, null, true, null));
        Assert.Equal("One run failed today.", AgentTrailView.FilteredHeadline(1, null, true, null));
        Assert.Equal("No run failed today.", AgentTrailView.FilteredHeadline(0, null, true, null));
        Assert.Equal("wm-context7 made 3 runs on this stretch of the trail.", AgentTrailView.FilteredHeadline(3, "wm-context7", false, null));
        Assert.Equal("1 run mentions \u201cloan\u201d.", AgentTrailView.FilteredHeadline(1, null, false, " loan "));
        Assert.Equal("No run mentions \u201cloan\u201d.", AgentTrailView.FilteredHeadline(0, "x", true, "loan"));
    }

    [Fact]
    public void TheNewestStandsOnTopAndQuietChecksThatFollowEachOtherFold()
    {
        AgentTrailRun[] runs = [Run(1), Run(2, quiet: true), Run(3, quiet: true), Run(4), Run(5, quiet: true)];

        var items = AgentTrailView.Items(runs, null, fold: true);

        Assert.Equal([(5L, 1, true), (4L, 1, false), (2L, 2, true), (1L, 1, false)], items.Select(item => (item.Key, item.Runs.Count, item.Folded)));
        Assert.Equal("A quiet check by memory-curator. Nothing new was found.", AgentTrailView.QuietText(items[0].Runs));
        Assert.Equal("Two quiet checks. Nothing new was found.", AgentTrailView.QuietText(items[2].Runs));
        // Inside a fold time still runs forward: it reads "from 17:48 to 18:48".
        Assert.Equal([2L, 3], items[2].Runs.Select(run => run.No));
    }

    [Fact]
    public void ARunOpenForReadingStandsOnItsOwnAndASearchFoldsNothing()
    {
        AgentTrailRun[] runs = [Run(1, quiet: true), Run(2, quiet: true), Run(3, quiet: true)];

        Assert.Equal([true, false, true], AgentTrailView.Items(runs, 102, fold: true).Select(item => item.Folded));
        Assert.Equal([false, false, false], AgentTrailView.Items(runs, null, fold: false).Select(item => item.Folded));
        Assert.Empty(AgentTrailView.Items([], null, fold: true));
    }

    [Fact]
    public void WorkHandedOnIsJoinedOnlyToTheRunRightBeforeIt()
    {
        // A helper usually ends before the run that asked it and so stands below it: only one that ended right after is joined.
        AgentTrailRun[] runs = [Run(1), Run(2, parent: 101), Run(3, parent: 101), Run(4, quiet: true), Run(5, parent: 104)];

        Assert.Equal([false, false, false, true, false], AgentTrailView.Items(runs, null, fold: true).Select(item => item.Joined));
    }

    [Theory]
    [InlineData("**Clean first.** The one defect was mine.\n\n- more", "Clean first. The one defect was mine.")]
    [InlineData("## Report\n\nAll flows hold.", "All flows hold.")]
    [InlineData("Nothing new. I read six files.", "I read six files.")]
    [InlineData("**Nothing new.**\n\nSix files read.", "Six files read.")]
    [InlineData("- First point\n- Second", "First point")]
    [InlineData("```\ncode\n```", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void AnEntryShowsTheFirstThingTheAnswerSays(string? answer, string? expected) => Assert.Equal(expected, AgentTrailView.Lead(answer));

    [Fact]
    public void ALongFirstPassageEndsWithAWholeSentence()
    {
        var sentence = "This is one sentence of the answer";
        var lead = AgentTrailView.Lead(string.Join(". ", Enumerable.Repeat(sentence, 30)) + ".")!;

        Assert.InRange(lead.Length, 200, 320);
        Assert.EndsWith(sentence + ".", lead, StringComparison.Ordinal);
        Assert.InRange(AgentTrailView.Lead(new string('x', 2_000))!.Length, 1, 320);
    }

    [Fact]
    public void ARunSaysWhyItRan()
    {
        var job = Job(5, 1, "refine-memory", Now);

        Assert.Equal(("on its own,", "refine-memory"), AgentTrailView.Reason(AgentSamples.Task(source: AgentTaskSources.Schedule) with { JobId = 5 }, [job], Clients));
        Assert.Equal(("woken by Waymark:", "Fix the drift."), AgentTrailView.Reason(AgentSamples.Task(prompt: "Fix the drift.", source: AgentTaskSources.Event), [], Clients));
        Assert.Equal(("for you:", "Look."), AgentTrailView.Reason(AgentSamples.Task(prompt: "Look."), [], Clients));
        Assert.Equal(("for Claude:", "Look."), AgentTrailView.Reason(AgentSamples.Task(prompt: "Look.", source: AgentTaskSources.Api, requestedBy: "wm_abc"), [], Clients));
        Assert.Equal(("for planner:", "Look."), AgentTrailView.Reason(AgentSamples.Task(prompt: "Look.", source: AgentTaskSources.Agent, requestedBy: "agent:planner"), [], Clients));
    }

    [Fact]
    public void ARunIsPlacedByWhenItEnded()
    {
        var at = new DateTimeOffset(new DateTime(2026, 12, 29, 19, 44, 0, DateTimeKind.Local));
        var task = Run(1, at: at).Task;

        Assert.Equal(("19:44", "29 Dec"), AgentTrailView.When(task));
        Assert.Contains(", ended ", AgentTrailView.WhenTitle(task), StringComparison.Ordinal);
        Assert.EndsWith("without starting", AgentTrailView.WhenTitle(task with { StartedUtc = null }), StringComparison.Ordinal);
        Assert.Equal("19:44", AgentTrailView.Span([Run(1, at: at)]));
        Assert.Equal("19:44\u201320:04", AgentTrailView.Span([Run(1, at: at), Run(2, at: at.AddMinutes(20))]));
    }

    [Fact]
    public void TheFactsCountTheLastStartOnlyAndTheChangesOfAll()
    {
        var rows = AgentsView.Transcript(
        [
            Step(1, AgentStepKind.Note, "Started with Fake fake-model; 3 tools."),
            Step(2, AgentStepKind.ToolCall, "{}", "file_write"),
            Step(3, AgentStepKind.ToolResult, "ok", "file_write"),
            Step(4, AgentStepKind.Note, "Started with Fake fake-model; 3 tools."),
            Step(5, AgentStepKind.ToolCall, "{}", "code_read"),
            Step(6, AgentStepKind.ToolResult, "no", "code_read", isError: true),
            Step(7, AgentStepKind.ToolCall, "{}", "code_grep"),
            Step(8, AgentStepKind.ToolResult, "no", "code_grep", isError: true),
        ]);
        var done = AgentSamples.Task(status: AgentTaskStatus.Succeeded);

        var facts = AgentTrailView.Facts(7, rows);

        Assert.Equal((2, 2, 2, "1 file change"), (facts.Calls, facts.Failed, facts.Cairn!.Stones, facts.Changes));
        Assert.Equal("All of its 2 calls failed, so read this one with care.", AgentTrailView.Care(done, rows));
        Assert.Equal("6 of its 8 calls failed, so read this one with care.", AgentTrailView.Care(done, 6, 8));
        Assert.Null(AgentTrailView.Care(done, 1, 8));
        Assert.Null(AgentTrailView.Care(AgentSamples.Task(status: AgentTaskStatus.Failed), 6, 8));
        Assert.Equal(AgentRunFacts.None, AgentTrailView.Facts(7, []));
    }

    // Noon by the clock of the computer that runs the test, so its hours before are the same day.
    private static readonly DateTimeOffset Noon = new(new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Local));

    [Fact]
    public void TheLineLeadsToTheReportOfARunOrToTheRunItself()
    {
        AgentTrailRun[] runs = [Run(1, at: Noon.AddHours(-9)), Run(2, at: Noon.AddHours(-5)), Run(3, quiet: true, at: Noon.AddHours(-5).AddMinutes(5)), Run(4, at: Noon.AddMinutes(-30), status: AgentTaskStatus.Failed)];

        var line = AgentTrailView.Line(runs, new Dictionary<long, AgentRunFacts>(), new Dictionary<long, long> { [102] = 7 }, Noon);

        // All of it is today, so no day is named.
        Assert.All(line, stop => Assert.Equal(AgentTrailStopKind.Run, stop.Kind));
        Assert.Equal([0, 4, 1, 4], line.Select(stop => stop.Gap));
        Assert.Equal(("agents?view=trail&run=101", false, "MC"), (line[0].Href, line[0].Told, line[0].Sub));
        Assert.Equal(("agents#post-7", true), (line[1].Href, line[1].Told));
        Assert.EndsWith("Its report is below", line[1].Label, StringComparison.Ordinal);
        Assert.Equal((string.Empty, (string?)null), (line[2].Title, line[2].Sub));
        Assert.EndsWith(", nothing new", line[2].Label, StringComparison.Ordinal);
        Assert.True(line[3].Failed);
        Assert.EndsWith(", failed", line[3].Label, StringComparison.Ordinal);
        Assert.Empty(AgentTrailView.Line([], new Dictionary<long, AgentRunFacts>(), new Dictionary<long, long>(), Noon));
    }

    [Fact]
    public void TheLineNamesTheDayWhereAnotherBegins()
    {
        // The clock can go back between two runs: a day may be named twice, each time as a sign of its own.
        AgentTrailRun[] runs = [Run(1, at: Noon.AddDays(-1)), Run(2, at: Noon.AddHours(-1)), Run(3, at: Noon.AddDays(-1)), Run(4, at: Noon)];

        var days = AgentTrailView.Line(runs, new Dictionary<long, AgentRunFacts>(), new Dictionary<long, long>(), Noon).Where(stop => stop.Kind == AgentTrailStopKind.Day).ToList();

        Assert.Equal(["28 Dec", "Today", "28 Dec", "Today"], days.Select(stop => stop.Title));
        Assert.Equal(4, days.Select(stop => stop.TaskId).Distinct().Count());
    }

    [Fact]
    public void WhatWaitsInTheQueueComesBeforeTheJobs()
    {
        AgentTask[] queued = [AgentSamples.Task(id: 7, prompt: "Look."), AgentSamples.Task(id: 8, prompt: "Review.") with { Priority = 99 }];
        AgentJob[] jobs = [Job(1, 1, "late", Noon.AddHours(3)), Job(2, 1, "soon", Noon.AddMinutes(20)), Job(3, 1, "tomorrow", Noon.AddDays(1))];

        var ahead = AgentTrailView.Ahead(queued, jobs, [Row(1, "curator")], task => task.Id == 7 ? "No provider key" : null, Noon);

        Assert.Equal(["task-8", "task-7", "job-2", "job-1", "job-3"], ahead.Select(turn => turn.Key));
        Assert.Equal(("Review.", "in the queue", false), (ahead[0].What, ahead[0].When, ahead[0].Held));
        Assert.Equal(("No provider key", "waits", true), (ahead[1].What, ahead[1].When, ahead[1].Held));
        Assert.Equal(("curator", "soon, 12:20", "in 20 min", "agents/1/settings#agent-jobs"), (ahead[2].Agent, ahead[2].What, ahead[2].When, ahead[2].Href));
        Assert.StartsWith("tomorrow, 30 Dec", ahead[4].What, StringComparison.Ordinal);
        Assert.Empty(AgentTrailView.Ahead([], [], [], _ => null, Noon));
        // Alone in the queue, work that cannot start does not stand before what will.
        Assert.Equal(["job-2", "task-7", "job-1", "job-3"], AgentTrailView.Ahead([queued[0]], jobs, [Row(1, "curator")], _ => "No provider key", Noon).Select(turn => turn.Key));
    }

    [Theory]
    [InlineData(-5, "due now")]
    [InlineData(0, "due now")]
    [InlineData(20, "in a minute")]
    [InlineData(61, "in 2 min")]
    [InlineData(27 * 60, "in 27 min")]
    [InlineData(60 * 60, "in 1 h")]
    [InlineData((3 * 60 * 60) + (10 * 60), "in 3 h 10 min")]
    [InlineData(25 * 60 * 60, "in 1 day")]
    [InlineData(50 * 60 * 60, "in 2 days")]
    public void HowFarOffSomethingIsHasNoSeconds(int seconds, string text) => Assert.Equal(text, AgentTrailView.In(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void OnlyJobsThatWillRunComeNext()
    {
        var next = AgentTrailView.NextJobs(
            [Job(1, 1, "off", Now.AddMinutes(1), enabled: false), Job(2, 2, "of an agent that is off", Now.AddMinutes(1)), Job(3, 1, "never", null), Job(4, 1, "nightly", Now.AddMinutes(25))],
            [Row(1, "curator"), Row(2, "sleeper", enabled: false)]);

        Assert.Equal("nightly", Assert.Single(next).Job.Settings.Name);
        Assert.Equal("nightly walks next, in 25 min.", AgentTrailView.NextText(next, Now));
        Assert.Null(AgentTrailView.NextText([], Now));
    }

    [Fact]
    public void TheAddressesOfTheTrailKeepItsFilter()
    {
        Assert.Equal("agents?view=trail", AgentSections.TrailHref());
        Assert.Equal("agents?view=trail&run=612", AgentSections.TrailHref(612));
        Assert.Equal("agents?view=trail&run=612&who=3&failed=true", AgentSections.TrailHref(612, 3, true));
        Assert.Equal("agents?view=team", AgentSections.Team);
        Assert.Equal("run-612", AgentSections.RunId(612));
    }

    [Fact]
    public void ThereAreWordsForItsCallsAndItsFoot()
    {
        Assert.Equal("no calls", AgentTrailView.CallsText(AgentSamples.Task()));
        Assert.Equal("24 calls", AgentTrailView.CallsText(AgentSamples.Task() with { ToolCalls = 24 }));
        Assert.StartsWith("One turn of a conversation", AgentTrailView.FootText(AgentSamples.Task() with { ThreadId = 3 }), StringComparison.Ordinal);
    }
}
