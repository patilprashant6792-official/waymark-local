using System.Globalization;
using System.Text;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Agents.Wall;

/// <summary>
/// What an agent says to the owner during its run, through the wall tool. Who asks, in which task and where, comes from the call's grant and never from
/// its words. The answer tells the agent at once when the owner settled the question before, so it can go on instead of waiting for a next run.
/// </summary>
public sealed class WallIntake(IWallStore wall, IWorkspaceStore workspaces, IEventBus events, TimeProvider time)
{
    public async Task<string> AskAsync(
        AgentGrant? grant, string? text, string? workspace, long? sameAs, bool blocking, IReadOnlyList<string>? options, string? why, long? replaces, CancellationToken ct)
    {
        var agent = Caller(grant);
        var question = WallRules.OneLine(text) ?? throw new ArgumentException("ask needs text: the question in one line, complete on its own.");
        if (question.Length > AgentReportRules.MaxPointChars)
        {
            throw new ArgumentException($"That question has {question.Length:N0} characters; at most {AgentReportRules.MaxPointChars:N0} fit. Ask one thing, and leave the background to your final message.");
        }

        var choices = (options ?? []).Select(WallRules.OneLine).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (choices.Count > WallRules.MaxOptions || choices.Any(choice => choice.Length > WallRules.MaxOptionChars))
        {
            throw new ArgumentException($"options takes at most {WallRules.MaxOptions} short answers of up to {WallRules.MaxOptionChars} characters.");
        }

        if (replaces is null && (await wall.CountOfRunAsync(agent.TaskId, ct).ConfigureAwait(false)).Asks >= WallRules.MaxAsksPerRun)
        {
            throw new AgentRefusedException($"This run asked the owner {WallRules.MaxAsksPerRun} things already, which is the most one run may. Decide the rest yourself, and say how in your final message.");
        }

        var place = await PlaceAsync(agent, workspace, ct).ConfigureAwait(false);
        var ask = new NewWallAsk(place, agent.AgentId, agent.AgentName, agent.TaskId, question, WallAskSource.Tool, blocking, choices, sameAs, replaces, WallRules.OneLine(why) is { } reason ? WallRules.Cut(reason, WallRules.MaxReasonChars) : null);
        var outcome = await wall.AskAsync(ask, time.GetUtcNow(), ct).ConfigureAwait(false);
        if (outcome.Result == WallAskResult.NoSuchQuestion)
        {
            throw new KeyNotFoundException($"There is no question {sameAs} in {(place is null ? "work without a workspace" : $"'{place}'")}. wall(action: 'open') lists them.");
        }

        await events.PublishAsync(new WallChanged(outcome.Result == WallAskResult.Filed ? WallChangeKind.Submitted : WallChangeKind.Decided)).ConfigureAwait(false);
        return Told(outcome, agent.TaskId);
    }

    public async Task<string> PostAsync(AgentGrant? grant, string? kind, string? title, string? text, string? workspace, CancellationToken ct)
    {
        var agent = Caller(grant);
        var line = WallRules.OneLine(title) ?? throw new ArgumentException("post needs title: what happened, in one line.");
        var body = (text ?? string.Empty).Trim();
        var (what, label) = (kind ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "done" => (WallPostKind.Done, WallPostLabel.News),
            "found" => (WallPostKind.Found, WallPostLabel.News),
            "warning" => (WallPostKind.Warning, WallPostLabel.News),
            "routine" => (WallPostKind.Done, WallPostLabel.Routine),
            "" => throw new ArgumentException("post needs kind: done, found or warning when it is news for the owner, routine for upkeep and checks."),
            _ => throw new ArgumentException($"Unknown kind '{kind}'. post accepts: done, found, warning, routine."),
        };
        if (line.Length > WallRules.MaxTitleChars || body.Length > WallRules.MaxBodyChars)
        {
            throw new ArgumentException($"A post has a title of at most {WallRules.MaxTitleChars} characters and a text of at most {WallRules.MaxBodyChars:N0}. Keep what the owner needs; your final message has room for the rest.");
        }

        // Routine is for the agent that sorts; news is what the owner reads as it stands, because nobody rewrites it.
        if (label == WallPostLabel.News && WallRules.MarkOfWork(line + "\n" + body) is { } mark)
        {
            throw new ArgumentException(
                $"Not filed yet: the owner cannot read '{mark}'. Say in plain words what it is and what it means for them, and post again; the reference goes into your final message. When it only matters to your own work, post it with kind 'routine'.");
        }

        if ((await wall.CountOfRunAsync(agent.TaskId, ct).ConfigureAwait(false)).Posts >= WallRules.MaxPostsPerRun)
        {
            throw new AgentRefusedException($"This run posted {WallRules.MaxPostsPerRun} times already. Put the rest in your final message.");
        }

        var place = await PlaceAsync(agent, workspace, ct).ConfigureAwait(false);
        await wall.PostAsync(new NewWallPost(place, agent.AgentId, agent.AgentName, agent.TaskId, what, line, body, label), time.GetUtcNow(), ct).ConfigureAwait(false);
        return $"Filed. {WallRules.HeraldName} reviews it when this run has ended well, and puts it on the wall if it is worth the owner's time. Do not post it again.";
    }

