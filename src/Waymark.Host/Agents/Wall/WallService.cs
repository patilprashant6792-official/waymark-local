using System.Globalization;
using System.Text;
using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;
using Waymark.Core.Settings;

namespace Waymark.Host.Agents.Wall;

/// <summary>What the owner's answer or comment became.</summary>
/// <param name="Task">The task that acts on it; null when it was refused, or kept without giving anyone work.</param>
public sealed record WallOutcome(bool Taken, string Message, AgentTask? Task = null);

/// <summary>
/// What the owner does on the wall: answers, comments, and what they close, mute, put off or judge otherwise than the agent that keeps the wall. Reading
/// goes to the store. Every act but looking is an audit row.
/// </summary>
public sealed class WallService(
    IWallStore wall,
    IAgentStore agents,
    IAgentTaskStore tasks,
    IAgentQueue queue,
    IConfigStore config,
    IAuditStore audit,
    IEventBus events,
    TimeProvider time,
    ILogger<WallService> logger)
{
    public const string StewardName = BuiltInAgents.NamePrefix + "memory-steward";

    /// <summary>How many of the agents that asked are tried before the answer is only kept.</summary>
    private const int AskersTried = 5;

    private const int AsksRead = 100;

    /// <summary>
    /// Gives the owner's answer as work to the agent that asked last and can take it: the next turn of the conversation it asked in when that can go on,
    /// otherwise a task of its own. When none of the askers can work any more the answer is kept, and told to whoever asks next.
    /// </summary>
    /// <param name="remember">Also hand it to the agent that keeps the memory, as a decision of the owner.</param>
    public async Task<WallOutcome> AnswerAsync(long questionId, string? answer, bool remember, CancellationToken ct)
    {
        var text = (answer ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return new WallOutcome(false, "Write what you decided first.");
        }

        if (await wall.GetQuestionAsync(questionId, ct) is not { } question)
        {
            return new WallOutcome(false, "This question is no longer kept.");
        }

        if (question.Status != WallQuestionStatus.Open)
        {
            var acting = question is { Status: WallQuestionStatus.Answered, AnswerTaskId: { } busy } ? await tasks.GetAsync(busy, ct) : null;
            return acting is null ? new WallOutcome(false, "This question is no longer open.") : new WallOutcome(true, $"You answered this already: task #{acting.Id} acts on it.", acting);
        }

        var asks = await wall.AsksAsync(questionId, AsksRead, ct);
        string? refusal = null;
        WallOutcome? given = null;
        foreach (var ask in asks.Where(ask => ask.AgentId is not null).DistinctBy(ask => ask.AgentId).Take(AskersTried))
        {
            // The whole message counts, not only what the owner typed.
            var prompt = PromptOf(question, ask, text);
            if (TooLong(prompt) is { } tooLong)
            {
                return new WallOutcome(false, tooLong);
            }

            var outcome = await GiveAsync(new NewAgentTask(ask.AgentId!.Value, prompt, question.Workspace, AgentTaskSources.Manual, Priority: AgentPriorities.Owner, Answers: new AgentWallAnswer(question.Id, text)), ask.TaskId, ct);
            if (outcome.Accepted)
            {
                given = new WallOutcome(true, outcome.Message, outcome.Task);
                break;
            }

            // Answered in another tab between the look and the write: the queue gave back the task that acts on it.
            if (outcome.Task is { } other && (await wall.GetQuestionAsync(questionId, ct))?.AnswerTaskId == other.Id)
            {
                return new WallOutcome(true, $"You answered this already: task #{other.Id} acts on it.", other);
            }

            if (outcome.Result is not (EnqueueResult.UnknownAgent or EnqueueResult.AgentDisabled or EnqueueResult.WorkspaceNotAllowed or EnqueueResult.Invalid))
            {
                return new WallOutcome(false, outcome.Message);
            }

            refusal ??= outcome.Result == EnqueueResult.UnknownAgent ? null : outcome.Message;
        }

        if (given is null)
        {
            // An agent that is only switched off could still do what follows from the answer: that is the owner's to decide, not lost in silence.
            if (refusal is not null)
            {
                return new WallOutcome(false, refusal);
            }

            if (!await wall.AnswerWithoutWorkAsync(questionId, text, time.GetUtcNow(), ct))
            {
                return new WallOutcome(false, "This question is no longer open.");
            }

            given = new WallOutcome(true, "Kept. The agents that asked are gone, so the next one that asks is told your answer.");
        }

        await AuditAsync("wall.question.answered", question.Workspace, $"question {questionId}{(given.Task is { } task ? $", #{task.Id}" : string.Empty)}", ct);
        if (remember && given.Task?.AgentName is not StewardName)
        {
            await RememberAsync(question, text, ct);
        }

        await events.PublishAsync(new WallChanged(WallChangeKind.OwnerActed));
        return given;
    }

    /// <summary>Whether an answer about this workspace can be handed to the agent that keeps its memory.</summary>
    public async Task<bool> CanRememberAsync(CancellationToken ct) => await agents.GetByNameAsync(StewardName, ct) is { IsBuiltIn: true, Settings.Enabled: true };

    /// <summary>Gives the agent the owner's comment as work; its answer appears under the post.</summary>
    /// <param name="retry">The comment that could not be answered, sent once more.</param>
    public async Task<WallOutcome> CommentAsync(long postId, string? comment, long? retry, CancellationToken ct)
    {
        var text = (comment ?? string.Empty).Trim();
        if (await wall.GetPostAsync(postId, ct) is not { } post)
        {
            return new WallOutcome(false, "This post is no longer kept.");
        }

        var thread = await wall.CommentsAsync([postId], ct);
        if (retry is { } id)
        {
            text = thread.FirstOrDefault(one => one.Id == id && one.ByOwner)?.Text ?? string.Empty;
        }

        if (text.Length == 0)
        {
            return new WallOutcome(false, "Write something first.");
        }

        if (post.AgentId is not { } agent)
        {
            return new WallOutcome(false, post.Kind == WallPostKind.System ? "This is Waymark's own word: there is no agent to answer it." : $"{post.AgentName} is gone, so nobody can answer this.");
        }

        var prompt = PromptOf(post, thread.Where(one => one.Id != retry), text);
        if (TooLong(prompt) is { } tooLong)
        {
            return new WallOutcome(false, tooLong);
        }

        // Goes on where the last answer under this post was given, so the agent remembers what it said there.
        var last = thread.LastOrDefault(one => one is { Status: WallCommentStatus.Reply, TaskId: not null })?.TaskId ?? post.TaskId;
        EnqueueOutcome outcome;
        try
        {
            outcome = await GiveAsync(new NewAgentTask(agent, prompt, post.Workspace, AgentTaskSources.Manual, Priority: AgentPriorities.Owner, Comments: new AgentWallComment(postId, text, retry)), last, ct);
        }
        catch (InvalidOperationException ex)
        {
            // Sent again in another tab, or removed, between the look and the write.
            return new WallOutcome(false, ex.Message);
        }

        if (!outcome.Accepted)
        {
            return new WallOutcome(false, outcome.Message);
        }

        await AuditAsync("wall.comment.sent", post.AgentName, $"post {postId}, #{outcome.Task?.Id}", ct);
        await events.PublishAsync(new WallChanged(WallChangeKind.OwnerActed));
        return new WallOutcome(true, outcome.Message, outcome.Task);
    }

    /// <summary>The owner says it is settled, without giving anyone work.</summary>
    public Task<bool> DismissAsync(long id, CancellationToken ct) => ChangeAsync("wall.question.dismissed", id, wall.SetQuestionStatusAsync(id, [WallQuestionStatus.Open], WallQuestionStatus.Dismissed, time.GetUtcNow(), ct), ct);

    /// <summary>The same for several at once, as one act; returns how many were still open.</summary>
    public async Task<int> DismissAllAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var settled = await wall.DismissAsync(ids, time.GetUtcNow(), ct);
        if (settled > 0)
        {
            await AuditAsync("wall.questions.dismissed", null, AgentWords.Count(settled, "question"), ct);
            await events.PublishAsync(new WallChanged(WallChangeKind.OwnerActed));
        }

        return settled;
    }
    public Task<bool> ReopenAsync(long id, CancellationToken ct) =>
        ChangeAsync("wall.question.reopened", id, wall.SetQuestionStatusAsync(id, [WallQuestionStatus.Dismissed, WallQuestionStatus.Resolved, WallQuestionStatus.Muted], WallQuestionStatus.Open, time.GetUtcNow(), ct), ct);

    /// <summary>Nobody asks this any more: agents are told to decide it themselves.</summary>
    public Task<bool> MuteAsync(long id, CancellationToken ct) => ChangeAsync("wall.question.muted", id, wall.SetQuestionStatusAsync(id, [WallQuestionStatus.Open], WallQuestionStatus.Muted, time.GetUtcNow(), ct), ct);

    public Task<bool> SnoozeAsync(long id, CancellationToken ct) => ChangeAsync("wall.question.snoozed", id, wall.SnoozeAsync(id, time.GetUtcNow() + WallRules.Snooze, ct), ct);

    /// <summary>Ends putting it off before its time.</summary>
    public Task<bool> WakeAsync(long id, CancellationToken ct) => ChangeAsync("wall.question.woken", id, wall.SnoozeAsync(id, null, ct), ct);

    /// <summary>One of the ways it was asked is a question of its own after all.</summary>
    public async Task<bool> SplitAsync(long askId, CancellationToken ct) =>
        await wall.SplitAsync(askId, time.GetUtcNow(), ct) is { } made && await ChangeAsync("wall.question.split", made, Task.FromResult(true), ct);

    /// <summary>The owner puts on the wall what was kept off it, or says that was right. Both are examples for the next verdicts.</summary>
    public async Task<bool> OverruleAsync(long postId, bool post, CancellationToken ct)
    {
        if (!await wall.OverruleAsync(postId, post, time.GetUtcNow(), ct))
        {
            return false;
        }

        await AuditAsync(post ? "wall.post.shown" : "wall.post.held_right", null, $"post {postId}", ct);
        await events.PublishAsync(new WallChanged(WallChangeKind.OwnerActed));
        return true;
    }

    /// <summary>Shows everything that waits as it was asked, points from before the wall included, instead of waiting for it to be sorted.</summary>
    public async Task<int> ShowAsTheyAreAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var shown = await wall.FallBackAsync(now, imported: true, now, ct);
        if (shown > 0)
        {
            await AuditAsync("wall.shown_unsorted", null, AgentWords.Count(shown, "report"), ct);
            await events.PublishAsync(new WallChanged(WallChangeKind.OwnerActed));
        }

        return shown;
    }

    /// <summary>Has the questions that were shown unsorted merged after all. Nothing happens while the agent that does it is off: they would only leave the wall.</summary>
    public async Task<int> SortAgainAsync(CancellationToken ct)
    {
        if (await agents.GetByNameAsync(WallRules.HeraldName, ct) is not { BuiltIn.Retired: false, Settings.Enabled: true })
        {
            return 0;
        }

        var taken = await wall.SortAgainAsync(ct);
        if (taken > 0)
        {
            await AuditAsync("wall.sorted_again", null, AgentWords.Count(taken, "question"), ct);
            await events.PublishAsync(new WallChanged(WallChangeKind.Submitted));
        }

        return taken;
    }
    /// <summary>Null when saved, otherwise why not.</summary>
    public async Task<string?> SaveHouseRulesAsync(string? rules, CancellationToken ct)
    {
        var text = (rules ?? string.Empty).Trim();
        if (text.Length > WallRules.MaxHouseRulesChars)
        {
            return $"At most {WallRules.MaxHouseRulesChars:N0} characters.";
        }

        await config.SetAsync(SettingScope.Global, SettingKeys.WallHouseRules, JsonSerializer.Serialize(text), AuthDefaults.AdminActor, ct);
        await AuditAsync("wall.rules_changed", SettingKeys.WallHouseRules, null, ct);
        return null;
    }

    /// <summary>The owner has seen the wall up to this event.</summary>
    public async Task SeenAsync(long no, CancellationToken ct)
    {
        if (await wall.MoveSeenAsync(no, time.GetUtcNow(), ct))
        {
            await events.PublishAsync(new WallChanged(WallChangeKind.Seen));
        }
    }

    /// <summary>What the agent is told: the question in its own words first, because a single run remembers nothing of what it asked.</summary>
    internal static string PromptOf(WallQuestion question, WallAsk ask, string answer)
    {
        var where = ask.TaskId is { } task ? string.Create(CultureInfo.InvariantCulture, $" in task #{task}") : string.Empty;
        var others = question.TimesAsked > 1 ? string.Create(CultureInfo.InvariantCulture, $" (question {question.Id}, asked in {question.TimesAsked} runs)") : string.Empty;
        var asOthers = string.Equals(ask.Text, question.Text, StringComparison.Ordinal) ? string.Empty : $"\nThe owner read it as:\n{question.Text}\n";
        return $"You asked the owner{where}{others}:\n{ask.Text}\n{asOthers}\nThe owner answers:\n{answer}\n\nDo what follows from this answer and say what you did. What the owner settled here is settled: do not ask it again.";
    }

    internal static string PromptOf(WallPost post, IEnumerable<WallComment> thread, string comment)
    {
        var text = new StringBuilder();
        text.Append("You reported this to the owner");
        if (post.TaskId is { } task)
        {
            text.Append(CultureInfo.InvariantCulture, $" in task #{task}");
        }

        text.Append(":\n").Append(post.Title);
        if (post.Body.Length > 0)
        {
            text.Append("\n\n").Append(post.Body);
        }

        foreach (var one in thread.TakeLast(6))
        {
            text.Append(one.ByOwner ? "\n\nThe owner wrote:\n" : "\n\nYou answered:\n").Append(WallRules.Cut(one.Text, WallRules.MaxBodyChars));
        }

        return text.Append("\n\nThe owner now writes:\n").Append(comment)
            .Append("\n\nAnswer them: your final message is shown under your report as your reply, so make it as short as the question allows and leave out how you found it. Do what they ask when they ask for something. Do not post about it again.")
            .ToString();
    }

    // The conversation it came from when that can go on, otherwise a task that stands alone.
    private async Task<EnqueueOutcome> GiveAsync(NewAgentTask task, long? from, CancellationToken ct)
    {
        var before = from is { } id ? await tasks.GetAsync(id, ct) : null;
        if (before?.ThreadId is { } thread && before.AgentId == task.AgentId)
        {
            var outcome = await queue.EnqueueAsync(task with { ThreadId = thread }, ct);
            if (outcome.Result != EnqueueResult.ConversationClosed)
            {
                return outcome;
            }
        }

        return await queue.EnqueueAsync(task, ct);
    }

    private static string? TooLong(string prompt) =>
        AgentRules.PromptError(prompt) is null ? null : $"That is {prompt.Length - AgentRules.MaxPromptLength:N0} characters too long, with the agent's own words around it. Shorten it.";

    private async Task RememberAsync(WallQuestion question, string answer, CancellationToken ct)
    {
        if (question.Workspace is null || await agents.GetByNameAsync(StewardName, ct) is not { IsBuiltIn: true, Settings.Enabled: true } steward)
        {
            return;
        }

        var prompt = $"The owner answered a question agents asked them in workspace '{question.Workspace}'.\nQuestion: {question.Text}\nThe owner's answer: {answer}\n\n" +
            "Record it as an owner decision when it settles something that holds from now on. When it only concerns this one time, or memory has it already, write nothing and say so.";
        var outcome = AgentRules.PromptError(prompt) is null ? await queue.EnqueueAsync(new NewAgentTask(steward.Id, prompt, question.Workspace, AgentTaskSources.Event, Priority: AgentPriorities.Normal), ct) : null;
        if (outcome is not { Accepted: true })
        {
            logger.LogInformation("The owner's answer to question {Question} was not handed to {Steward}: {Reason}", question.Id, StewardName, outcome?.Message ?? "it is too long");
        }
    }

    private async Task<bool> ChangeAsync(string action, long questionId, Task<bool> change, CancellationToken ct)
    {
        if (!await change)
        {
            return false;
        }

        await AuditAsync(action, (await wall.GetQuestionAsync(questionId, ct))?.Workspace, $"question {questionId}", ct);
        await events.PublishAsync(new WallChanged(WallChangeKind.OwnerActed));
        return true;
    }

    private async Task AuditAsync(string action, string? target, string? args, CancellationToken ct)
    {
        try
        {
            await audit.AppendAsync(AuditEntries.Create(time, AuditCategory.Config, action, AuthDefaults.AdminActor, target, args: args), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the audit row for {Action}", action);
        }
    }
}
