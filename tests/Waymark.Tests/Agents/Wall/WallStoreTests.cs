using Waymark.Core.Agents;
using Waymark.Data.Stores;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents.Wall;

/// <summary>What becomes of what agents ask and report, in the database: one question however often it is asked, and nothing lost on the way.</summary>
public sealed class WallStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ANewQuestionWaitsForAVerdictAndThenStandsOnce()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var filed = await s.AskAsync("May I delete note 12?", _ct);
        Assert.Equal(WallAskResult.Filed, filed.Result);
        Assert.Empty(await s.OpenAsync(_ct));
        Assert.Equal(1, await s.Wall.CountWaitingAsync(_ct));

        Assert.Null(await s.DecideAsync(filed.AskId!.Value, WallAskVerdict.New, _ct));

        var question = Assert.Single(await s.OpenAsync(_ct));
        Assert.Equal(("May I delete note 12?", 1, "Shop"), (question.Text, question.TimesAsked, question.Workspace));
        Assert.Equal("memory-curator", Assert.Single(question.Askers).Name);
        Assert.Equal(WallEventKind.Question, Assert.Single(await s.Wall.EventsAsync(0, 10, _ct)).Kind);
        Assert.Contains("does not wait", await s.DecideAsync(filed.AskId.Value, WallAskVerdict.New, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameWordsFromAnotherRunAreCountedWithoutAnyoneJudging()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("May I delete note 12?", _ct);

        var again = await s.AskAsync("may I  delete note 12", _ct);

        Assert.Equal((WallAskResult.Counted, question.Id, 2), (again.Result, again.Question!.Id, again.Question.TimesAsked));
        Assert.Equal(0, await s.Wall.CountWaitingAsync(_ct));
    }

    [Fact]
    public async Task ARunCountsOnceHoweverOftenItAsks()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("May I delete note 12?", _ct);
        var task = await s.TaskAsync(_ct);

        await s.AskAsync("May I delete note 12?", _ct, task);
        await s.AskAsync("May I delete note 12?", _ct, task);
        await s.AskAsync("Note 12 again.", _ct, task, sameAs: question.Id);

        Assert.Equal(2, (await s.Wall.GetQuestionAsync(question.Id, _ct))!.TimesAsked);
        Assert.Equal(2, (await s.Wall.AsksAsync(question.Id, 10, _ct)).Count);
    }

    [Fact]
    public async Task OnceMergedOtherWordsAreKnownFromThenOn()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("May I delete note 12?", _ct);
        var other = await s.AskAsync("Confirm that note 12 can go.", _ct);
        Assert.Null(await s.DecideAsync(other.AskId!.Value, WallAskVerdict.Same, _ct, question.Id));

        var third = await s.AskAsync("Confirm that note 12 can go.", _ct);

        Assert.Equal((WallAskResult.Counted, question.Id, 3), (third.Result, third.Question!.Id, third.Question.TimesAsked));
    }

    [Fact]
    public async Task AVerdictHoldsForEveryRunThatWaitsWithTheSameWords()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var first = await s.AskAsync("Pick a name.", _ct);
        await s.AskAsync("Pick a name", _ct);
        await s.AskAsync("pick a name.", _ct);

        await s.DecideAsync(first.AskId!.Value, WallAskVerdict.New, _ct);

        Assert.Equal(3, Assert.Single(await s.OpenAsync(_ct)).TimesAsked);
        Assert.Equal(0, await s.Wall.CountWaitingAsync(_ct));
    }

    [Fact]
    public async Task ALineThatRepeatsSeveralQuestionsCountsForEachAlsoNextTime()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var one = await s.QuestionAsync("Pick a name.", _ct);
        var two = await s.QuestionAsync("Say when.", _ct);
        var both = await s.AskAsync("Still open: the name and the date.", _ct);

        Assert.Null(await s.DecideAsync(both.AskId!.Value, WallAskVerdict.Restated, _ct, one.Id, two.Id));
        var again = await s.AskAsync("Still open: the name and the date.", _ct);

        Assert.Equal(WallAskResult.Counted, again.Result);
        Assert.All(await s.OpenAsync(_ct), question => Assert.Equal(3, question.TimesAsked));
    }

    [Fact]
    public async Task WhatAsksNothingIsNotShownAndNotJudgedTwice()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var ask = await s.AskAsync("No open questions.", _ct);
        await s.DecideAsync(ask.AskId!.Value, WallAskVerdict.NotQuestion, _ct);

        Assert.Equal(WallAskResult.NotQuestion, (await s.AskAsync("No open questions.", _ct)).Result);

        Assert.Empty(await s.OpenAsync(_ct));
        Assert.Equal(0, await s.Wall.CountWaitingAsync(_ct));
    }

    [Fact]
    public async Task QuestionsOfAnotherWorkspaceAreOtherQuestions()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var here = await s.QuestionAsync("Pick a name.", _ct);

        var there = await s.AskAsync("Pick a name.", _ct, workspace: "Blog");
        Assert.Equal(WallAskResult.Filed, there.Result);
        Assert.Equal(WallAskResult.NoSuchQuestion, (await s.AskAsync("This one.", _ct, workspace: "Blog", sameAs: here.Id)).Result);
        Assert.Contains("same workspace", await s.DecideAsync(there.AskId!.Value, WallAskVerdict.Same, _ct, here.Id), StringComparison.Ordinal);
        Assert.Contains("Name the questions", await s.DecideAsync(there.AskId.Value, WallAskVerdict.Restated, _ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnswerAndItsTaskAreOneWriteAndTheEndOfItSettles()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("Pick a name.", _ct);
        var (task, _) = await s.Tasks.EnqueueAsync(s.New(new AgentWallAnswer(question.Id, "Shop.")), T0, _ct);

        var answered = (await s.Wall.GetQuestionAsync(question.Id, _ct))!;
        Assert.Equal((WallQuestionStatus.Answered, "Shop.", task.Id), (answered.Status, answered.Answer, answered.AnswerTaskId));
        // Pressed twice: the first answer's task, and nothing new.
        var (same, duplicate) = await s.Tasks.EnqueueAsync(s.New(new AgentWallAnswer(question.Id, "Store.")), T0, _ct);
        Assert.Equal((task.Id, true), (same.Id, duplicate));
        // Another run is told, and counted.
        Assert.Equal((WallAskResult.BeingAnswered, "Shop."), await s.ResultAsync("Pick a name.", _ct));

        await s.EndAsync(task.Id, AgentTaskStatus.Succeeded, T0.AddMinutes(5), _ct);

        Assert.Equal(WallQuestionStatus.Resolved, (await s.Wall.GetQuestionAsync(question.Id, _ct))!.Status);
        Assert.Equal((WallAskResult.Settled, "Shop."), await s.ResultAsync("Pick a name.", _ct));
        Assert.Empty(await s.OpenAsync(_ct));
    }

    [Theory]
    [InlineData(AgentTaskStatus.Failed)]
    [InlineData(AgentTaskStatus.Cancelled)]
    public async Task WhenItsRunDoesNotEndWellTheQuestionComesBackWithTheOwnersWords(AgentTaskStatus status)
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("Pick a name.", _ct);
        var (task, _) = await s.Tasks.EnqueueAsync(s.New(new AgentWallAnswer(question.Id, "Shop.")), T0, _ct);

        await s.EndAsync(task.Id, status, T0.AddMinutes(5), _ct, error: "No key.");

        var open = Assert.Single(await s.OpenAsync(_ct));
        Assert.Equal(("Shop.", "No key."), (open.Answer, open.AnswerFailed));
        Assert.Equal(WallEventKind.CameBack, (await s.Wall.EventsAsync(0, 10, _ct))[0].Kind);
    }

    [Fact]
    public async Task TheQuestionComesBackWhenTheRunThatWasToSettleItAsksAgain()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("Pick a name.", _ct);
        var (task, _) = await s.Tasks.EnqueueAsync(s.New(new AgentWallAnswer(question.Id, "Whatever.")), T0, _ct);

        // In its final answer, which is read in the write that closed the question.
        await s.EndAsync(task.Id, AgentTaskStatus.Succeeded, T0.AddMinutes(5), _ct, points: ["Pick a name."]);

        Assert.Equal((WallQuestionStatus.Open, "It asks again."), await s.StateAsync(question.Id, _ct));

        // With the tool, while it works: only a reason counts, its bare question does not.
        var (second, _) = await s.Tasks.EnqueueAsync(s.New(new AgentWallAnswer(question.Id, "Really, whatever.")), T0, _ct);
        Assert.Equal(WallAskResult.BeingAnswered, (await s.AskAsync("Pick a name.", _ct, second.Id)).Result);
        Assert.Equal(WallAskResult.BeingAnswered, (await s.AskAsync("Pick a name.", _ct, second.Id, why: "Two shops exist now.")).Result);
        await s.EndAsync(second.Id, AgentTaskStatus.Succeeded, T0.AddMinutes(9), _ct);
        Assert.Equal(WallQuestionStatus.Open, (await s.Wall.GetQuestionAsync(question.Id, _ct))!.Status);
    }

    [Fact]
    public async Task WhatTheOwnerSettledIsOnlyOpenedAgainWithAReasonOrAfterAWhile()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("Pick a name.", _ct);
        Assert.True(await s.Wall.AnswerWithoutWorkAsync(question.Id, "Shop.", T0, _ct));
        Assert.False(await s.Wall.AnswerWithoutWorkAsync(question.Id, "Store.", T0, _ct));

        Assert.Equal(WallAskResult.Settled, (await s.AskAsync("Pick a name.", _ct)).Result);
        Assert.Equal(WallAskResult.Reopened, (await s.AskAsync("Pick a name.", _ct, why: "The shop is gone.")).Result);
        Assert.Equal((WallQuestionStatus.Open, "The shop is gone."), await s.StateAsync(question.Id, _ct));

        await s.Wall.AnswerWithoutWorkAsync(question.Id, "Store.", T0, _ct);
        // Weeks later the old words are nobody's answer any more.
        Assert.Equal(WallAskResult.Filed, (await s.AskAsync("Pick a name.", _ct, at: T0.AddDays(20))).Result);
    }

    [Fact]
    public async Task ADismissedOneIsLeftAloneAndAMutedOneIsOnlyCounted()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("Pick a name.", _ct);
        Assert.True(await s.Wall.SetQuestionStatusAsync(question.Id, [WallQuestionStatus.Open], WallQuestionStatus.Dismissed, T0, _ct));
        Assert.False(await s.Wall.SetQuestionStatusAsync(question.Id, [WallQuestionStatus.Open], WallQuestionStatus.Dismissed, T0, _ct));
        Assert.Equal(WallAskResult.Dismissed, (await s.AskAsync("Pick a name.", _ct)).Result);

        Assert.True(await s.Wall.SetQuestionStatusAsync(question.Id, [WallQuestionStatus.Dismissed], WallQuestionStatus.Open, T0, _ct));
        await s.Wall.SetQuestionStatusAsync(question.Id, [WallQuestionStatus.Open], WallQuestionStatus.Muted, T0, _ct);
        Assert.Equal(WallAskResult.Muted, (await s.AskAsync("Pick a name.", _ct, at: T0.AddDays(90))).Result);

        var muted = (await s.Wall.GetQuestionAsync(question.Id, _ct))!;
        Assert.Equal((1, 1), (muted.TimesAsked, muted.HiddenAsks));
        Assert.Equal(0, await s.Wall.PruneAsync(T0.AddDays(300), T0.AddDays(300), _ct));
    }

    [Fact]
    public async Task AQuestionPutOffIsBackAfterItsTimeAndNotForgottenMeanwhile()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("Pick a name.", _ct);

        Assert.True(await s.Wall.SnoozeAsync(question.Id, T0.AddDays(1), _ct));

        Assert.Empty(await s.OpenAsync(_ct));
        Assert.Equal(0, (await s.Wall.CountsAsync(T0, _ct)).OpenQuestions);
        Assert.Single((await s.Wall.BriefAsync("Shop", 10, 10, T0.AddDays(-14), T0, _ct)).Open);
        Assert.Single(await s.OpenAsync(_ct, T0.AddDays(1)));
    }

    [Fact]
    public async Task TheOwnerIsToldAgainWhenItIsAskedOftenOrNowHoldsUpWork()
    {
        await using var s = await Setup.CreateAsync(_ct);
        await s.QuestionAsync("Pick a name.", _ct);
        await s.AskAsync("Pick a name.", _ct);
        Assert.Single(await s.Wall.EventsAsync(0, 10, _ct));

        await s.AskAsync("Pick a name.", _ct);
        var third = (await s.Wall.EventsAsync(0, 10, _ct))[0];
        Assert.Equal((WallEventKind.Repeat, 3, false), (third.Kind, third.TimesAsked, third.Blocking));

        await s.AskAsync("Pick a name.", _ct, blocking: true);
        await s.AskAsync("Pick a name.", _ct, blocking: false);
        var events = await s.Wall.EventsAsync(0, 10, _ct);
        // The fourth because it holds up work now, the fifth because it is the fifth.
        Assert.Equal(4, events.Count);
        Assert.True(Assert.Single(await s.OpenAsync(_ct)).Blocking);
    }

    [Fact]
    public async Task WithoutAVerdictInTimeQuestionsShowAndReportsDoNot()
    {
        await using var s = await Setup.CreateAsync(_ct);
        await s.AskAsync("Pick a name.", _ct);
        await s.Db.ExecuteAsync("INSERT INTO wall_asks (workspace, agent_name, text, text_key, source, asked_utc) VALUES ('Shop', 'old', 'From before.', 'k', 'import', '2026-01-01T00:00:00.000Z')", _ct);
        var post = await s.PostAsync("Refreshed 3 flows", _ct);

        Assert.Equal(0, await s.Wall.FallBackAsync(T0.AddMinutes(-1), false, T0, _ct));
        Assert.Equal(2, await s.Wall.FallBackAsync(T0, false, T0.AddMinutes(2), _ct));

        Assert.Equal("Pick a name.", Assert.Single(await s.OpenAsync(_ct)).Text);
        Assert.Equal(WallPostStatus.Unreviewed, (await s.Wall.GetPostAsync(post, _ct))!.Status);
        Assert.Equal((1, 1), ((await s.Wall.CountsAsync(T0, _ct)).Waiting, (await s.Wall.CountsAsync(T0, _ct)).Imported));
        // Points from before the wall only on the owner's word.
        Assert.Equal(1, await s.Wall.FallBackAsync(T0, true, T0.AddMinutes(2), _ct));
        Assert.Equal(2, (await s.OpenAsync(_ct)).Count);
    }

    [Fact]
    public async Task AReportIsJudgedOnlyOnceItsRunEndedWell()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var running = await s.ClaimAsync(_ct);
        var post = await s.PostAsync("Refreshed 3 flows", _ct, running);
        Assert.Empty((await s.Wall.WaitingAsync(10, _ct)).Posts);
        Assert.NotNull(await s.Wall.DecidePostAsync(post, WallPostStatus.Published, null, null, T0, _ct));

        await s.EndAsync(running, AgentTaskStatus.Succeeded, T0, _ct);
        Assert.Single((await s.Wall.WaitingAsync(10, _ct)).Posts);
        Assert.Null(await s.Wall.DecidePostAsync(post, WallPostStatus.Published, null, null, T0, _ct));
        Assert.Equal("Refreshed 3 flows", Assert.Single(await s.PublishedAsync(_ct)).Title);

        var failing = await s.ClaimAsync(_ct);
        var lost = await s.PostAsync("All done", _ct, failing);
        await s.EndAsync(failing, AgentTaskStatus.Failed, T0, _ct);
        Assert.Equal((WallPostStatus.Held, "Its run did not finish."), ((await s.Wall.GetPostAsync(lost, _ct))!.Status, (await s.Wall.GetPostAsync(lost, _ct))!.Reason));
    }

    [Fact]
    public async Task AReportCanJoinAnotherAndTheOwnerCanSayOtherwise()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var one = await s.PostAsync("Refreshed 3 flows", _ct);
        var two = await s.PostAsync("3 flows are fresh", _ct);
        Assert.Contains("on the wall", await s.Wall.DecidePostAsync(two, WallPostStatus.Joined, one, "The same.", T0, _ct), StringComparison.Ordinal);
        await s.Wall.DecidePostAsync(one, WallPostStatus.Published, null, null, T0, _ct);

        Assert.Null(await s.Wall.DecidePostAsync(two, WallPostStatus.Joined, one, "The same.", T0, _ct));
        Assert.Single(await s.PublishedAsync(_ct));

        Assert.True(await s.Wall.OverruleAsync(two, true, T0.AddMinutes(1), _ct));
        Assert.False(await s.Wall.OverruleAsync(two, true, T0.AddMinutes(1), _ct));
        Assert.Equal([two, one], (await s.PublishedAsync(_ct)).Select(post => post.Id));
        Assert.True(Assert.Single(await s.Wall.OverrulesAsync(5, _ct)).OwnerVerdict);
    }

    [Fact]
    public async Task ACommentGetsItsAnswerWhenItsRunEnds()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var post = await s.PublishAsync("Refreshed 3 flows", _ct);
        var (task, _) = await s.Tasks.EnqueueAsync(s.New() with { Comments = new AgentWallComment(post, "Which ones?") }, T0, _ct);
        Assert.Equal(WallCommentStatus.Sent, Assert.Single(await s.Wall.CommentsAsync([post], _ct)).Status);

        await s.EndAsync(task.Id, AgentTaskStatus.Succeeded, T0.AddMinutes(3), _ct, summary: "Login, search and pay.");

        var thread = await s.Wall.CommentsAsync([post], _ct);
        Assert.Equal([(true, WallCommentStatus.Replied, "Which ones?"), (false, WallCommentStatus.Reply, "Login, search and pay.")], thread.Select(one => (one.ByOwner, one.Status, one.Text)));
        var told = (await s.Wall.EventsAsync(0, 10, _ct))[0];
        Assert.Equal((WallEventKind.Reply, "Login, search and pay.", (long?)post), (told.Kind, told.Text, told.PostId));
        Assert.Equal(T0.AddMinutes(3), (await s.Wall.GetPostAsync(post, _ct))!.ActivityUtc);
    }

    [Fact]
    public async Task ACommentWhoseRunFailsSaysSoAndCanBeSentAgainOnce()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var post = await s.PublishAsync("Refreshed 3 flows", _ct);
        var (task, _) = await s.Tasks.EnqueueAsync(s.New() with { Comments = new AgentWallComment(post, "Which ones?") }, T0, _ct);
        await s.EndAsync(task.Id, AgentTaskStatus.Failed, T0, _ct, error: "No key.");
        var failed = Assert.Single(await s.Wall.CommentsAsync([post], _ct));
        Assert.Equal((WallCommentStatus.Failed, "No key."), (failed.Status, failed.Error));

        await s.Tasks.EnqueueAsync(s.New() with { Comments = new AgentWallComment(post, "Which ones?", failed.Id) }, T0, _ct);

        Assert.Equal(WallCommentStatus.Sent, Assert.Single(await s.Wall.CommentsAsync([post], _ct)).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Tasks.EnqueueAsync(s.New() with { Comments = new AgentWallComment(post, "Which ones?", failed.Id) }, T0, _ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Tasks.EnqueueAsync(s.New() with { Comments = new AgentWallComment(999, "Hm?") }, T0, _ct));
        // Refused inside the write, so no task was left behind.
        Assert.Single(await s.Tasks.ListAsync(new AgentTaskQuery(OpenOnly: true), _ct));
    }

    [Fact]
    public async Task DeletingAnAgentLeavesNothingWaitingForIt()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("Pick a name.", _ct);
        var post = await s.PublishAsync("Refreshed 3 flows", _ct);
        await s.Tasks.EnqueueAsync(s.New(new AgentWallAnswer(question.Id, "Shop.")), T0, _ct);
        await s.Tasks.EnqueueAsync(s.New() with { Comments = new AgentWallComment(post, "Which ones?") }, T0, _ct);
        await s.AskAsync("Never looked at.", _ct);

        Assert.True(await s.Agents.DeleteAsync(s.Agent.Id, _ct));

        var open = Assert.Single(await s.OpenAsync(_ct));
        Assert.Equal(("Shop.", (long?)null, "memory-curator"), (open.Answer, open.Askers[0].AgentId, open.Askers[0].Name));
        Assert.Equal(WallCommentStatus.Failed, Assert.Single(await s.Wall.CommentsAsync([post], _ct)).Status);
        Assert.Equal("memory-curator", Assert.Single(await s.PublishedAsync(_ct)).AgentName);
        Assert.Equal(0, await s.Wall.CountWaitingAsync(_ct));
    }

    [Fact]
    public async Task OneWayItWasAskedCanBeAQuestionOfItsOwn()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("May I delete note 12?", _ct);
        foreach (var _ in Enumerable.Range(0, 2))
        {
            await s.AskAsync("Is note 12 still right?", _ct);
        }

        await s.DecideAsync((await s.Wall.WaitingAsync(10, _ct)).Asks[0].Id, WallAskVerdict.Same, _ct, question.Id);
        var asks = await s.Wall.AsksAsync(question.Id, 10, _ct);
        Assert.Null(await s.Wall.SplitAsync(asks.Single(ask => ask.Text == "May I delete note 12?").Id, T0, _ct));

        var made = await s.Wall.SplitAsync(asks.First(ask => ask.Text != "May I delete note 12?").Id, T0, _ct);

        Assert.Equal(("Is note 12 still right?", 2), ((await s.Wall.GetQuestionAsync(made!.Value, _ct))!.Text, (await s.Wall.GetQuestionAsync(made.Value, _ct))!.TimesAsked));
        Assert.Equal(1, (await s.Wall.GetQuestionAsync(question.Id, _ct))!.TimesAsked);
        Assert.Equal(made, (await s.AskAsync("Is note 12 still right?", _ct)).Question!.Id);
    }

    [Fact]
    public async Task WaymarksOwnPostIsOneAndCounts()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var post = new NewWallPost("Shop", null, WallRules.SystemName, null, WallPostKind.System, "It keeps failing", "No key.");

        Assert.Equal(1, await s.Wall.SystemPostAsync(post, "k", true, T0, _ct));
        Assert.Equal(2, await s.Wall.SystemPostAsync(post with { Body = "No model." }, "k", true, T0.AddHours(1), _ct));
        Assert.Equal(2, await s.Wall.SystemPostAsync(post, "k", false, T0.AddHours(2), _ct));

        var shown = Assert.Single(await s.PublishedAsync(_ct));
        Assert.Equal((2, "No model.", T0.AddHours(1)), (shown.Repeats, shown.Body, shown.ActivityUtc));
        Assert.Single(await s.Wall.EventsAsync(0, 10, _ct));
        Assert.Empty(await s.Wall.LastPostsAsync(_ct));
    }

    [Fact]
    public async Task WhatTheOwnerHasSeenOnlyMovesForwardAndNeverPastWhatThereIs()
    {
        await using var s = await Setup.CreateAsync(_ct);
        Assert.Equal(0, await s.Wall.SeenAsync(_ct));
        await s.PublishAsync("One", _ct);
        await s.PublishAsync("Two", _ct);
        Assert.Equal((2, 2L), ((await s.Wall.CountsAsync(T0, _ct)).NewEvents, (await s.Wall.CountsAsync(T0, _ct)).LastEvent));

        Assert.True(await s.Wall.MoveSeenAsync(900, T0, _ct));
        Assert.Equal(2, await s.Wall.SeenAsync(_ct));
        Assert.False(await s.Wall.MoveSeenAsync(1, T0, _ct));

        await s.PublishAsync("Three", _ct);
        Assert.Equal(1, (await s.Wall.CountsAsync(T0, _ct)).NewEvents);
    }

    [Fact]
    public async Task TheListsFindByAgentAndWords()
    {
        await using var s = await Setup.CreateAsync(_ct);
        await s.QuestionAsync("Pick a name.", _ct);
        var post = await s.PublishAsync("Refreshed the LOGIN flow", _ct);

        Assert.Single(await s.Wall.QuestionsAsync(new WallQuestionQuery([WallQuestionStatus.Open], s.Agent.Id, "NAME"), T0, _ct));
        Assert.Single(await s.Wall.QuestionsAsync(new WallQuestionQuery([WallQuestionStatus.Open], Text: "curator"), T0, _ct));
        Assert.Empty(await s.Wall.QuestionsAsync(new WallQuestionQuery([WallQuestionStatus.Open], s.Agent.Id + 1), T0, _ct));
        Assert.Equal(post, Assert.Single(await s.Wall.PostsAsync(new WallPostQuery([WallPostStatus.Published], Text: "login"), _ct)).Id);
        Assert.Empty(await s.Wall.PostsAsync(new WallPostQuery([WallPostStatus.Published], "Blog"), _ct));
        Assert.Equal(1, (await s.Wall.WaitingByAgentAsync(T0, _ct))[s.Agent.Id]);
        Assert.Equal(post, (await s.Wall.LastPostsAsync(_ct))[s.Agent.Id].Id);
        Assert.Empty(await s.Wall.CommentsAsync([], _ct));
    }

    [Fact]
    public async Task ARunIsMarkedWithWhatItLeftAndOnlySuchARunTouchesTheWall()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var question = await s.QuestionAsync("Pick a name.", _ct);
        var run = await s.ClaimAsync(_ct);
        await s.AskAsync("Pick a name.", _ct, run);
        var post = await s.PostAsync("Did it", _ct, run);
        await s.EndAsync(run, AgentTaskStatus.Succeeded, T0, _ct);
        await s.Wall.DecidePostAsync(post, WallPostStatus.Published, null, null, T0, _ct);
        var idle = await s.TaskAsync(_ct);
        var first = (await s.Wall.AsksAsync(question.Id, 10, _ct)).Single(ask => ask.TaskId != run).TaskId!.Value;

        var marks = await s.Wall.MarksAsync([run, idle, first], _ct);

        Assert.Equal(new WallRunMarks(true, 0, 1), marks[run]);
        Assert.Equal(new WallRunMarks(false, 1, 0), marks[first]);
        Assert.False(marks.ContainsKey(idle));
        Assert.True(await s.Wall.TouchesAsync(run, _ct));
        Assert.False(await s.Wall.TouchesAsync(idle, _ct));
    }

    [Fact]
    public async Task WhatIsSettledOrKeptOffIsRemovedWithTimeAndWhatIsOpenStays()
    {
        await using var s = await Setup.CreateAsync(_ct);
        await s.QuestionAsync("Open.", _ct);
        var done = await s.QuestionAsync("Done.", _ct);
        await s.Wall.AnswerWithoutWorkAsync(done.Id, "Yes.", T0, _ct);
        var held = await s.PostAsync("Routine", _ct);
        await s.Wall.DecidePostAsync(held, WallPostStatus.Held, null, "Routine.", T0, _ct);
        await s.PublishAsync("Kept", _ct);

        Assert.Equal(2, await s.Wall.PruneAsync(T0.AddDays(1), T0.AddDays(1), _ct));

        Assert.Null(await s.Wall.GetQuestionAsync(done.Id, _ct));
        Assert.Null(await s.Wall.GetPostAsync(held, _ct));
        Assert.Single(await s.OpenAsync(_ct));
        Assert.Single(await s.PublishedAsync(_ct));
    }

    [Fact]
    public async Task AReportOnTheWallIsNeverQuiet()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var quiet = await s.ClaimAsync(_ct);
        await s.EndAsync(quiet, AgentTaskStatus.Succeeded, T0, _ct, quiet: true);
        var posted = await s.ClaimAsync(_ct);
        await s.PostAsync("Did it", _ct, posted);
        await s.EndAsync(posted, AgentTaskStatus.Succeeded, T0, _ct, quiet: true);

        var trail = await new AgentTrailStore(s.Db.Connections, s.Db.Writes).ListByTasksAsync([quiet, posted], _ct);

        Assert.Equal([true, false], trail.Select(run => run.Quiet));
    }

    [Fact]
    public async Task SeveralAreSettledAtOnceAndOnlyTheOpenOnes()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var one = await s.QuestionAsync("Pick a name.", _ct);
        var two = await s.QuestionAsync("Say when.", _ct);
        var muted = await s.QuestionAsync("Pick a colour.", _ct);
        var stays = await s.QuestionAsync("May I delete note 12?", _ct);
        await s.Wall.SetQuestionStatusAsync(muted.Id, [WallQuestionStatus.Open], WallQuestionStatus.Muted, T0, _ct);

        Assert.Equal(0, await s.Wall.DismissAsync([], T0, _ct));
        Assert.Equal(2, await s.Wall.DismissAsync([one.Id, one.Id, two.Id, muted.Id, 999], T0, _ct));
        Assert.Equal(0, await s.Wall.DismissAsync([one.Id, two.Id], T0, _ct));

        Assert.Equal(stays.Id, Assert.Single(await s.OpenAsync(_ct)).Id);
        Assert.Equal(WallQuestionStatus.Muted, (await s.Wall.GetQuestionAsync(muted.Id, _ct))!.Status);
        // It does not come back by being asked again.
        Assert.Equal(WallAskResult.Dismissed, (await s.AskAsync("Pick a name.", _ct)).Result);
        Assert.True(await s.Wall.SetQuestionStatusAsync(one.Id, [WallQuestionStatus.Dismissed], WallQuestionStatus.Open, T0, _ct));
    }

    [Fact]
    public async Task WhatWasShownUnsortedCanBeSortedAfterAllAndIsNotShownAgainForBeingOld()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var judged = await s.QuestionAsync("Say when.", _ct);
        await s.AskAsync("May I delete note 12?", _ct);
        await s.AskAsync("Can note 12 go?", _ct);
        await s.AskAsync("Pick a colour.", _ct);
        await s.AskAsync("Pick a name.", _ct);
        await s.Wall.FallBackAsync(T0, false, T0, _ct);
        await s.AskAsync("May I delete note 12?", _ct);
        // The owner spoke about these two already.
        await s.Wall.SnoozeAsync((await s.OpenAsync(_ct)).Single(one => one.Text == "Pick a colour.").Id, T0.AddDays(1), _ct);
        var name = (await s.OpenAsync(_ct)).Single(one => one.Text == "Pick a name.");
        var (task, _) = await s.Tasks.EnqueueAsync(s.New(new AgentWallAnswer(name.Id, "Shop.")), T0, _ct);
        await s.EndAsync(task.Id, AgentTaskStatus.Failed, T0, _ct, error: "No key.");
        Assert.Equal(2, await s.Wall.CountUnsortedAsync(_ct));

        Assert.Equal(2, await s.Wall.SortAgainAsync(_ct));

        Assert.Equal([judged.Id, name.Id], (await s.OpenAsync(_ct)).Select(one => one.Id).Order());
        Assert.Equal((0, 0), (await s.Wall.CountUnsortedAsync(_ct), await s.Wall.SortAgainAsync(_ct)));
        Assert.Equal(0, await s.Wall.FallBackAsync(T0.AddDays(1), false, T0.AddDays(1), _ct));
        var waiting = (await s.Wall.WaitingAsync(10, _ct)).Asks;
        Assert.Equal(3, waiting.Count);

        // Now merged: one question with every run that asked it.
        await s.DecideAsync(waiting[0].Id, WallAskVerdict.New, _ct);
        var made = (await s.Wall.QuestionOfAskAsync(waiting[0].Id, _ct))!.Value;
        Assert.Null(await s.DecideAsync(waiting.Single(ask => ask.Text == "Can note 12 go?").Id, WallAskVerdict.Same, _ct, made));
        Assert.Equal(3, (await s.Wall.GetQuestionAsync(made, _ct))!.TimesAsked);
        Assert.Equal((0, 0), (await s.Wall.CountWaitingAsync(_ct), await s.Wall.CountUnsortedAsync(_ct)));
    }

    [Fact]
    public async Task AQuestionNobodyAnswersOrAsksAgainClosesByItself()
    {
        await using var s = await Setup.CreateAsync(_ct);
        var old = await s.QuestionAsync("Pick a name.", _ct);
        var askedAgain = await s.QuestionAsync("Say when.", _ct);
        await s.AskAsync("Say when.", _ct, at: T0.AddDays(10));
        var putOff = await s.QuestionAsync("Pick a colour.", _ct);
        await s.Wall.SnoozeAsync(putOff.Id, T0.AddDays(40), _ct);
        var answered = await s.QuestionAsync("May I delete note 12?", _ct);
        await s.Tasks.EnqueueAsync(s.New(new AgentWallAnswer(answered.Id, "Yes.")), T0, _ct);
        var now = T0.AddDays(31);

        Assert.Equal(1, await s.Wall.ExpireAsync(now - WallRules.UnansweredKept, now, _ct));
        Assert.Equal(0, await s.Wall.ExpireAsync(now - WallRules.UnansweredKept, now, _ct));

        var closed = (await s.Wall.GetQuestionAsync(old.Id, _ct))!;
        Assert.Equal((WallQuestionStatus.Dismissed, now), (closed.Status, closed.ClosedUtc!.Value));
        Assert.Equal(WallQuestionStatus.Open, (await s.Wall.GetQuestionAsync(askedAgain.Id, _ct))!.Status);
        Assert.Equal(WallQuestionStatus.Open, (await s.Wall.GetQuestionAsync(putOff.Id, _ct))!.Status);
        Assert.Equal(WallQuestionStatus.Answered, (await s.Wall.GetQuestionAsync(answered.Id, _ct))!.Status);
    }
    private sealed class Setup : IAsyncDisposable
    {
        private Setup(TestDatabase db, AgentDefinition agent)
        {
            Db = db;
            Agent = agent;
            Agents = new AgentStore(db.Connections, db.Writes);
            Tasks = new AgentTaskStore(db.Connections, db.Writes);
            Wall = new WallStore(db.Connections, db.Writes);
        }

        public TestDatabase Db { get; }

        public AgentDefinition Agent { get; }

        public AgentStore Agents { get; }

        public AgentTaskStore Tasks { get; }

        public WallStore Wall { get; }

        public static async Task<Setup> CreateAsync(CancellationToken ct)
        {
            var db = await TestDatabase.CreateAsync(ct);
            return new Setup(db, (await new AgentStore(db.Connections, db.Writes).CreateAsync(AgentSamples.Settings(), "test", T0, ct))!);
        }

        public NewAgentTask New(AgentWallAnswer? answers = null) => new(Agent.Id, "Refresh.", "Shop", AgentTaskSources.Manual, Answers: answers);

        /// <summary>A run that has ended.</summary>
        public async Task<long> TaskAsync(CancellationToken ct)
        {
            var id = await ClaimAsync(ct);
            await EndAsync(id, AgentTaskStatus.Succeeded, T0, ct);
            return id;
        }

        public async Task<long> ClaimAsync(CancellationToken ct)
        {
            var (task, _) = await Tasks.EnqueueAsync(New(), T0, ct);
            await Db.ExecuteAsync($"UPDATE agent_tasks SET status = 'running' WHERE id = {task.Id}", ct);
            return task.Id;
        }

        public async Task EndAsync(long id, AgentTaskStatus status, DateTimeOffset at, CancellationToken ct, string? summary = "done", string? error = null, IReadOnlyList<string>? points = null, bool quiet = false)
        {
            await Db.ExecuteAsync($"UPDATE agent_tasks SET status = 'running' WHERE id = {id}", ct);
            var report = status == AgentTaskStatus.Succeeded ? new AgentReport(quiet, points ?? []) : null;
            Assert.True(await Tasks.CompleteAsync(id, new AgentTaskOutcome(status, summary, error, AgentUsage.Zero, 1, 0, "fake-model", Report: report), at, ct));
        }

        /// <summary>Asks in a run of its own, unless one is named.</summary>
        public async Task<WallAskOutcome> AskAsync(
            string text, CancellationToken ct, long? task = null, string workspace = "Shop", long? sameAs = null, bool blocking = false, string? why = null, DateTimeOffset? at = null) =>
            await Wall.AskAsync(
                new NewWallAsk(workspace, Agent.Id, Agent.Name, task ?? await TaskAsync(ct), text, WallAskSource.Tool, blocking, SameAs: sameAs, Why: why), at ?? T0, ct);

        public async Task<(WallAskResult, string?)> ResultAsync(string text, CancellationToken ct)
        {
            var outcome = await AskAsync(text, ct);
            return (outcome.Result, outcome.Question?.Answer);
        }

        public Task<string?> DecideAsync(long ask, WallAskVerdict verdict, CancellationToken ct, params long[] targets) => Wall.DecideAskAsync(ask, verdict, targets, null, T0, ct);

        public async Task<WallQuestion> QuestionAsync(string text, CancellationToken ct)
        {
            var ask = await AskAsync(text, ct);
            Assert.Null(await DecideAsync(ask.AskId!.Value, WallAskVerdict.New, ct));
            return (await Wall.GetQuestionAsync((await Wall.QuestionOfAskAsync(ask.AskId.Value, ct))!.Value, ct))!;
        }

        public async Task<(WallQuestionStatus, string?)> StateAsync(long id, CancellationToken ct)
        {
            var question = (await Wall.GetQuestionAsync(id, ct))!;
            return (question.Status, question.AnswerFailed);
        }

        public Task<IReadOnlyList<WallQuestion>> OpenAsync(CancellationToken ct, DateTimeOffset? at = null) => Wall.QuestionsAsync(new WallQuestionQuery([WallQuestionStatus.Open]), at ?? T0, ct);

        public async Task<long> PostAsync(string title, CancellationToken ct, long? task = null) =>
            await Wall.PostAsync(new NewWallPost("Shop", Agent.Id, Agent.Name, task ?? await TaskAsync(ct), WallPostKind.Done, title, string.Empty), T0, ct);

        public async Task<long> PublishAsync(string title, CancellationToken ct)
        {
            var id = await PostAsync(title, ct);
            Assert.Null(await Wall.DecidePostAsync(id, WallPostStatus.Published, null, null, T0, ct));
            return id;
        }

        public Task<IReadOnlyList<WallPost>> PublishedAsync(CancellationToken ct) => Wall.PostsAsync(new WallPostQuery([WallPostStatus.Published]), ct);

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