    public async Task<string> OpenAsync(AgentGrant? grant, string? workspace, CancellationToken ct)
    {
        var agent = Caller(grant);
        var place = await PlaceAsync(agent, workspace, ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var brief = await wall.BriefAsync(place, WallStoreLimits.Open, WallStoreLimits.Answered, now - WallRules.AnswerHolds, now, ct).ConfigureAwait(false);
        var text = new StringBuilder();
        text.AppendLine(brief.Open.Count == 0 ? "Nothing waits for the owner here." : "Waiting for the owner:");
        foreach (var question in brief.Open)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- {question.Id}: {question.Text} (asked in {AgentWords.Count(question.TimesAsked, "run")})");
        }

        if (brief.Answered.Count > 0)
        {
            text.AppendLine("Answered by the owner:");
            foreach (var question in brief.Answered)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"- {question.Id}: {question.Text} → {question.Answer}");
            }
        }

        return text.ToString().TrimEnd();
    }

    private static AgentGrant Caller(AgentGrant? grant) =>
        grant ?? throw new AgentRefusedException("The wall is where Waymark's own background agents report to the owner. You talk with the owner yourself.");

    /// <summary>The workspace it is about: the task's own when it has one, otherwise the one the agent names. The pipeline has checked that the agent may name it.</summary>
    private async Task<string?> PlaceAsync(AgentGrant grant, string? workspace, CancellationToken ct)
    {
        if (grant.Workspaces is { Count: 1 } only)
        {
            return only.First();
        }

        if (string.IsNullOrWhiteSpace(workspace))
        {
            return null;
        }

        return (await workspaces.GetByNameAsync(workspace.Trim(), ct).ConfigureAwait(false))?.Name ?? throw new KeyNotFoundException($"There is no workspace named '{workspace.Trim()}'.");
    }

    private static string Told(WallAskOutcome outcome, long taskId)
    {
        var question = outcome.Question;
        return outcome.Result switch
        {
            WallAskResult.Filed => $"Filed as ask {outcome.AskId}. The owner answers in their own time, and the answer comes back as a new task. Go on with what does not depend on it.",
            WallAskResult.Counted or WallAskResult.Reopened =>
                $"The owner has this already, as question {question!.Id}, now asked in {AgentWords.Count(question.TimesAsked, "run")}: {question.Text}\nGo on with what does not depend on it.",
            WallAskResult.BeingAnswered when question!.AnswerTaskId == taskId =>
                $"This is the question you were given the owner's answer to: {question.Answer}\nAct on that. Only when it truly leaves the question open, ask again with why.",
            WallAskResult.BeingAnswered => $"The owner answered this, and task #{question!.AnswerTaskId} acts on it: {question.Answer}\nTake that as settled.",
            WallAskResult.Settled => $"The owner settled this before: {question!.Answer ?? "they marked it as done."}\nAct on that. When something new makes it a question again, ask with why.",
            WallAskResult.Dismissed => "The owner closed this question without an answer. Take the safest choice yourself and name it in your final message.",
            WallAskResult.Muted => "The owner does not want to be asked this. Take the safest choice yourself and name it in your final message.",
            WallAskResult.NotQuestion => "This was judged before to ask nothing of the owner. Put it in your final message.",
            _ => throw new InvalidOperationException($"Unexpected result {outcome.Result}."),
        };
    }

    private static class WallStoreLimits
    {
        public const int Open = 40;
        public const int Answered = 20;
    }
}
