using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Settings;
using Waymark.Host.Agents;
using Waymark.Host.Agents.Wall;
using Waymark.Host.Edge;
using Waymark.Host.Notifications;
using Waymark.Tests.Notifications;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents.Wall;

/// <summary>The people around the wall: agents that report, the one that sorts, the owner, and what Waymark does by itself.</summary>
public sealed class WallWorkTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAgentHearsAtOnceWhatTheOwnerSaidBefore()
    {
        await using var h = await HarnessAsync();
        var (question, agent) = await QuestionAsync(h, "Pick a name.");
        Assert.Contains($"question {question}", await AskAsync(h, await GrantAsync(h, agent), "Pick a name."), StringComparison.Ordinal);
        await h.Wall.AnswerWithoutWorkAsync(question, "Shop.", DateTimeOffset.UtcNow, _ct);

        Assert.Contains("The owner settled this before: Shop.", await AskAsync(h, await GrantAsync(h, agent), "Pick a name."), StringComparison.Ordinal);
        var list = await h.WallIntake().OpenAsync(await GrantAsync(h, agent), null, _ct);
        Assert.Contains("Nothing waits", list, StringComparison.Ordinal);
        Assert.Contains("Pick a name. → Shop.", list, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatDoesNotFitIsSaidAndNotStored()
    {
        await using var h = await HarnessAsync();
        var grant = await GrantAsync(h, await h.AgentAsync(_ct));
        var intake = h.WallIntake();

        await Assert.ThrowsAsync<ArgumentException>(() => AskAsync(h, grant, "  "));
        await Assert.ThrowsAsync<ArgumentException>(() => AskAsync(h, grant, new string('x', 1_001)));
        await Assert.ThrowsAsync<ArgumentException>(() => intake.AskAsync(grant, "Pick.", null, null, false, ["1", "2", "3", "4", "5"], null, null, _ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => intake.AskAsync(grant, "Pick.", null, 99, false, null, null, null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => intake.PostAsync(grant, "done", null, "x", null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => intake.PostAsync(grant, "boast", "Did it", null, null, _ct));
        await Assert.ThrowsAsync<ArgumentException>(() => intake.PostAsync(grant, "done", new string('x', 161), null, null, _ct));
        await Assert.ThrowsAsync<AgentRefusedException>(() => AskAsync(h, null, "Pick a name."));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => intake.AskAsync(grant with { Workspaces = null }, "Pick.", "Nowhere", null, false, null, null, null, _ct));

        Assert.Equal(0, await h.Db.CountAsync("wall_asks", _ct) + await h.Db.CountAsync("wall_posts", _ct));
    }

    [Fact]
    public async Task ARunMaySayOnlySoMuch()
    {
        await using var h = await HarnessAsync();
        var grant = await GrantAsync(h, await h.AgentAsync(_ct));
        for (var i = 0; i < WallRules.MaxAsksPerRun; i++)
        {
            await AskAsync(h, grant, $"Question {i}?");
        }

        await Assert.ThrowsAsync<AgentRefusedException>(() => AskAsync(h, grant, "One more?"));
        // Putting one right is not one more.
        var last = (await h.Wall.WaitingAsync(50, _ct)).Asks[^1].Id;
        await h.WallIntake().AskAsync(grant, "Question ten, better said?", null, null, false, null, null, last, _ct);
        Assert.Equal(WallRules.MaxAsksPerRun, await h.Wall.CountWaitingAsync(_ct));

        await h.WallIntake().PostAsync(grant, "found", "One", null, null, _ct);
        await h.WallIntake().PostAsync(grant, "done", "Two", null, null, _ct);
        await Assert.ThrowsAsync<AgentRefusedException>(() => h.WallIntake().PostAsync(grant, "done", "Three", null, null, _ct));
    }

    [Fact]
    public async Task TheHeraldSortsWhatWaitsAndNobodyElseMay()
    {
        await using var h = await HarnessAsync();
        var agent = await h.AgentAsync(_ct);
        await AskAsync(h, await GrantAsync(h, agent), "May I delete note 12?");
        await AskAsync(h, await GrantAsync(h, agent), "Can note 12 go?");
        await AskAsync(h, await GrantAsync(h, agent), "No open questions.");
        await h.WallIntake().PostAsync(await GrantAsync(h, agent, end: true), "done", "Refreshed 3 flows", "Login, search, pay.", null, _ct);
        await h.WallService().SaveHouseRulesAsync("Never post about flows.", _ct);
        var herald = Grant(9, WallRules.HeraldName, 1);
        var desk = h.WallDesk();
        await Assert.ThrowsAsync<AgentRefusedException>(() => desk.ReviewAsync(Grant(1, "memory-curator", 1), _ct));
        await Assert.ThrowsAsync<AgentRefusedException>(() => desk.DecideAsync(null, [new WallDecision("a1", "new")], _ct));

        var review = await desk.ReviewAsync(herald, _ct);
        Assert.Contains("Never post about flows.", review, StringComparison.Ordinal);
        Assert.Contains("a1 from memory-curator: May I delete note 12?", review, StringComparison.Ordinal);
        Assert.Contains("Refreshed 3 flows", review, StringComparison.Ordinal);

        // The one it is the same as is named by its ask, and decided in the same call.
        var told = await desk.DecideAsync(
            herald,
            [new("a2", "same", ["a1"]), new("a1", "new"), new("a3", "not_a_question"), new("p1", "hold", Reason: "routine"), new("p9", "publish"), new("x", "new"), new("a3", "shrug", Reason: "?")],
            _ct);

        Assert.Contains("a1: done, it is q1", told, StringComparison.Ordinal);
        Assert.Contains("a2: done", told, StringComparison.Ordinal);
        Assert.Contains("a3: not_a_question needs a reason", told, StringComparison.Ordinal);
        Assert.Contains("p1: done", told, StringComparison.Ordinal);
        Assert.Contains("p9: Report 9 does not wait", told, StringComparison.Ordinal);
        Assert.Contains("'x' is no item", told, StringComparison.Ordinal);
        Assert.Contains("'shrug' is no verdict", told, StringComparison.Ordinal);
        Assert.EndsWith("1 still wait: call wall_review.", told, StringComparison.Ordinal);
        Assert.Equal(2, (await h.Wall.GetQuestionAsync(1, _ct))!.TimesAsked);

        Assert.Contains("q1 (asked 2×): May I delete note 12?", await desk.ReviewAsync(herald, _ct), StringComparison.Ordinal);
        Assert.EndsWith("You are done.", await desk.DecideAsync(herald, [new("A3", "Not_a_question", Reason: "asks nothing")], _ct), StringComparison.Ordinal);
        Assert.Contains("You are done", await desk.ReviewAsync(herald, _ct), StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => desk.DecideAsync(herald, [], _ct));
    }

    [Fact]
    public async Task AnAnswerBecomesWorkForTheOneThatAskedLastWithItsOwnWords()
    {
        await using var h = await HarnessAsync();
        var (question, first) = await QuestionAsync(h, "Pick a name.");
        var second = await h.AgentAsync(_ct, AgentSamples.Settings("second"));
        await h.WallIntake(new StepClock(DateTimeOffset.UtcNow.AddMinutes(1))).AskAsync(await GrantAsync(h, second), "What should it be called?", null, question, false, null, null, null, _ct);

        var outcome = await h.WallService().AnswerAsync(question, "  Call it Shop. ", true, _ct);

        Assert.True(outcome.Taken, outcome.Message);
        Assert.Equal(("second", "Shop", AgentPriorities.Owner), (outcome.Task!.AgentName, outcome.Task.Workspace, outcome.Task.Priority));
        Assert.Contains("What should it be called?", outcome.Task.Prompt, StringComparison.Ordinal);
        Assert.Contains("The owner read it as:\nPick a name.", outcome.Task.Prompt, StringComparison.Ordinal);
        Assert.Contains("The owner answers:\nCall it Shop.\n", outcome.Task.Prompt, StringComparison.Ordinal);
        Assert.Contains(h.Audit.Entries, entry => entry.Action == "wall.question.answered");
        Assert.NotEqual(first.Id, second.Id);

        var again = await h.WallService().AnswerAsync(question, "Store.", true, _ct);
        Assert.Equal((true, outcome.Task.Id), (again.Taken, again.Task!.Id));
    }

    [Fact]
    public async Task TheStewardIsHandedTheDecisionUnlessTheOwnerSaysNot()
    {
        await using var h = await HarnessAsync();
        await h.Workspaces.SetWaymarkAgentsAsync(1, true, _ct);
        await BuiltInAsync(h, WallService.StewardName);
        var (one, _) = await QuestionAsync(h, "Pick a name.");
        Assert.True(await h.WallService().CanRememberAsync(_ct));

        await h.WallService().AnswerAsync(one, "Shop.", true, _ct);
        var brief = Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(OpenOnly: true), _ct), task => task.AgentName == WallService.StewardName);
        Assert.Contains("Question: Pick a name.\nThe owner's answer: Shop.", brief.Prompt, StringComparison.Ordinal);

        await AskAsync(h, await GrantAsync(h, (await h.Agents.GetByNameAsync("memory-curator", _ct))!), "Say when.");
        await h.Wall.FallBackAsync(DateTimeOffset.UtcNow, false, DateTimeOffset.UtcNow, _ct);
        await h.WallService().AnswerAsync(2, "Now.", false, _ct);
        Assert.Single(await h.Tasks.ListAsync(new AgentTaskQuery(OpenOnly: true), _ct), task => task.AgentName == WallService.StewardName);
    }

    [Fact]
    public async Task AnAnswerNobodyCanActOnIsKeptAndOneThatWaitsForASwitchIsRefused()
    {
        await using var h = await HarnessAsync();
        var (question, agent) = await QuestionAsync(h, "Pick a name.");
        await h.Agents.SetEnabledAsync(agent.Id, false, "test", T0, _ct);

        var off = await h.WallService().AnswerAsync(question, "Shop.", false, _ct);
        Assert.False(off.Taken);
        Assert.Contains("switched off", off.Message, StringComparison.Ordinal);

        await h.Agents.DeleteAsync(agent.Id, _ct);
        var kept = await h.WallService().AnswerAsync(question, "Shop.", false, _ct);
        Assert.Equal((true, (AgentTask?)null), (kept.Taken, kept.Task));
        Assert.Equal((WallQuestionStatus.Resolved, "Shop."), ((await h.Wall.GetQuestionAsync(question, _ct))!.Status, (await h.Wall.GetQuestionAsync(question, _ct))!.Answer));
        Assert.False((await h.WallService().AnswerAsync(question, "Store.", false, _ct)).Taken);
    }

    [Fact]
    public async Task AnAnswerThatDoesNotFitOrSaysNothingIsRefused()
    {
        await using var h = await HarnessAsync();
        var (question, _) = await QuestionAsync(h, "Pick a name.");
        var service = h.WallService();

        Assert.Contains("too long", (await service.AnswerAsync(question, new string('x', AgentRules.MaxPromptLength), false, _ct)).Message, StringComparison.Ordinal);
        Assert.False((await service.AnswerAsync(question, " \n ", false, _ct)).Taken);
        Assert.False((await service.AnswerAsync(999, "Shop.", false, _ct)).Taken);
        Assert.Empty(await h.Tasks.ListAsync(new AgentTaskQuery(OpenOnly: true), _ct));
    }

    [Fact]
    public async Task InAConversationTheAnswerIsItsNextTurnUnlessItIsClosed()
    {
        await using var h = await HarnessAsync(AgentSamples.TextTurn("Done.\n\nFor the owner\n- Pick a name."));
        var agent = await h.AgentAsync(_ct, AgentSamples.Settings() with { Kind = AgentKind.Conversation });
        await h.Queue.EnqueueAsync(new NewAgentTask(agent.Id, "Look around.", "Shop", AgentTaskSources.Manual), _ct);
        var run = (await h.Tasks.ClaimNextAsync([], DateTimeOffset.UtcNow, _ct))!;
        await h.Executor.RunAsync(run, _ct);
        await h.Wall.FallBackAsync(DateTimeOffset.UtcNow.AddMinutes(1), false, DateTimeOffset.UtcNow, _ct);

        var outcome = await h.WallService().AnswerAsync(1, "Shop.", false, _ct);
        Assert.Equal((run.ThreadId, 2), (outcome.Task!.ThreadId, outcome.Task.ThreadTurn));

        await h.Queue.CancelTreeAsync(outcome.Task.Id, _ct);
        await h.Tasks.PruneThreadsAsync(DateTimeOffset.UtcNow.AddDays(1), _ct);
        var fresh = await h.WallService().AnswerAsync(1, "Shop.", false, _ct);
        Assert.True(fresh.Taken, fresh.Message);
        Assert.Equal(1, fresh.Task!.ThreadTurn);
    }

    [Fact]
    public async Task ACommentIsWorkWithThePostAndWhatWasSaidUnderIt()
    {
        await using var h = await HarnessAsync();
        var agent = await h.AgentAsync(_ct);
        var post = await PublishAsync(h, agent, "Refreshed 3 flows", "Login, search, pay.");
        var service = h.WallService();

        var first = await service.CommentAsync(post, "Which one was worst?", null, _ct);
        Assert.True(first.Taken, first.Message);
        await EndAsync(h, first.Task!.Id, "Pay.");
        var second = await service.CommentAsync(post, "Why?", null, _ct);

        foreach (var part in new[] { "Refreshed 3 flows", "Login, search, pay.", "The owner wrote:\nWhich one was worst?", "You answered:\nPay.", "The owner now writes:\nWhy?" })
        {
            Assert.Contains(part, second.Task!.Prompt, StringComparison.Ordinal);
        }

        Assert.False((await service.CommentAsync(post, " ", null, _ct)).Taken);
        Assert.False((await service.CommentAsync(999, "Hm?", null, _ct)).Taken);
        await h.Db.ExecuteAsync($"UPDATE agent_tasks SET status = 'failed' WHERE id = {second.Task!.Id}", _ct);
        var failed = (await h.Wall.CommentsAsync([post], _ct))[^1];
        var retried = await service.CommentAsync(post, null, failed.Id, _ct);
        Assert.EndsWith("about it again.", retried.Task!.Prompt, StringComparison.Ordinal);
        Assert.Contains("The owner now writes:\nWhy?", retried.Task.Prompt, StringComparison.Ordinal);
        Assert.False((await service.CommentAsync(post, null, failed.Id, _ct)).Taken);

        await h.Agents.DeleteAsync(agent.Id, _ct);
        Assert.Contains("is gone", (await service.CommentAsync(post, "Still there?", null, _ct)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatTheOwnerDoesIsWrittenDownAndCanBeTakenBack()
    {
        await using var h = await HarnessAsync();
        var (question, agent) = await QuestionAsync(h, "Pick a name.");
        var service = h.WallService();
        var told = 0;
        using var listening = h.Events.Subscribe<WallChanged>(_ => { told++; return ValueTask.CompletedTask; });

        Assert.True(await service.DismissAsync(question, _ct));
        Assert.False(await service.DismissAsync(question, _ct));
        Assert.True(await service.ReopenAsync(question, _ct));
        Assert.True(await service.MuteAsync(question, _ct));
        Assert.True(await service.ReopenAsync(question, _ct));
        Assert.True(await service.SnoozeAsync(question, _ct));
        Assert.True(await service.WakeAsync(question, _ct));
        var held = await h.Wall.PostAsync(new NewWallPost("Shop", agent.Id, agent.Name, null, WallPostKind.Done, "Routine", ""), T0, _ct);
        await h.Wall.DecidePostAsync(held, WallPostStatus.Held, null, "Routine.", T0, _ct);
        Assert.True(await service.OverruleAsync(held, true, _ct));
        Assert.False(await service.OverruleAsync(held, true, _ct));

        Assert.Equal(
            ["wall.question.dismissed", "wall.question.reopened", "wall.question.muted", "wall.question.reopened", "wall.question.snoozed", "wall.question.woken", "wall.post.shown"],
            h.Audit.Entries.Select(entry => entry.Action));
        Assert.Equal(7, told);
        Assert.NotNull(await service.SaveHouseRulesAsync(new string('x', WallRules.MaxHouseRulesChars + 1), _ct));
        await h.Config.SetAsync(SettingScope.Global, SettingKeys.WallHouseRules, JsonSerializer.Serialize(new[] { 1 }), "test", _ct);
        Assert.Empty(await h.WallDesk().HouseRulesAsync(_ct));
    }

    [Fact]
    public async Task WhenSomethingWaitsTheHeraldIsWokenOnceAndNotForNothing()
    {
        await using var h = await HarnessAsync();
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var herald = await BuiltInAsync(h, WallRules.HeraldName);
        var agent = await h.AgentAsync(_ct);
        using var keeper = h.WallKeeper(clock);
        await keeper.TickAsync(_ct);
        Assert.Empty(await OpenOfAsync(h, herald));

        await AskAsync(h, await GrantAsync(h, agent), "Pick a name.");
        clock.Advance(TimeSpan.FromMinutes(1));
        await keeper.TickAsync(_ct);
        clock.Advance(TimeSpan.FromMinutes(1));
        await keeper.TickAsync(_ct);

        var review = Assert.Single(await OpenOfAsync(h, herald));
        Assert.Equal((AgentTaskSources.Event, (string?)null), (review.Source, review.Workspace));

        // It ended and sorted nothing: the same would only cost the same again.
        await EndAsync(h, review.Id, "Nothing new.");
        clock.Advance(TimeSpan.FromSeconds(31));
        await keeper.TickAsync(_ct);
        Assert.Empty(await OpenOfAsync(h, herald));
    }

    [Fact]
    public async Task WithoutTheHeraldQuestionsShowAsTheyWereAsked()
    {
        await using var h = await HarnessAsync();
        var clock = new StepClock(DateTimeOffset.UtcNow);
        await AskAsync(h, await GrantAsync(h, await h.AgentAsync(_ct)), "Pick a name.");
        using var keeper = h.WallKeeper(clock);

        await keeper.TickAsync(_ct);
        Assert.Equal(1, await h.Wall.CountWaitingAsync(_ct));
        clock.Advance(WallRules.VerdictWait + TimeSpan.FromSeconds(5));
        await keeper.TickAsync(_ct);

        Assert.Equal(1, (await h.Wall.CountsAsync(clock.GetUtcNow(), _ct)).OpenQuestions);
    }

    [Fact]
    public async Task SettlingAllIsOneActAndNobodyIsTold()
    {
        await using var h = await HarnessAsync();
        var (question, _) = await QuestionAsync(h, "Pick a name.");
        var told = 0;
        using var listening = h.Events.Subscribe<WallChanged>(_ => { told++; return ValueTask.CompletedTask; });

        Assert.Equal(1, await h.WallService().DismissAllAsync([question, 999], _ct));
        Assert.Equal(0, await h.WallService().DismissAllAsync([question], _ct));

        Assert.Equal(("wall.questions.dismissed", 1), (Assert.Single(h.Audit.Entries).Action, told));
        Assert.Empty(await h.Tasks.ListAsync(new AgentTaskQuery(OpenOnly: true), _ct));
        Assert.True(await h.WallService().ReopenAsync(question, _ct));
    }

    [Fact]
    public async Task SortingAgainNeedsTheHeraldAndWakesIt()
    {
        await using var h = await HarnessAsync();
        await QuestionAsync(h, "Pick a name.");
        Assert.Equal(0, await h.WallService().SortAgainAsync(_ct));
        Assert.Equal(1, await h.Wall.CountUnsortedAsync(_ct));

        var herald = await BuiltInAsync(h, WallRules.HeraldName);
        var clock = new StepClock(DateTimeOffset.UtcNow);
        using var keeper = h.WallKeeper(clock);
        Assert.Equal(1, await h.WallService().SortAgainAsync(_ct));
        clock.Advance(TimeSpan.FromMinutes(1));
        await keeper.TickAsync(_ct);

        Assert.Single(await OpenOfAsync(h, herald));
        // It waits for the review however old it is.
        Assert.Equal((1, 0), (await h.Wall.CountWaitingAsync(_ct), (await h.Wall.CountsAsync(clock.GetUtcNow(), _ct)).OpenQuestions));
    }

    [Fact]
    public async Task AnAgentThatKeepsFailingIsOnePostThatCounts()
    {
        await using var h = await HarnessAsync();
        var agent = await h.AgentAsync(_ct);
        using var keeper = h.WallKeeper();
        for (var i = 0; i < 3; i++)
        {
            var task = await h.ClaimedTaskAsync(agent, _ct);
            await h.Tasks.CompleteAsync(task.Id, new AgentTaskOutcome(AgentTaskStatus.Failed, null, "No key.", AgentUsage.Zero, 0, 0, null), DateTimeOffset.UtcNow, _ct);
            await keeper.OnTaskChangedAsync(new AgentTaskChanged(task.Id, agent.Id, AgentTaskStatus.Failed));
            Assert.Equal(i == 0 ? 0 : 1, await h.Db.CountAsync("wall_posts", _ct));
        }

        var post = Assert.Single(await h.Wall.PostsAsync(new WallPostQuery([WallPostStatus.Published]), _ct));
        Assert.Equal(("memory-curator keeps failing today", "No key.", 2, WallPostKind.System), (post.Title, post.Body, post.Repeats, post.Kind));
        Assert.Contains("no agent to answer", (await h.WallService().CommentAsync(post.Id, "Why?", null, _ct)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheHeraldSeesTheLastReportsOfTheWholeTeam()
    {
        await using var h = await HarnessAsync();
        await PublishAsync(h, await h.AgentAsync(_ct, AgentSamples.Settings("second")), "The login flow is fresh", string.Empty);
        await h.WallIntake().PostAsync(await GrantAsync(h, await h.AgentAsync(_ct), end: true), "done", "Refreshed login", null, null, _ct);

        var review = await h.WallDesk().ReviewAsync(Grant(9, WallRules.HeraldName, 1), _ct);

        Assert.Contains("last reports on the wall", review, StringComparison.Ordinal);
        Assert.Contains("The login flow is fresh", review, StringComparison.Ordinal);
        Assert.Contains("second", review, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewsIsSaidInWordsTheOwnerCanReadAndRoutineIsHandedInAsItIs()
    {
        await using var h = await HarnessAsync();
        var agent = await h.AgentAsync(_ct);
        var intake = h.WallIntake();
        var grant = await GrantAsync(h, agent);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => intake.PostAsync(grant, "found", "The export is broken", "See note #1209.", null, _ct));
        Assert.Contains("'note #1209'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("routine", refused.Message, StringComparison.Ordinal);
        Assert.Contains("needs kind", (await Assert.ThrowsAsync<ArgumentException>(() => intake.PostAsync(grant, null, "The export is broken", null, null, _ct))).Message, StringComparison.Ordinal);
        Assert.Empty((await h.Wall.WaitingAsync(10, _ct)).Posts);

        // A refused one does not use up what a run may post.
        await intake.PostAsync(grant, "found", "The export is broken", "Its button is not connected.", null, _ct);
        await intake.PostAsync(grant, "Routine", "Confirmed note #1209", null, null, _ct);

        Assert.Equal(
            [(WallPostKind.Found, WallPostLabel.News), (WallPostKind.Done, (WallPostLabel?)WallPostLabel.Routine)],
            (await h.Wall.WaitingAsync(10, _ct)).Posts.Select(post => (post.Kind, post.Label)));
    }

    [Theory]
    [InlineData("already covered by p1", "already covered by \u201cThe export is broken\u201d")]
    [InlineData("p1 says it, see p1", "\u201cThe export is broken\u201d says it, see \u201cThe export is broken\u201d")]
    [InlineData("q1 asks it already", "\u201cPick a name.\u201d asks it already")]
    [InlineData("nothing for Q3, p99 or http2", "nothing for Q3, p99 or http2")]
    [InlineData("routine upkeep", "routine upkeep")]
    public async Task AReasonSaysWhatItsNumbersStandFor(string reason, string shown)
    {
        await using var h = await HarnessAsync();
        var (_, agent) = await QuestionAsync(h, "Pick a name.");
        await PublishAsync(h, agent, "The export is broken", string.Empty);
        var held = await h.Wall.PostAsync(new NewWallPost("Shop", agent.Id, agent.Name, null, WallPostKind.Done, "Looked at it", ""), DateTimeOffset.UtcNow, _ct);

        await h.WallDesk().DecideAsync(Grant(9, WallRules.HeraldName, 1), [new WallDecision($"p{held}", "hold", Reason: reason)], _ct);

        Assert.Equal(shown, (await h.Wall.GetPostAsync(held, _ct))!.Reason);
    }
    [Fact]
    public async Task TheHeraldSeesWhatIsNewsFromEachSenderAndWhatItCallsItsReport()
    {
        await using var h = await HarnessAsync();
        var builder = await h.AgentAsync(_ct, AgentSamples.Settings("builder") with { News = "News: a failing build.\nRoutine: a build that passed." });
        await h.AgentAsync(_ct, AgentSamples.Settings("silent") with { News = "News: nothing it says waits." });
        await h.WallIntake().PostAsync(await GrantAsync(h, builder), "warning", "The build fails since noon", null, null, _ct);
        await h.WallIntake().PostAsync(await GrantAsync(h, builder), "routine", "The build passed", null, null, _ct);
        await h.Wall.PostAsync(new NewWallPost("Shop", builder.Id, builder.Name, null, WallPostKind.Done, "Looked at the build", ""), DateTimeOffset.UtcNow, _ct);

        var review = await h.WallDesk().ReviewAsync(Grant(9, WallRules.HeraldName, 1), _ct);

        Assert.Contains("What counts as news from builder:", review, StringComparison.Ordinal);
        Assert.Contains("  Routine: a build that passed.", review, StringComparison.Ordinal);
        Assert.DoesNotContain("news from silent", review, StringComparison.Ordinal);
        Assert.Contains("called news (warning)", review, StringComparison.Ordinal);
        Assert.Contains("called routine", review, StringComparison.Ordinal);
        Assert.Contains("not labelled: Looked at the build", review, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryAgentGetsTheWallAndTheHeraldOnlyItsOwnTools()
    {
        await using var h = await HarnessAsync(AgentSamples.TextTurn("Done.\n\nFor the owner\n- Pick a name."), AgentSamples.TextTurn("Done.\n\nFor the owner\n- Say when."), AgentSamples.TextTurn("Nothing new."));
        var agent = await h.AgentAsync(_ct);
        await h.Executor.RunAsync(await h.ClaimedTaskAsync(agent, _ct), _ct);
        Assert.Contains(WallRules.ToolName, h.Factory.Grant!.Tools);
        Assert.Equal((1, 1), await WaitingAsync());

        // A temporary one too: what it found is news as well.
        await h.Db.ExecuteAsync($"UPDATE agents SET idle_minutes = 60, made_by = 'claude' WHERE id = {agent.Id}", _ct);
        await h.Executor.RunAsync(await h.ClaimedTaskAsync(agent, _ct), _ct);
        Assert.Contains(WallRules.ToolName, h.Factory.Grant.Tools);
        Assert.Equal((2, 2), await WaitingAsync());

        var herald = await BuiltInAsync(h, WallRules.HeraldName, [WallRules.ReviewTool, WallRules.DecideTool]);
        await h.Executor.RunAsync(await h.ClaimedTaskAsync(herald, _ct, null), _ct);
        Assert.Equal([WallRules.DecideTool, WallRules.ReviewTool], h.Factory.Grant.Tools.Order(StringComparer.Ordinal));
        Assert.Null(h.Factory.Grant.Workspaces);
        // What it says stays with it.
        Assert.Equal((2, 2), await WaitingAsync());

        async Task<(int Asks, int Posts)> WaitingAsync() => await h.Wall.WaitingAsync(10, _ct) is var waiting ? (waiting.Asks.Count, waiting.Posts.Count) : default;
    }

    [Fact]
    public async Task TheDesktopHearsOfRepliesAndOfWorkThatWaitsAndOfNothingElse()
    {
        await using var h = await HarnessAsync();
        var agent = await h.AgentAsync(_ct);
        var notifier = new FakeNotifier();
        using var nudge = new WallNudgeService(h.Events, h.Wall, new FakeNotificationSettings(), notifier, new EdgeOptions(47100, 47101), TimeProvider.System, NullLogger<WallNudgeService>.Instance);
        var post = await PublishAsync(h, agent, "Refreshed 3 flows", string.Empty);
        await nudge.StartHereAsync(_ct);
        Assert.Equal(NudgeOutcome.NothingWaiting, await nudge.NudgeAsync(_ct));

        await PublishAsync(h, agent, "Another", string.Empty);
        Assert.Equal(NudgeOutcome.NothingWaiting, await nudge.NudgeAsync(_ct));

        var comment = await h.WallService().CommentAsync(post, "Which?", null, _ct);
        await EndAsync(h, comment.Task!.Id, "All.");
        await h.WallIntake().AskAsync(await GrantAsync(h, agent), "May I go on?", null, null, true, null, null, null, _ct);
        await h.Wall.FallBackAsync(DateTimeOffset.UtcNow.AddMinutes(1), false, DateTimeOffset.UtcNow, _ct);
        Assert.Equal(NudgeOutcome.Shown, await nudge.NudgeAsync(_ct));

        var notice = Assert.Single(notifier.Shown);
        Assert.Equal("Your agents need an answer", notice.Title);
        Assert.Equal("1 reply to your comments and 1 question that holds up work. Open the wall at localhost:47100/agents.", notice.Message);
        Assert.DoesNotContain("May I go on", notice.Message, StringComparison.Ordinal);
        Assert.Equal(NudgeOutcome.NothingWaiting, await nudge.NudgeAsync(_ct));
    }

    private async Task<AgentHarness> HarnessAsync(params ModelTurn[] turns) => await AgentHarness.CreateAsync(ScriptedProvider.Of(turns), _ct);

    private static AgentGrant Grant(long agent, string name, long task) =>
        new("g", agent, name, task, new HashSet<string> { WallRules.ToolName }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Shop" }, DateTimeOffset.MaxValue);

    /// <summary>The grant of a run of its own.</summary>
    private async Task<AgentGrant> GrantAsync(AgentHarness h, AgentDefinition agent, bool end = false)
    {
        var (task, _) = await h.Tasks.EnqueueAsync(new NewAgentTask(agent.Id, "Refresh.", "Shop", AgentTaskSources.Manual), DateTimeOffset.UtcNow, _ct);
        await EndAsync(h, task.Id, "done");
        return Grant(agent.Id, agent.Name, task.Id);
    }

    private async Task EndAsync(AgentHarness h, long task, string summary)
    {
        await h.Db.ExecuteAsync($"UPDATE agent_tasks SET status = 'running' WHERE id = {task}", _ct);
        Assert.True(await h.Tasks.CompleteAsync(task, new AgentTaskOutcome(AgentTaskStatus.Succeeded, summary, null, AgentUsage.Zero, 1, 0, "fake-model"), DateTimeOffset.UtcNow, _ct));
    }

    private Task<string> AskAsync(AgentHarness h, AgentGrant? grant, string text) => h.WallIntake().AskAsync(grant, text, null, null, false, null, null, null, _ct);

    private async Task<(long Question, AgentDefinition Agent)> QuestionAsync(AgentHarness h, string text)
    {
        var agent = await h.AgentAsync(_ct);
        await AskAsync(h, await GrantAsync(h, agent), text);
        Assert.Equal(1, await h.Wall.FallBackAsync(DateTimeOffset.UtcNow.AddMinutes(1), false, DateTimeOffset.UtcNow, _ct));
        return (Assert.Single(await h.Wall.QuestionsAsync(new WallQuestionQuery([WallQuestionStatus.Open]), DateTimeOffset.UtcNow, _ct)).Id, agent);
    }

    private async Task<long> PublishAsync(AgentHarness h, AgentDefinition agent, string title, string body)
    {
        var id = await h.Wall.PostAsync(new NewWallPost("Shop", agent.Id, agent.Name, null, WallPostKind.Done, title, body), DateTimeOffset.UtcNow, _ct);
        Assert.Null(await h.Wall.DecidePostAsync(id, WallPostStatus.Published, null, null, DateTimeOffset.UtcNow, _ct));
        return id;
    }

    private async Task<AgentDefinition> BuiltInAsync(AgentHarness h, string name, IReadOnlyList<string>? tools = null) =>
        (await h.Agents.SaveBuiltInAsync(null, AgentSamples.Settings(name, tools), new BuiltInAgentInfo(name, 1, false), "test", DateTimeOffset.UtcNow, _ct))!;

    private Task<IReadOnlyList<AgentTask>> OpenOfAsync(AgentHarness h, AgentDefinition agent) => h.Tasks.ListAsync(new AgentTaskQuery(AgentId: agent.Id, OpenOnly: true), _ct);
}
