using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Settings;

namespace Waymark.Host.Agents.Wall;

/// <summary>One verdict of the agent that keeps the wall.</summary>
public sealed record WallDecision(
    [property: Description("The number as wall_review shows it, such as 'a12' for an ask or 'p7' for a report")] string Item,
    [property: Description("For an ask: new, same, restates or not_a_question. For a report: publish, hold or join")] string Verdict,
    [property: Description("same: the one question it is ('q5', or 'a12' for an ask you made a question before). restates: every question it repeats. join: the published report of the same run or work ('p3')")] IReadOnlyList<string>? Targets = null,
    [property: Description("Why, in a few words the owner can read. Needed for not_a_question, hold and join")] string? Reason = null);

/// <summary>
/// What the agent that keeps the wall reads and decides. It only sorts: it cannot change a word of what was asked or reported, answer for the owner, or
/// close a question. Only its own grant reaches this.
/// </summary>
public sealed partial class WallReviewDesk(
    IWallStore wall, IAgentTrailStore trail, IAgentStore agents, IConfigStore config, IEventBus events, TimeProvider time, ILogger<WallReviewDesk> logger)
{
    private const int ShowAllUpTo = 12;
    private const int Closest = 6;
    private const int Examples = 6;
    private const int LatelyShown = 15;
    private const int MaxSaidChars = 60;

    public async Task<string> ReviewAsync(AgentGrant? grant, CancellationToken ct)
    {
        EnsureHerald(grant);
        var now = time.GetUtcNow();
        var waiting = await wall.WaitingAsync(WallRules.ReviewSize, ct).ConfigureAwait(false);
        if (waiting.Asks.Count == 0 && waiting.Posts.Count == 0)
        {
            return "Nothing waits for a verdict. You are done.";
        }

        var text = new StringBuilder();
        if (await HouseRulesAsync(ct).ConfigureAwait(false) is { Length: > 0 } rules)
        {
            text.AppendLine("THE OWNER'S RULES for this wall. They go before your general ones:").AppendLine(rules).AppendLine();
        }

        await AppendAsksAsync(text, waiting.Asks, now, ct).ConfigureAwait(false);
        await AppendPostsAsync(text, waiting.Posts, ct).ConfigureAwait(false);
        return text.ToString().TrimEnd();
    }

    public async Task<string> DecideAsync(AgentGrant? grant, IReadOnlyList<WallDecision>? decisions, CancellationToken ct)
    {
        EnsureHerald(grant);
        if (decisions is not { Count: > 0 })
        {
            throw new ArgumentException("decisions is empty. Give one entry for every item wall_review shows.");
        }

        var now = time.GetUtcNow();
        var text = new StringBuilder();
        var changed = false;
        // New ones first: another entry of the same call may name them.
        foreach (var decision in decisions.OrderBy(decision => VerdictOf(decision) is "new" or "publish" ? 0 : 1))
        {
            var problem = await DecideOneAsync(decision, now, ct).ConfigureAwait(false);
            changed |= problem is null;
            var made = problem is null && VerdictOf(decision) == "new" && Number(decision.Item, 'a') is { } ask ? await wall.QuestionOfAskAsync(ask, ct).ConfigureAwait(false) : null;
            text.AppendLine(CultureInfo.InvariantCulture, $"{decision.Item}: {problem ?? (made is null ? "done" : $"done, it is q{made}")}");
        }

        if (changed)
        {
            await events.PublishAsync(new WallChanged(WallChangeKind.Decided)).ConfigureAwait(false);
        }

        var left = await wall.CountWaitingAsync(ct).ConfigureAwait(false);
        text.Append(left == 0 ? "Nothing waits any more. You are done." : string.Create(CultureInfo.InvariantCulture, $"{left} still wait: call wall_review."));
        return text.ToString();
    }

    /// <summary>What the owner wants on their wall, in their own words; empty when they said nothing.</summary>
    public async Task<string> HouseRulesAsync(CancellationToken ct)
    {
        var saved = await config.GetAsync(SettingScope.Global, SettingKeys.WallHouseRules, ct).ConfigureAwait(false);
        if (saved is null)
        {
            return string.Empty;
        }

        try
        {
            return JsonSerializer.Deserialize<string>(saved.ValueJson) ?? string.Empty;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The owner's rules for the wall could not be read; reports are judged without them");
            return string.Empty;
        }
    }

    private async Task<string?> DecideOneAsync(WallDecision decision, DateTimeOffset now, CancellationToken ct)
    {
        var verdict = VerdictOf(decision);
        var reason = await ReadableAsync(decision.Reason, ct).ConfigureAwait(false);
        if (reason is null && verdict is "not_a_question" or "hold" or "join")
        {
            return $"{verdict} needs a reason the owner can read.";
        }

        if (Number(decision.Item, 'a') is { } ask)
        {
            WallAskVerdict? asked = verdict switch
            {
                "new" => WallAskVerdict.New,
                "same" => WallAskVerdict.Same,
                "restates" => WallAskVerdict.Restated,
                "not_a_question" => WallAskVerdict.NotQuestion,
                _ => null,
            };
            if (asked is not { } known)
            {
                return $"'{decision.Verdict}' is no verdict on an ask: new, same, restates or not_a_question.";
            }

            var targets = new List<long>();
            foreach (var target in known is WallAskVerdict.Same or WallAskVerdict.Restated ? decision.Targets ?? [] : [])
            {
                var id = Number(target, 'q') ?? (Number(target, 'a') is { } other ? await wall.QuestionOfAskAsync(other, ct).ConfigureAwait(false) : null);
                if (id is null)
                {
                    return $"'{target}' is no question. Name one as 'q5', or an ask that became one as 'a12'.";
                }

                targets.Add(id.Value);
            }

            return await wall.DecideAskAsync(ask, known, targets, reason, now, ct).ConfigureAwait(false);
        }

        if (Number(decision.Item, 'p') is { } post)
        {
            return verdict switch
            {
                "publish" => await wall.DecidePostAsync(post, WallPostStatus.Published, null, reason, now, ct).ConfigureAwait(false),
                "hold" => await wall.DecidePostAsync(post, WallPostStatus.Held, null, reason, now, ct).ConfigureAwait(false),
                "join" => decision.Targets is [var into] && Number(into, 'p') is { } joined
                    ? await wall.DecidePostAsync(post, WallPostStatus.Joined, joined, reason, now, ct).ConfigureAwait(false)
                    : "join needs the one published report it belongs to in targets, such as 'p3'.",
                _ => $"'{decision.Verdict}' is no verdict on a report: publish, hold or join.",
            };
        }

        return $"'{decision.Item}' is no item. Use the numbers wall_review shows: 'a12' for an ask, 'p7' for a report.";
    }

    /// <summary>
    /// A reason with what its numbers stand for: the owner never sees the numbers of a review. A small model writes them however often it is told not to,
    /// and asking it again would cost a run for a few words.
    /// </summary>
    private async Task<string?> ReadableAsync(string? reason, CancellationToken ct)
    {
        if (WallRules.OneLine(reason) is not { } line)
        {
            return null;
        }

        foreach (var item in ItemNumber().Matches(line).Select(match => match.Value).Distinct(StringComparer.Ordinal))
        {
            var said = Number(item, 'p') is { } post
                ? (await wall.GetPostAsync(post, ct).ConfigureAwait(false))?.Title
                : Number(item, 'q') is { } question ? (await wall.GetQuestionAsync(question, ct).ConfigureAwait(false))?.Text : null;
            if (said is not null)
            {
                line = Regex.Replace(line, $@"\b{item}\b", _ => $"\u201c{WallRules.Cut(said, MaxSaidChars)}\u201d", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            }
        }

        return WallRules.Cut(line, WallRules.MaxReasonChars);
    }

    // Small letters only: Q3 is a quarter.
    [GeneratedRegex(@"\b[pq]\d+\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex ItemNumber();

    private async Task AppendAsksAsync(StringBuilder text, IReadOnlyList<WallAsk> asks, DateTimeOffset now, CancellationToken ct)
    {
        if (asks.Count == 0)
        {
            return;
        }

        var all = await wall.QuestionsAsync(
            new WallQuestionQuery([WallQuestionStatus.Open, WallQuestionStatus.Answered, WallQuestionStatus.Muted, WallQuestionStatus.Resolved, WallQuestionStatus.Dismissed], Limit: 500, WithSnoozed: true), now, ct).ConfigureAwait(false);
        var known = all.Where(question => question.ClosedUtc is not { } closed || closed >= now - WallRules.AnswerHolds).ToLookup(question => question.Workspace, StringComparer.OrdinalIgnoreCase);
        foreach (var place in asks.GroupBy(ask => ask.Workspace, StringComparer.OrdinalIgnoreCase))
        {
            var questions = known[place.Key].ToList();
            var shown = questions.Count <= ShowAllUpTo
                ? questions
                : [.. place.SelectMany(ask => WallRules.Candidates(ask.Text, questions, Closest)).DistinctBy(question => question.Id).OrderBy(question => question.Id)];
            text.AppendLine(CultureInfo.InvariantCulture, $"## Asks in {place.Key ?? "no workspace"}");
            text.AppendLine(shown.Count == 0 ? "No question is close to these." : questions.Count == shown.Count ? "The questions there are:" : "The questions closest to these:");
            foreach (var question in shown)
            {
                var state = question.Status == WallQuestionStatus.Open ? string.Empty : $", {question.Status.ToString().ToLowerInvariant()}";
                text.AppendLine(CultureInfo.InvariantCulture, $"- q{question.Id} (asked {question.TimesAsked}×{state}): {question.Text}{(question.Answer is { } answer ? $" → {WallRules.Cut(answer, WallRules.BriefChars)}" : string.Empty)}");
            }

            text.AppendLine("Waiting for a verdict:");
            foreach (var ask in place)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"- a{ask.Id} from {ask.AgentName}{(ask.Blocking ? ", holds up work" : string.Empty)}: {ask.Text}");
            }

            text.AppendLine();
        }
    }

    private async Task AppendPostsAsync(StringBuilder text, IReadOnlyList<WallPost> posts, CancellationToken ct)
    {
        if (posts.Count == 0)
        {
            return;
        }

        var examples = await wall.OverrulesAsync(Examples, ct).ConfigureAwait(false);
        if (examples.Count > 0)
        {
            text.AppendLine("How the owner judged reports that were kept off the wall:");
            foreach (var example in examples)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"- {(example.OwnerVerdict == true ? "should have been on it" : "right to keep off")}: {example.Title}");
            }

            text.AppendLine();
        }

        var runs = (await trail.ListByTasksAsync([.. posts.Select(post => post.TaskId).OfType<long>().Distinct()], ct).ConfigureAwait(false)).ToDictionary(run => run.Task.Id, run => run.Task);
        // Every update is weighed against these: what the owner read lately, by whichever agent, is no news to them.
        var lately = await wall.PostsAsync(new WallPostQuery([WallPostStatus.Published], Limit: LatelyShown), ct).ConfigureAwait(false);
        text.AppendLine(lately.Count == 0 ? "Nothing is on the wall yet." : "The last reports on the wall, the newest first:");
        foreach (var other in lately)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- p{other.Id} by {other.AgentName} in {other.Workspace ?? "no workspace"}, {other.PublishedUtc ?? other.SubmittedUtc:yyyy-MM-dd HH:mm} UTC: {other.Title}");
        }

        text.AppendLine();
        var senders = posts.Select(post => post.AgentId).OfType<long>().ToHashSet();
        foreach (var agent in (await agents.ListAsync(ct).ConfigureAwait(false)).Where(agent => senders.Contains(agent.Id) && agent.Settings.News.Length > 0))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"What counts as news from {agent.Name}:").Append("  ").AppendLine(agent.Settings.News.ReplaceLineEndings("\n  ")).AppendLine();
        }

        text.AppendLine("## Reports");
        foreach (var post in posts)
        {
            var run = post.TaskId is { } id ? runs.GetValueOrDefault(id) : null;
            var facts = run is null ? string.Empty : $", {AgentWords.Count(run.ToolCalls, "call")}, started by {(run.Source is AgentTaskSources.Schedule or AgentTaskSources.Event ? "itself" : "a request")}";
            text.AppendLine(CultureInfo.InvariantCulture, $"- p{post.Id} from {post.AgentName} in {post.Workspace ?? "no workspace"}, {CalledBy(post)}{facts}: {post.Title}");
            if (post.Body.Length > 0)
            {
                text.Append("  ").AppendLine(post.Body.ReplaceLineEndings("\n  "));
            }

            if (lately.Where(other => other.TaskId is not null && other.TaskId == post.TaskId).ToList() is { Count: > 0 } same)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"  the same run is on the wall with {string.Join(", ", same.Select(other => $"p{other.Id}"))}");
            }
        }
    }

    private static string CalledBy(WallPost post) => post.Label switch
    {
        WallPostLabel.Routine => "called routine",
        WallPostLabel.News => $"called news ({post.Kind.ToString().ToLowerInvariant()})",
        _ => "not labelled",
    };
    private static void EnsureHerald(AgentGrant? grant)
    {
        if (grant is null || !WallRules.IsHerald(grant.AgentName))
        {
            throw new AgentRefusedException($"Only {WallRules.HeraldName} sorts what goes on the wall.");
        }
    }

    private static string VerdictOf(WallDecision decision) => (decision.Verdict ?? string.Empty).Trim().ToLowerInvariant();

    private static long? Number(string? item, char kind)
    {
        var text = (item ?? string.Empty).Trim();
        return text.Length > 1 && char.ToLowerInvariant(text[0]) == kind && long.TryParse(text.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}
