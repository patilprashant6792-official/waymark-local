using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;
using Waymark.Tests.Agents;

namespace Waymark.Tests.Ui;

/// <summary>How an agent's work reads: a reply in pieces, folded calls, titles, names, the list, the search and the cards.</summary>
public sealed class AgentChatViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, string> Clients = new() { ["wm_abc"] = "Claude" };

    private static AgentTask Done(string summary) => AgentSamples.Task(status: AgentTaskStatus.Succeeded) with { Summary = summary };

    private static TranscriptRow Row(TranscriptKind kind, string text) => new(kind, text, null, null, kind == TranscriptKind.Error, Now);

    private static TranscriptRow Call(string tool, bool error = false, bool back = true, int seconds = 1) =>
        new(TranscriptKind.Call, "{}", tool, back ? "ok" : null, error, Now, Took: back ? TimeSpan.FromSeconds(seconds) : null);

    private static AgentOverviewRow Overview(int queued = 0, int running = 0, string? waiting = null, bool enabled = true, AgentTaskStatus? last = null, DateTimeOffset? at = null, BuiltInAgentInfo? builtIn = null) =>
        new(AgentSamples.Definition(settings: AgentSamples.Settings(enabled: enabled)) with { BuiltIn = builtIn }, new AgentTaskSummary(1, queued, running, last, at, 0), waiting);

    [Fact]
    public void AReplyIsWordsAndRunsOfCallsInOrder()
    {
        var parts = AgentChatView.Parts(
            Done("Six places."),
            [
                Row(TranscriptKind.Note, "Started with Fake fake-model; 3 tools; every workspace; approvals: auto."),
                Row(TranscriptKind.Note, "Conversation 3, turn 2; 4 earlier messages."),
                Row(TranscriptKind.Note, "The conversation grew long: its older part is now a summary."),
                Call("code_grep"),
                Call("code_read"),
                Row(TranscriptKind.Said, "Now the tests."),
                Call("code_read"),
                Row(TranscriptKind.Said, "Six places."),
            ]);

        Assert.Equal([ChatPartKind.Note, ChatPartKind.Calls, ChatPartKind.Said, ChatPartKind.Calls, ChatPartKind.Said], parts.Select(part => part.Kind));
        Assert.StartsWith("The conversation grew long", parts[0].Text, StringComparison.Ordinal);
        Assert.Equal([2, 1], parts.Where(part => part.Kind == ChatPartKind.Calls).Select(part => part.Calls.Count));
        Assert.Equal("Six places.", parts[^1].Text);
    }

    [Fact]
    public void ALongAnswerIsShownWholeNotAsTheTranscriptCutIt()
    {
        var whole = new string('a', 5_000);

        var part = Assert.Single(AgentChatView.Parts(Done(whole), [Row(TranscriptKind.Said, whole[..4_000] + "…")]));

        Assert.Equal(whole, part.Text);
    }

    [Fact]
    public void ACutOffAnswerIsShownAsFarAsItWasWritten()
    {
        var written = new string('a', 5_000);
        var cut = AgentSamples.Task(status: AgentTaskStatus.Failed) with { Summary = written, EndReason = AgentEndReason.OutputLimit };

        var part = Assert.Single(AgentChatView.Parts(cut, [Row(TranscriptKind.Said, written[..4_000] + "…")]));

        Assert.Equal(written, part.Text);
    }

    [Theory]
    [InlineData(2, 2, "It knows everything above")]
    [InlineData(1, 2, "The last turn did not finish")]
    [InlineData(1, 3, "The last 2 turns did not finish")]
    [InlineData(0, 1, "No turn here finished")]
    [InlineData(0, 2, "No turn here finished")]
    public void TheHintSaysWhatTheAgentStillKnows(int savedTurn, int turns, string expected)
    {
        var talk = new AgentConversationView(
            5,
            new AgentThread(5, 1, null, null, turns, savedTurn, Now, Now),
            [.. Enumerable.Range(1, turns).Select(turn => AgentSamples.Task(id: turn, status: AgentTaskStatus.Failed) with { ThreadId = 5, ThreadTurn = turn, StartedUtc = Now })]);

        Assert.StartsWith(expected, AgentChatView.AskMoreHint(talk), StringComparison.Ordinal);
        // One withdrawn before it started had read nothing to lose.
        var withdrawn = talk with { Turns = [.. talk.Turns, AgentSamples.Task(id: 99, status: AgentTaskStatus.Cancelled) with { ThreadId = 5, ThreadTurn = turns + 1, StartedUtc = null }] };
        Assert.Equal(AgentChatView.AskMoreHint(talk), AgentChatView.AskMoreHint(withdrawn));
    }
    [Fact]
    public void AnAnswerThatIsNotTheLastThingSaidIsAdded()
    {
        var parts = AgentChatView.Parts(Done("Finished without a summary."), [Row(TranscriptKind.Said, "Looking.")]);

        Assert.Equal(["Looking.", "Finished without a summary."], parts.Select(part => part.Text));
    }

    [Fact]
    public void TheErrorATaskEndedWithIsLeftToTheFailureLineOthersStay()
    {
        var failed = AgentSamples.Task(status: AgentTaskStatus.Failed) with { Error = "The provider is down.", Summary = "Half." };

        var parts = AgentChatView.Parts(failed, [Row(TranscriptKind.Said, "Half."), Row(TranscriptKind.Error, "Something else."), Row(TranscriptKind.Error, "The provider is down.")]);

        Assert.Equal(["Half.", "Something else."], parts.Select(part => part.Text));
        Assert.Empty(AgentChatView.Parts(AgentSamples.Task(status: AgentTaskStatus.Queued), []));
    }

    [Fact]
    public void AFoldedLineSaysWhatTheCallsDid()
    {
        Assert.Equal("Searched the code 3 times, read code twice, wrote to memory", AgentChatView.CallsLabel([Call("code_grep"), Call("code_read"), Call("code_search"), Call("code_grep"), Call("code_method"), Call("memory_save")]));
        Assert.Equal("Ran commands, changed files, looked up packages and more", AgentChatView.CallsLabel([Call("cmd_shell"), Call("file_write"), Call("pkg_find"), Call("agents")]));
        Assert.Equal("Looked in memory", AgentChatView.CallsLabel([Call("memory_recall")]));
        Assert.Equal("Read the guide, used mystery, used a tool", AgentChatView.CallsLabel([Call("waymark_guide"), Call("mystery"), Call(string.Empty)]));
        Assert.Equal(string.Empty, AgentChatView.CallsLabel([]));
    }

    [Fact]
    public void AFoldedLineCountsTimeAndFailures()
    {
        Assert.Equal("1 call · 2 s", AgentChatView.CallsMeta([Call("code_read", seconds: 2)]));
        Assert.Equal("3 calls · 1 failed · 1 min 3 s", AgentChatView.CallsMeta([Call("code_read", seconds: 60), Call("code_read", error: true), Call("code_read", seconds: 2)]));
        Assert.Equal("2 calls · working", AgentChatView.CallsMeta([Call("code_read"), Call("code_grep", back: false)]));
    }

    [Fact]
    public void ACallOfAFinishedTaskThatNeverCameBackIsStopped()
    {
        var cancelled = AgentSamples.Task(status: AgentTaskStatus.Cancelled);
        var one = Assert.Single(AgentChatView.Parts(cancelled, [Call("file_write", back: false)])).Calls;
        var two = Assert.Single(AgentChatView.Parts(cancelled, [Call("code_read"), Call("file_write", back: false)])).Calls;

        Assert.Equal(("Stopped before its call came back", "1 call · 1 stopped"), (AgentChatView.CallsLabel(one), AgentChatView.CallsMeta(one)));
        Assert.Equal(("Read code", "2 calls · 1 stopped · 1 s"), (AgentChatView.CallsLabel(two), AgentChatView.CallsMeta(two)));
        Assert.Equal(("done", "stopped"), AgentChatView.CallState(one[0], true));

        var running = Assert.Single(AgentChatView.Parts(AgentSamples.Task(), [Call("file_write", back: false)])).Calls;
        Assert.Equal("1 call · working", AgentChatView.CallsMeta(running));
        Assert.Equal(("processing", "waits for you"), AgentChatView.CallState(running[0], true));
        Assert.Equal(("processing", "running"), AgentChatView.CallState(running[0], false));
        Assert.Equal(("failed", "failed"), AgentChatView.CallState(Call("code_read", error: true), false));
        Assert.Equal(("done", null), AgentChatView.CallState(Call("code_read"), false));
    }

    [Fact]
    public void QuickCallsAreTimedInMilliseconds()
    {
        Assert.Equal("1 call · 60 ms", AgentChatView.CallsMeta([Call("code_read") with { Took = TimeSpan.FromMilliseconds(60) }]));
        Assert.Equal("1 call · 1 ms", AgentChatView.CallsMeta([Call("code_read") with { Took = TimeSpan.Zero }]));
    }

    [Theory]
    [InlineData("Where must I change?", "Where must I change?")]
    [InlineData("\n\n  ## Task: map it\nmore", "Task: map it")]
    [InlineData("- first\n- second", "first")]
    [InlineData("  \n ", "(no text)")]
    [InlineData("###\nreal", "real")]
    public void ATitleIsTheFirstLineThatSaysSomething(string prompt, string expected) => Assert.Equal(expected, AgentChatView.Title(prompt));

    [Fact]
    public void ALongTitleIsCut() => Assert.Equal(AgentChatView.TitleChars, AgentChatView.Title(new string('x', 500)).Length);

    [Theory]
    [InlineData(AgentTaskSources.Manual, null, "You")]
    [InlineData(AgentTaskSources.Manual, "wm_abc", "You")]
    [InlineData(AgentTaskSources.Schedule, null, "A job")]
    [InlineData(AgentTaskSources.Event, null, "Waymark")]
    [InlineData(AgentTaskSources.Agent, "agent:planner", "planner")]
    [InlineData(AgentTaskSources.Agent, null, "Another agent")]
    [InlineData(AgentTaskSources.Api, "wm_abc", "Claude")]
    [InlineData(AgentTaskSources.Api, "wm_gone", "An AI app")]
    [InlineData(AgentTaskSources.Api, "stdio:claude-code", "claude-code")]
    [InlineData(AgentTaskSources.Api, "claude-code", "claude-code")]
    [InlineData(AgentTaskSources.Api, null, "An AI app")]
    public void WhoAskedHasAName(string source, string? requestedBy, string expected) =>
        Assert.Equal(expected, AgentChatView.AskerName(source, requestedBy, Clients));

    [Fact]
    public void TheOwnerIsNamedLastAndEveryoneOnce()
    {
        var you = new AgentAsker(AgentTaskSources.Manual, null);
        var claude = new AgentAsker(AgentTaskSources.Api, "wm_abc");
        var planner = new AgentAsker(AgentTaskSources.Agent, "agent:planner");

        Assert.Equal("You", AgentChatView.People([you], Clients));
        Assert.Equal("Claude and you", AgentChatView.People([you, claude, you], Clients));
        Assert.Equal("planner, Claude and you", AgentChatView.People([planner, you, claude], Clients));
        Assert.Equal(string.Empty, AgentChatView.People([], Clients));
    }

    [Fact]
    public void TheListAndTheOpenTaskAgreeOnTheKey()
    {
        var turn = AgentSamples.Task(id: 9) with { ThreadId = 3, ThreadTurn = 2 };
        var run = AgentSamples.Task(id: 10, source: AgentTaskSources.Schedule) with { JobId = 5 };
        var woken = AgentSamples.Task(id: 11, source: AgentTaskSources.Event);
        var asked = AgentSamples.Task(id: 12);
        var talk = new AgentConversationSummary(3, "Q", 2, [], 9, AgentTaskStatus.Running, Now, true);

        Assert.Equal(AgentChatView.KeyOf(turn), AgentChatView.Row(1, talk, Clients).Key);
        Assert.Equal(AgentChatView.KeyOf(run), AgentChatView.Row(1, new AgentRoutine(AgentTaskSources.Schedule, 5, 1, 0, 10, AgentTaskStatus.Succeeded, Now), []).Key);
        Assert.Equal(AgentChatView.KeyOf(woken), AgentChatView.Row(1, new AgentRoutine(AgentTaskSources.Event, null, 1, 0, 11, AgentTaskStatus.Succeeded, Now), []).Key);
        Assert.Equal(AgentChatView.KeyOf(asked), AgentChatView.Row(asked, Clients).Key);
        Assert.Equal(4, new[] { turn, run, woken, asked }.Select(AgentChatView.KeyOf).Distinct().Count());
    }

    [Fact]
    public void ALineOfTheListSaysWhoHowMuchAndWhereItOpens()
    {
        var talk = new AgentConversationSummary(3, "Where?", 4, [new AgentAsker(AgentTaskSources.Api, "wm_abc")], 9, AgentTaskStatus.Running, Now, false);
        var row = AgentChatView.Row(7, talk, Clients);
        Assert.Equal(("Where?", "Claude · 4 questions · to read only", "agents/7?chat=3", true), (row.Title, row.Sub, row.Href, row.Live));
        Assert.Equal((3L, (long?)null), (row.ThreadId, row.TaskId));
        Assert.Equal("Claude · 1 question", AgentChatView.Row(7, talk with { Turns = 1, Kept = true }, Clients).Sub);

        var job = new AgentJob(5, 7, AgentSamples.Job(name: "nightly"), null, null, Now, Now, "test");
        var routine = new AgentRoutine(AgentTaskSources.Schedule, 5, 3, 1, 22, AgentTaskStatus.Failed, Now);
        var own = AgentChatView.Row(7, routine, [job]);
        Assert.Equal(("nightly", "3 runs today, 1 failed", "agents/7?task=22", StatusState.Failed), (own.Title, own.Sub, own.Href, own.State));
        Assert.Equal(("A deleted job", "no run today"), (AgentChatView.Row(7, routine with { JobId = 6 }, [job]).Title, AgentChatView.Row(7, routine with { Today = 0, FailedToday = 0 }, [job]).Sub));
        Assert.Equal(("Woken by Waymark", "1 run today"), (AgentChatView.Row(7, routine with { Source = AgentTaskSources.Event, JobId = null, Today = 1, FailedToday = 0 }, [job]).Title, AgentChatView.Row(7, routine with { Today = 1, FailedToday = 0 }, [job]).Sub));

        Assert.Equal("You · Shop", AgentChatView.Row(AgentSamples.Task(), Clients).Sub);
        Assert.Equal("You", AgentChatView.Row(AgentSamples.Task(workspace: null), Clients).Sub);

        // The run whose stones stand beside the line: the newest one.
        Assert.Equal((9L, 22L, 7L), (row.LastTaskId, own.LastTaskId, AgentChatView.Row(AgentSamples.Task(), Clients).LastTaskId));
    }

    [Fact]
    public void TheNewestThingOfTheAgentsKindOpensFirst()
    {
        AgentWorkRow Of(string key) => new(key, key, key, key, StatusState.Healthy, "Done", false, Now, null, null, 1);
        var (talk, asked, own) = (Of("talk"), Of("asked"), Of("own"));

        Assert.Equal("talk", AgentChatView.First(AgentKind.Conversation, [talk], [asked], [own])!.Key);
        Assert.Equal("asked", AgentChatView.First(AgentKind.Task, [talk], [asked], [own])!.Key);
        Assert.Equal("own", AgentChatView.First(AgentKind.Conversation, [], [], [own])!.Key);
        Assert.Equal("talk", AgentChatView.First(AgentKind.Task, [talk], [], [])!.Key);
        Assert.Null(AgentChatView.First(AgentKind.Task, [], [], []));
    }

    [Fact]
    public void ASearchShowsOneLinePerConversation()
    {
        var hits = AgentChatView.Hits(
            [AgentSamples.Task(id: 9, prompt: "The loan again") with { ThreadId = 3 }, AgentSamples.Task(id: 8, prompt: "The loan") with { ThreadId = 3 }, AgentSamples.Task(id: 3, prompt: "Loans")], "loan");

        Assert.Equal([(9L, "agents/1?task=9"), (3L, "agents/1?task=3")], hits.Select(hit => (hit.TaskId, hit.Href)));
        Assert.Equal(("The loan again", "memory-curator"), (hits[0].Title, hits[0].Agent));
    }

    [Fact]
    public void AListCountedInTasksShowsEachTurn()
    {
        AgentTask[] failed = [AgentSamples.Task(id: 9) with { ThreadId = 3 }, AgentSamples.Task(id: 8) with { ThreadId = 3 }, AgentSamples.Task(id: 3)];

        Assert.Equal(failed.Length, AgentChatView.Hits(failed, null, everyTurn: true).Count);
    }

    [Fact]
    public void TheExcerptIsAroundTheMatch()
    {
        var task = AgentSamples.Task(prompt: "Where?") with { Summary = new string('a', 300) + "\nthe LOAN flow", Error = "Boom." };

        var excerpt = AgentChatView.Excerpt(task, "loan");

        Assert.StartsWith("…", excerpt, StringComparison.Ordinal);
        Assert.EndsWith("the LOAN flow", excerpt, StringComparison.Ordinal);
        Assert.Equal("Where?", AgentChatView.Excerpt(task, "where"));
        Assert.Equal("Boom.", AgentChatView.Excerpt(task, null));
        Assert.Equal("Boom.", AgentChatView.Excerpt(task, "not there"));
    }

    [Fact]
    public void TheCardsMatchOnEveryWordOfNameOrDescription()
    {
        var curator = new AgentOverviewRow(AgentSamples.Definition(1, AgentSamples.Settings(name: "memory-curator")), new AgentTaskSummary(1, 0, 0, null, null, 0), null);
        var fixer = new AgentOverviewRow(AgentSamples.Definition(2, AgentSamples.Settings(name: "small-fixer") with { Description = "Fixes bugs." }), new AgentTaskSummary(2, 0, 0, null, null, 0), null);

        Assert.Equal(2, AgentChatView.Matching([curator, fixer], " ").Count);
        Assert.Equal("small-fixer", Assert.Single(AgentChatView.Matching([curator, fixer], "BUGS small")).Agent.Name);
        Assert.Empty(AgentChatView.Matching([curator, fixer], "bugs memory"));
    }

    [Fact]
    public void ACardSaysTheOneThingThatMattersMost()
    {
        var now = new AgentNow(1, 7, "Map the loans.\nAll.", "code_read", "Read Loans.cs");

        Assert.Equal(new AgentCardLine(StatusState.Attention, "Needs you: answer it in the bell"), AgentChatView.Card(Overview(running: 1), now, 1, Now));
        Assert.Equal(new AgentCardLine(StatusState.Working, "Working: Read Loans.cs", true), AgentChatView.Card(Overview(running: 1), now, 0, Now));
        Assert.Equal("Working: Map the loans.", AgentChatView.Card(Overview(running: 1), now with { Intent = null }, 0, Now).Text);
        Assert.Equal("Working: on a task", AgentChatView.Card(Overview(running: 1), null, 0, Now).Text);
        Assert.Equal(new AgentCardLine(StatusState.Off, "Off"), AgentChatView.Card(Overview(enabled: false, waiting: "off"), null, 0, Now));
        Assert.Equal("Off: 1 task waits", AgentChatView.Card(Overview(enabled: false, queued: 1), null, 0, Now).Text);
        Assert.Equal("Off: 2 tasks wait", AgentChatView.Card(Overview(enabled: false, queued: 2), null, 0, Now).Text);
        Assert.Equal("Retired by Waymark", AgentChatView.Card(Overview(enabled: false, builtIn: new BuiltInAgentInfo("wm-x", 1, true)), null, 0, Now).Text);
        Assert.Equal(new AgentCardLine(StatusState.Attention, "No key."), AgentChatView.Card(Overview(queued: 1, waiting: "No key."), null, 0, Now));
        Assert.Equal("1 task queued", AgentChatView.Card(Overview(queued: 1), null, 0, Now).Text);
        Assert.Equal("3 tasks queued", AgentChatView.Card(Overview(queued: 3), null, 0, Now).Text);
        Assert.Equal(new AgentCardLine(StatusState.Attention, "Budget spent until 05:30", Detail: "The whole reason."), AgentChatView.Card(Overview(waiting: "The whole reason.") with { Brief = "Budget spent until 05:30" }, null, 0, Now));
        Assert.Equal("Ready, nothing asked yet", AgentChatView.Card(Overview(), null, 0, Now).Text);
        Assert.Equal(new AgentCardLine(StatusState.Healthy, "Idle, last worked 4 min ago"), AgentChatView.Card(Overview(last: AgentTaskStatus.Succeeded, at: Now.AddMinutes(-4)), null, 0, Now));
        Assert.Equal(new AgentCardLine(StatusState.Failed, "Last run failed 4 min ago"), AgentChatView.Card(Overview(last: AgentTaskStatus.Failed, at: Now.AddMinutes(-4)), null, 0, Now));
    }

    [Theory]
    [InlineData("wm-cartographer", "CA")]
    [InlineData("wm-memory-steward", "MS")]
    [InlineData("planner", "PL")]
    [InlineData("wm", "WM")]
    [InlineData("tmp-qa-read", "QR")]
    [InlineData("tmp-scan", "SC")]
    [InlineData("x", "X")]
    [InlineData("", "?")]
    public void TwoLettersStandForAnAgent(string name, string expected) => Assert.Equal(expected, AgentChatView.Initials(name));

    [Fact]
    public void TheFiguresOfAReplyLeaveOutWhatItHasNot()
    {
        var task = AgentSamples.Task(status: AgentTaskStatus.Succeeded) with { StartedUtc = Now.AddSeconds(-12), FinishedUtc = Now, ToolCalls = 1, Usage = new AgentUsage(1_000, 500, 0, 0) };

        Assert.Equal("12 s · 1 call · 1.5k tokens", AgentChatView.TurnMeta(task, Now));
        Assert.Equal("12 s · 4 calls", AgentChatView.TurnMeta(task with { ToolCalls = 4, Usage = AgentUsage.Zero }, Now));
        Assert.Equal(string.Empty, AgentChatView.TurnMeta(task with { StartedUtc = null, ToolCalls = 0, Usage = AgentUsage.Zero }, Now));
    }

    [Fact]
    public void TheTokensOfAReplyAreTheOnesTheBudgetCounts()
    {
        var task = AgentSamples.Task(status: AgentTaskStatus.Succeeded) with { StartedUtc = null, Usage = new AgentUsage(1_000, 500, 150_000, 500), Model = "m" };

        Assert.Equal("2k tokens", AgentChatView.TurnMeta(task, Now));
        Assert.Equal("m. 150k more tokens were read from the cache; they do not count against the budget.", AgentChatView.TurnTitle(task));
        Assert.Equal("m", AgentChatView.TurnTitle(task with { Usage = AgentUsage.Zero }));
        Assert.Null(AgentChatView.TurnTitle(task with { Usage = AgentUsage.Zero, Model = null }));
    }

    [Theory]
    [InlineData(AgentEndReason.CancelledByOwner, "Cancelled by the owner.", null)]
    [InlineData(AgentEndReason.CancelledByOwner, "Cancelled before it started.", "It had not started.")]
    [InlineData(AgentEndReason.CancelledByCaller, "Cancelled by whoever asked for it.", null)]
    [InlineData(AgentEndReason.CancelledByCaller, "Cancelled before it started.", "It had not started.")]
    [InlineData(AgentEndReason.CancelledWithParent, "Cancelled with the task that handed it on.", null)]
    [InlineData(AgentEndReason.TurnLimit, "Reached the limit.", "Reached the limit.")]
    [InlineData(null, null, null)]
    public void TheReasonUnderAHeadlineNeverRepeatsIt(AgentEndReason? reason, string? error, string? expected) =>
        Assert.Equal(expected, AgentChatView.FailureText(AgentSamples.Task(status: AgentTaskStatus.Cancelled) with { EndReason = reason, Error = error }));

    [Fact]
    public void ASingleRunThatFailedIsNotSaidToHaveDoneIt()
    {
        Assert.Contains("did this", AgentChatView.SingleRunText(Done("Ok.")), StringComparison.Ordinal);
        Assert.DoesNotContain("did this", AgentChatView.SingleRunText(AgentSamples.Task(status: AgentTaskStatus.Failed)), StringComparison.Ordinal);
    }

    [Fact]
    public void AConversationShowsOnlyUnderItsOwnAgent()
    {
        var thread = new AgentThread(3, 1, "Shop", null, 1, 1, Now, Now);
        var talk = new AgentConversationView(3, thread, [AgentSamples.Task()]);

        Assert.Same(talk, AgentChatView.OwnTalk(talk, 1));
        Assert.Null(AgentChatView.OwnTalk(talk, 5));
        // Expired: only its turns still say whose it is.
        Assert.Null(AgentChatView.OwnTalk(talk with { Thread = null }, 5));
        Assert.Null(AgentChatView.OwnTalk(null, 1));
    }

    [Theory]
    [InlineData("%", 0, null, true)] // one letter searches the agents only
    [InlineData("%", 1, null, false)]
    [InlineData("zq", 0, null, false)] // the work is still being searched
    [InlineData("zq", 0, 0, true)]
    [InlineData("zq", 0, 2, false)]
    [InlineData(" ", 0, null, false)]
    public void ASearchThatFindsNothingSaysSo(string query, int agents, int? hits, bool nothing)
    {
        var found = hits is { } count ? AgentChatView.Hits([.. Enumerable.Range(1, count).Select(id => AgentSamples.Task(id: id))], null) : null;

        Assert.Equal(nothing, AgentChatView.NothingFound(query, agents, found));
    }

    [Fact]
    public void AHalfTypedQuestionStaysWithItsConversation()
    {
        var drafts = new AgentDrafts();
        drafts.Of(5, 3).Text = "half a";

        Assert.Equal("half a", drafts.Of(5, 3).Text);
        Assert.Equal(string.Empty, drafts.Of(5, 4).Text);
        Assert.Equal(string.Empty, drafts.Of(5, null).Text);
        Assert.Equal(string.Empty, drafts.Of(6, 3).Text);
    }

    [Fact]
    public void AWorkspaceIsPickedOnlyWhenThereIsNoChoiceToMake()
    {
        var steward = AgentSamples.Definition() with { BuiltIn = new BuiltInAgentInfo("wm-x", 1, false) };
        var everywhere = AgentSamples.Definition();
        var shopOnly = AgentSamples.Definition(settings: AgentSamples.Settings(workspaces: ["Shop"]));

        Assert.Equal("Api", AgentChatView.FirstWorkspace(steward, ["Api", "Shop"]));
        Assert.Equal(string.Empty, AgentChatView.FirstWorkspace(steward, []));
        Assert.Equal(string.Empty, AgentChatView.FirstWorkspace(everywhere, ["Shop"]));
        Assert.Equal("Shop", AgentChatView.FirstWorkspace(shopOnly, ["Shop"]));
    }

    [Fact]
    public void AFamilyOfToolsGoesOnAndOffAsAWhole()
    {
        var family = new[] { AgentSamples.Tool("code_read"), AgentSamples.Tool("code_grep") };
        var selected = new HashSet<string> { "code_read", "memory_save" };

        AgentChatView.ToggleFamily(selected, family);
        Assert.Equal(["code_grep", "code_read", "memory_save"], selected.Order());

        AgentChatView.ToggleFamily(selected, family);
        Assert.Equal(["memory_save"], selected);
    }
}
