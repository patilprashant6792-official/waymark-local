using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Ui;

namespace Waymark.Host.Ui;

/// <summary>One agent in the row of faces above the wall.</summary>
/// <param name="App">The id of the connector it works in; null for an agent of no app.</param>
/// <param name="Waiting">Its questions that wait for the owner.</param>
/// <param name="Failed">Its last run failed.</param>
/// <param name="Working">It works now.</param>
/// <param name="Fresh">It reported since the owner looked last.</param>
public sealed record WallMember(long Id, string Name, string? App, int Waiting, bool Failed, bool Working = false, bool Fresh = false)
{
    public string Title => Waiting > 0 ? $"{AgentWords.Count(Waiting, "question")} from {Name} for you"
        : Working ? $"{Name} works now. Press for only what it reports"
        : Failed ? $"The last run of {Name} failed"
        : Fresh ? $"{Name} has something new"
        : $"Only what {Name} reports";

    /// <summary>The ring around its face. What it does now goes before how its last run ended.</summary>
    public string? Ring => Working ? "work" : Failed ? "fail" : Waiting > 0 ? "need" : Fresh ? "fresh" : null;
}

/// <summary>How the wall reads: its first sentence, who asked how often, and what a post is. Pure, so it is tested on its own.</summary>
public static class WallView
{
    /// <summary>Asked this often, a question stands out from the others.</summary>
    private const int Often = 10;

    private const int LongBody = 420;
    private const int LongLines = 8;
    private const int CommentsShown = 2;

    /// <summary>What waits and what is new, in one sentence.</summary>
    /// <param name="open">Questions that wait for the owner.</param>
    /// <param name="fresh">Posts and replies since they looked last.</param>
    /// <param name="sorting">Something came in and is not sorted yet.</param>
    public static string Headline(int open, int fresh, bool empty, bool sorting = false) => (open, fresh) switch
    {
        (0, 0) when empty && sorting => "The first news is in and waits to be sorted.",
        (0, 0) when empty => "Nothing has come in yet. What your agents ask and achieve shows up here.",
        (0, 0) => "You are up to date. Nobody waits for you.",
        (0, _) => $"{AgentWords.Count(fresh, "report is", "reports are")} new. Nobody waits for you.",
        (_, 0) => $"{Questions(open)} for you.",
        _ => $"{Questions(open)} for you, and {AgentWords.Count(fresh, "report is", "reports are")} new.",
    };

    /// <summary>The day in one line, as the way to the trail: "31 runs today, 27 of them quiet".</summary>
    public static string Today(AgentTrailCount count)
    {
        ArgumentNullException.ThrowIfNull(count);
        var runs = count.Runs == 0 ? "No run ended today" : $"{AgentWords.Count(count.Runs, "run")} today";
        return count.Quiet switch
        {
            0 => runs,
            var quiet when quiet == count.Runs => $"{runs}, {(quiet == 1 ? "a quiet one" : "all quiet")}",
            var quiet => string.Create(CultureInfo.InvariantCulture, $"{runs}, {quiet} of them quiet"),
        };
    }

    /// <summary>"Asked 7 times", as the question's label.</summary>
    public static string Asked(WallQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        return question.TimesAsked > 1 ? string.Create(CultureInfo.InvariantCulture, $"Asked {question.TimesAsked} times") : "Asked once";
    }

    /// <summary>The look of that label: the more often it was asked, the more it stands out.</summary>
    public static string? AskedLook(WallQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        return question.TimesAsked >= Often ? "hot" : question.TimesAsked > 1 ? "warn" : null;
    }

    /// <summary>"5 questions, asked 43 times in all" beside the heading; without the times when each was asked once.</summary>
    public static string InAll(IReadOnlyCollection<WallQuestion> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        var times = open.Sum(question => question.TimesAsked);
        var many = AgentWords.Count(open.Count, "question");
        return times > open.Count ? string.Create(CultureInfo.InvariantCulture, $"{many}, asked {times} times in all") : many;
    }

