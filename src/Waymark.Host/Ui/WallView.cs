using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Ui;

namespace Waymark.Host.Ui;

/// <summary>One agent in the row above the wall.</summary>
/// <param name="App">The id of the connector it works in; null for an agent of no app.</param>
/// <param name="Waiting">Its questions that wait for the owner.</param>
/// <param name="Failed">Its last run failed.</param>
public sealed record WallMember(long Id, string Name, string? App, int Waiting, bool Working, bool Failed)
{
    public string Title => Waiting > 0 ? $"{AgentWords.Count(Waiting, "question")} from {Name} for you" : Working ? $"{Name} is working" : Failed ? $"The last run of {Name} failed" : $"Only what {Name} reports";
}

/// <summary>How the wall reads: its first sentence, who asked how often, and what a post is. Pure, so it is tested on its own.</summary>
public static class WallView
{
    /// <summary>Asked this often, a question stands out from the others.</summary>
    private const int Often = 10;

    private const int LongBody = 420;
    private const int LongLines = 8;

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

    /// <summary>What went on beside the wall: "31 runs since 30 Dec 20:28, 27 of them quiet"; null when nothing did.</summary>
    /// <param name="since">When the owner was on the trail last; null on a first visit, which counts the last day.</param>
    public static string? Runs(DateTimeOffset? since, AgentTrailCount count)
    {
        ArgumentNullException.ThrowIfNull(count);
        if (count.Runs == 0)
        {
            return null;
        }

        var runs = $"{AgentWords.Count(count.Runs, "run")} {(since is { } at ? $"since {DisplayFormat.DayAndClock(at)}" : "in the last day")}";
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

    /// <summary>What a run took: "26 calls · 32 s · 56.3k tokens".</summary>
    public static string Took(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var parts = new List<string>(3) { AgentTrailView.CallsText(task) };
        if (task is { StartedUtc: not null, FinishedUtc: { } ended })
        {
            parts.Add(AgentsView.Duration(task, ended));
        }

        if (task.Usage.Counted > 0)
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

    /// <summary>The agents that ask, work, failed last or reported, those that wait for the owner first.</summary>
    /// <param name="waiting">Open questions by agent.</param>
    /// <param name="reported">The agents with a report on the wall.</param>
    /// <param name="apps">The ids of the connectors by their number.</param>
    /// <param name="who">The one the wall is narrowed to: always among them, so its filter can be taken off.</param>
    public static IReadOnlyList<WallMember> Members(IReadOnlyList<AgentOverviewRow> rows, IReadOnlyDictionary<long, int> waiting, IReadOnlyCollection<long> reported, IReadOnlyDictionary<long, string> apps, long? who)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(waiting);
        ArgumentNullException.ThrowIfNull(reported);
        ArgumentNullException.ThrowIfNull(apps);
        return
        [
            .. rows.Select(row => (row.Agent, Member: new WallMember(row.Agent.Id, row.Agent.Name, row.Agent.ConnectorId is { } app ? apps.GetValueOrDefault(app) : null,
                    waiting.GetValueOrDefault(row.Agent.Id), row.Summary.Running > 0, row.Agent.Settings.Enabled && row.Summary.LastStatus == AgentTaskStatus.Failed)))
                .Where(one => one.Member.Waiting > 0 || one.Member.Working || one.Member.Failed || one.Member.Id == who || reported.Contains(one.Member.Id))
                .Select(one => one.Member)
                .OrderByDescending(member => member.Waiting).ThenByDescending(member => member.Working).ThenBy(member => member.Name, StringComparer.OrdinalIgnoreCase),
        ];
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