    /// <summary>"and 2 more" after the agent that asked last; null when it is the only one.</summary>
    public static string? Others(IReadOnlyList<WallAsker> askers)
    {
        ArgumentNullException.ThrowIfNull(askers);
        return askers.Count > 1 ? string.Create(CultureInfo.InvariantCulture, $" and {askers.Count - 1} more") : null;
    }

    /// <summary>Why the run of a report was made: "on its own, refine-memory", "asked by Claude".</summary>
    public static string Why(AgentTask task, IReadOnlyList<AgentJob> jobs, IReadOnlyDictionary<string, string> clients)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Source switch
        {
            AgentTaskSources.Schedule => $"on its own, {AgentChatView.RoutineTitle(task.Source, task.JobId, jobs)}",
            AgentTaskSources.Event => "woken by Waymark",
            AgentTaskSources.Manual => "asked by you",
            _ => $"asked by {AgentChatView.AskerName(task.Source, task.RequestedBy, clients)}",
        };
    }

    /// <summary>What a run took: "26 calls · 32 s · $0.015", or its tokens when it ran before costs were kept.</summary>
    public static string Took(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var parts = new List<string>(3) { AgentTrailView.CallsText(task) };
        if (task is { StartedUtc: not null, FinishedUtc: { } ended })
        {
            parts.Add(AgentsView.Duration(task, ended));
        }

        if (task.Cost is { } cost)
        {
            parts.Add(MoneyText.Of(cost));
        }
        else if (task.Usage.Counted > 0)
        {
            parts.Add($"{AgentsView.Tokens(task.Usage.Counted)} tokens");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>One thing that is new, as the list under the header's button heads it.</summary>
    public static string News(WallEvent one)
    {
        ArgumentNullException.ThrowIfNull(one);
        return one.Kind switch
        {
            WallEventKind.Post => $"{one.AgentName} reported",
            WallEventKind.Question => one.Blocking ? $"{one.AgentName} asks, and waits for you" : $"{one.AgentName} asks",
            WallEventKind.Repeat => string.Create(CultureInfo.InvariantCulture, $"Asked {one.TimesAsked} times now"),
            WallEventKind.Reply => $"{one.AgentName} replied to you",
            WallEventKind.ReplyFailed => $"{one.AgentName} could not reply",
            _ => "Your answer did not settle it",
        };
    }

    /// <summary>Where it stands on the wall.</summary>
    public static string NewsHref(WallEvent one)
    {
        ArgumentNullException.ThrowIfNull(one);
        return one.PostId is { } post ? AgentSections.PostHref(post) : one.QuestionId is { } question ? AgentSections.QuestionHref(question) : AgentSections.Wall;
    }

    /// <summary>The agents that ask, work, failed last or reported: those that wait for the owner first, then those at work and those with something new.</summary>
    /// <param name="waiting">Open questions by agent.</param>
    /// <param name="reported">The agents with a report on the wall.</param>
    /// <param name="apps">The ids of the connectors by their number.</param>
    /// <param name="who">The one the wall is narrowed to: always among them, so its filter can be taken off.</param>
    /// <param name="fresh">The agents with a report the owner has not seen.</param>
    public static IReadOnlyList<WallMember> Members(IReadOnlyList<AgentOverviewRow> rows, IReadOnlyDictionary<long, int> waiting, IReadOnlyCollection<long> reported, IReadOnlyDictionary<long, string> apps, long? who,
        IReadOnlyCollection<long>? fresh = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(waiting);
        ArgumentNullException.ThrowIfNull(reported);
        ArgumentNullException.ThrowIfNull(apps);
        return
        [
            .. rows.Select(row => new WallMember(row.Agent.Id, row.Agent.Name, row.Agent.ConnectorId is { } app ? apps.GetValueOrDefault(app) : null,
                    waiting.GetValueOrDefault(row.Agent.Id), row.Agent.Settings.Enabled && row.Summary.LastStatus == AgentTaskStatus.Failed,
                    row.Summary.Running > 0, fresh?.Contains(row.Agent.Id) == true))
                .Where(member => member.Waiting > 0 || member.Working || member.Failed || member.Id == who || reported.Contains(member.Id))
                .OrderByDescending(member => member.Waiting).ThenByDescending(member => member.Working).ThenByDescending(member => member.Fresh).ThenBy(member => member.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <summary>The name under a face, where there is little room: Waymark's own agents without the letters they all begin with.</summary>
    public static string ShortName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length > BuiltInAgents.NamePrefix.Length && name.StartsWith(BuiltInAgents.NamePrefix, StringComparison.Ordinal) ? name[BuiltInAgents.NamePrefix.Length..] : name;
    }

    /// <summary>How long ago, while that says more than a date.</summary>
    public static string When(DateTimeOffset moment, DateTimeOffset now) => now - moment < TimeSpan.FromDays(2) ? DisplayFormat.Ago(moment, now) : DisplayFormat.DayAndClock(moment);

    /// <summary>How many of the first comments are folded away: the last two stay, and a reply never stands without the comment it answers.</summary>
    public static int Folded(IReadOnlyList<WallComment> comments)
    {
        ArgumentNullException.ThrowIfNull(comments);
        var first = Math.Max(0, comments.Count - CommentsShown);
        while (first > 0 && !comments[first].ByOwner)
        {
            first--;
        }

        return first;
    }

    /// <summary>What a report says below its title. Some begin with the title once more, and nobody reads it twice.</summary>
    public static string Rest(WallPost post)
    {
        ArgumentNullException.ThrowIfNull(post);
        var body = post.Body.Trim();
        var end = body.IndexOf('\n', StringComparison.Ordinal);
        var first = end < 0 ? body : body[..end];
        return string.Equals(Plain(first), Plain(post.Title), StringComparison.OrdinalIgnoreCase) ? (end < 0 ? string.Empty : body[end..].Trim()) : body;

        static string Plain(string line) => line.Trim().TrimStart('#').Trim(' ', '*', '.');
    }

    /// <summary>What a post is, when it is more than work that was done.</summary>
    public static (string Text, Tone Tone)? Kind(WallPostKind kind) => kind switch
    {
        WallPostKind.Found => ("Found", Tone.Info),
        WallPostKind.Warning => ("Warning", Tone.Warn),
        _ => null,
    };

    public static bool IsLong(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return body.Length > LongBody || body.AsSpan().Count('\n') >= LongLines;
    }

    /// <summary>Why a report is not on the wall.</summary>
    public static string OffTheWall(WallPost post)
    {
        ArgumentNullException.ThrowIfNull(post);
        var reason = post.Reason ?? "No reason was given.";
        return post.Status == WallPostStatus.Joined ? $"Part of another report: {reason}" : reason;
    }

    /// <summary>What one run left on the wall, for its entry on the trail; null when it left nothing.</summary>
    public static string? Marks(WallRunMarks? marks)
    {
        if (marks is null)
        {
            return null;
        }

        var parts = new List<string>(3);
        if (marks.Posted)
        {
            parts.Add("on the wall");
        }

        if (marks.Asked > 0)
        {
            parts.Add($"asked you {AgentWords.Count(marks.Asked, "thing")}");
        }

        if (marks.Repeated > 0)
        {
            parts.Add(marks.Repeated == 1 ? "needs an answer you were asked for already" : string.Create(CultureInfo.InvariantCulture, $"needs {marks.Repeated} answers you were asked for already"));
        }

        if (parts.Count == 0)
        {
            return null;
        }

        var text = string.Join(", ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>The words of the wall's button in the header, for screen readers.</summary>
    public static string BellLabel(WallCounts counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        var fresh = counts.NewEvents == 0 ? "nothing new" : AgentWords.Count(counts.NewEvents, "new thing");
        return $"Wall: {fresh}, {(counts.OpenQuestions == 0 ? "no question waits for you" : $"{Questions(counts.OpenQuestions).ToLowerInvariant()} for you")}";
    }

    private static string Questions(int open) => AgentWords.Count(open, "question waits", "questions wait");
}
