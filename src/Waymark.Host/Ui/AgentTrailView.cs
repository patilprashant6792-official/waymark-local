using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Tools;
using Waymark.Host.Agents;

namespace Waymark.Host.Ui;

/// <summary>What one run did, from its transcript.</summary>
/// <param name="Cairn">Its calls as stones; null when it made none.</param>
/// <param name="Calls">The calls of its last start: a run that Waymark interrupted counts from where it began again.</param>
/// <param name="Changes">"5 notes saved"; null when it changed nothing.</param>
public sealed record AgentRunFacts(CairnDrawing? Cairn, int Calls, int Failed, string? Changes)
{
    public static AgentRunFacts None { get; } = new(null, 0, 0, null);
}

/// <summary>An entry of the trail: one run, or quiet checks that followed each other folded into one line.</summary>
/// <param name="Runs">In the order they ended, also inside a fold.</param>
/// <param name="Joined">The run just below it on the page, which ended just before, handed it this work.</param>
public sealed record AgentTrailItem(IReadOnlyList<AgentTrailRun> Runs, bool Folded, bool Joined)
{
    public AgentTrailRun Run => Runs[0];

    public long Key => Runs[0].No;
}

public enum AgentTrailStopKind
{
    /// <summary>Another day begins.</summary>
    Day,
    Run
}

/// <summary>One thing on the line of runs that ended.</summary>
/// <param name="Label">Everything the drawing says, in words.</param>
/// <param name="Gap">How much time passed since the one before, in five steps.</param>
/// <param name="Told">Its report stands on the page.</param>
public sealed record AgentTrailStop(AgentTrailStopKind Kind, string Title, string? Sub, string Label, int Gap = 0, string? Href = null, CairnDrawing? Cairn = null, bool Failed = false, bool Told = false, long? TaskId = null);

/// <summary>Work that has not begun: a task in the queue, or the next run of a job.</summary>
/// <param name="What">What it will do, or why it does not start.</param>
/// <param name="Held">Something keeps it from starting.</param>
public sealed record AgentTurnAhead(string Key, long AgentId, string Agent, string What, string When, string Href, bool Held);

/// <summary>How the trail of the Agents page reads: its headline, its entries, its line and the words of one run. Pure, so it is tested on its own.</summary>
public static class AgentTrailView
{
    private const int LeadChars = 320;
    private static readonly Dictionary<string, string> NoClients = [];
    private static readonly string[] Numbers = ["no", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];
    private static readonly TimeSpan[] Gaps = [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(40), TimeSpan.FromHours(3)];

    /// <param name="rows">Its whole transcript; the stones are the calls since it started last.</param>
    public static AgentRunFacts Facts(long taskId, IReadOnlyList<TranscriptRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var calls = CallsOf(rows);
        return calls.Count == 0 && rows.Count == 0
            ? AgentRunFacts.None
            : new AgentRunFacts(
                Cairn.Draw([.. calls.Select(call => new CairnStone(ToolGroups.Of(call.Tool), call.IsError))], taskId),
                calls.Count,
                calls.Count(call => call.IsError),
                AgentsView.TaskChanges(rows));
    }

    /// <summary>A warning for a run that says it is done although most of what it tried failed; null for every other.</summary>
    public static string? Care(AgentTask task, int failed, int calls)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Status == AgentTaskStatus.Succeeded && AgentReportRules.NeedsCare(failed, calls)
            ? string.Create(CultureInfo.InvariantCulture, $"{(failed == calls ? "All of its" : $"{failed} of its")} {calls} calls failed, so read this one with care.")
            : null;
    }

    public static string? Care(AgentTask task, IReadOnlyList<TranscriptRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var calls = CallsOf(rows);
        return Care(task, calls.Count(call => call.IsError), calls.Count);
    }

    /// <summary>What happened since the owner was here, in one sentence.</summary>
    /// <param name="first">There is no place yet: the page starts a day back.</param>
    /// <summary>What happened since the owner was here, in one sentence, with what it cost when that is known.</summary>
    /// <param name="cost">Of all those runs.</param>
    /// <param name="quiet">Of the quiet checks among them.</param>
    public static string Headline(AgentTrailCount count, bool first, DateTimeOffset? upTo, AgentCost? cost = null, AgentCost? quiet = null)
    {
        ArgumentNullException.ThrowIfNull(count);
        if (count.Runs == 0)
        {
            return upTo is { } last
                ? $"You have seen everything your agents did. Nothing new since {DisplayFormat.DayAndClock(last)}."
                : "Nobody has walked here yet. The first run leaves the first cairn.";
        }

        var start = $"{(first ? "In the last day" : "Since you were here")}, {Number(count.Agents)} {(count.Agents == 1 ? "agent" : "agents")} made";
        var toRead = count.Runs - count.Quiet;
        var (all, checks) = (For(cost), For(quiet));
        return (toRead, count.Quiet) switch
        {
            (_, 0) => $"{start} {AgentWords.Count(count.Runs, "run")}{all}.",
            (0, _) => $"{start} {AgentWords.Count(count.Quiet, "quiet check")}{all} that found nothing new.",
            _ => string.Create(CultureInfo.InvariantCulture, $"{start} {count.Runs} runs{all}: {toRead} to read and {AgentWords.Count(count.Quiet, "quiet check")}{checks} that found nothing new."),
        };

        static string For(AgentCost? one) => one is { Nanos: > 0 } ? " for " + MoneyText.Of(one) : string.Empty;
    }

    /// <summary>The same for a trail that shows only some runs.</summary>
    public static string FilteredHeadline(int shown, string? who, bool failed, string? query)
    {
        var words = query?.Trim();
        return (words, failed, who) switch
        {
            ({ Length: >= AgentChatView.MinQuery }, _, _) => shown == 0 ? $"No run mentions \u201c{words}\u201d." : $"{AgentWords.Count(shown, "run")} {(shown == 1 ? "mentions" : "mention")} \u201c{words}\u201d.",
            (_, true, _) => shown == 0 ? "No run failed today." : $"{Capital(shown)} {(shown == 1 ? "run" : "runs")} failed today.",
            _ => shown == 0 ? $"{who} did nothing on this stretch of the trail." : $"{who} made {AgentWords.Count(shown, "run")} on this stretch of the trail.",
        };
    }

    /// <summary>The runs as entries, the newest first: folding never moves one past another.</summary>
    /// <param name="runs">In the order they ended.</param>
    /// <param name="open">The task that is open for reading; it always stands on its own.</param>
    /// <param name="fold">False when the owner looks for something: then every run found is shown.</param>
    public static IReadOnlyList<AgentTrailItem> Items(IReadOnlyList<AgentTrailRun> runs, long? open, bool fold)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var items = new List<AgentTrailItem>();
        var quiet = new List<AgentTrailRun>();
        AgentTrailRun? before = null;
        foreach (var run in runs)
        {
            if (fold && run.Quiet && run.Task.Id != open)
            {
                quiet.Add(run);
                before = null;
                continue;
            }

            Fold();
            items.Add(new AgentTrailItem([run], false, before is not null && run.Task.ParentTaskId == before.Task.Id));
            before = run;
        }

        Fold();
        items.Reverse();
        return items;

        void Fold()
        {
            if (quiet.Count > 0)
            {
                items.Add(new AgentTrailItem([.. quiet], true, false));
                quiet.Clear();
            }
        }
    }

    public static string QuietText(IReadOnlyList<AgentTrailRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        return runs.Count == 1
            ? $"A quiet check by {runs[0].Task.AgentName}. Nothing new was found."
            : $"{Capital(runs.Count)} quiet checks. Nothing new was found.";
    }

    /// <summary>
    /// The first thing an answer says, for its entry: its first passage that is no heading and not the line of a quiet check, up to a few sentences.
    /// Null when it has no words.
    /// </summary>
    public static string? Lead(string? answer)
    {
        foreach (var block in AgentProse.Parse(answer))
        {
            if (block.Kind is ProseBlockKind.Code or ProseBlockKind.Table)
            {
                continue;
            }

            var lines = block.Kind == ProseBlockKind.Paragraph ? block.Lines.SkipWhile(IsHeading) : block.Lines.Take(1);
            var text = string.Join(' ', lines.Select(line => string.Concat(line.Select(span => span.Text)).Trim())).Trim();
            if (text.StartsWith(AgentReportRules.QuietLine, StringComparison.OrdinalIgnoreCase))
            {
                text = text[AgentReportRules.QuietLine.Length..].Trim();
            }

            if (text.Length > 0)
            {
                return Sentences(text);
            }
        }

        return null;
    }

    /// <summary>Why it ran, before what it ran for: "on its own," and "refine-memory"; "for you:" and the question.</summary>
    public static (string Why, string What) Reason(AgentTask task, IReadOnlyList<AgentJob> jobs, IReadOnlyDictionary<string, string> clients)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Source switch
        {
            AgentTaskSources.Schedule => ("on its own,", AgentChatView.RoutineTitle(task.Source, task.JobId, jobs)),
            AgentTaskSources.Event => ("woken by Waymark:", AgentChatView.Title(task.Prompt)),
            AgentTaskSources.Manual => ("for you:", AgentChatView.Title(task.Prompt)),
            _ => ($"for {AgentChatView.AskerName(task.Source, task.RequestedBy, clients)}:", AgentChatView.Title(task.Prompt)),
        };
    }

    /// <summary>When a run ended, as the trail counts: "19:44" and "29 Dec".</summary>
    public static (string Time, string Day) When(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var at = EndedAt(task).ToLocalTime();
        return (at.ToString("HH:mm", CultureInfo.InvariantCulture), at.ToString("d MMM", CultureInfo.InvariantCulture));
    }

    public static string WhenTitle(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.StartedUtc is { } started
            ? $"Started {DisplayFormat.DayAndClock(started)}, ended {DisplayFormat.DayAndClock(EndedAt(task))}"
            : $"Ended {DisplayFormat.DayAndClock(EndedAt(task))} without starting";
    }

    /// <summary>"19:44" for one run, "17:47 to 18:47" for several.</summary>
    public static string Span(IReadOnlyList<AgentTrailRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var (first, last) = (When(runs[0].Task).Time, When(runs[^1].Task).Time);
        return first == last ? first : $"{first}\u2013{last}";
    }

    /// <summary>"24 calls" or "no calls": what the task counted, which also holds when its transcript was cut.</summary>
    public static string CallsText(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.ToolCalls == 0 ? "no calls" : AgentWords.Count(task.ToolCalls, "call");
    }

    /// <summary>What stands under an opened run, before its buttons.</summary>
    public static string FootText(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.ThreadId is null ? AgentChatView.SingleRunText(task) : "One turn of a conversation: open it in its work to ask more.";
    }

    /// <summary>The runs that ended, as a line from old to new, with a sign where another day begins.</summary>
    /// <param name="runs">In the order they ended.</param>
    /// <param name="posts">The report a run has on the page, by its task: such a cairn leads to the report, every other to its run on the trail.</param>
    public static IReadOnlyList<AgentTrailStop> Line(IReadOnlyList<AgentTrailRun> runs, IReadOnlyDictionary<long, AgentRunFacts> facts, IReadOnlyDictionary<long, long> posts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(posts);
        var stops = new List<AgentTrailStop>();
        var today = now.ToLocalTime().Date;
        // A line that is all of today needs no sign.
        var day = today;
        DateTimeOffset? before = null;
        foreach (var run in runs)
        {
            var task = run.Task;
            var at = EndedAt(task);
            var date = at.ToLocalTime().Date;
            if (date != day)
            {
                var name = date == today ? "Today" : When(task).Day;
                stops.Add(new AgentTrailStop(AgentTrailStopKind.Day, name, null, name, TaskId: task.Id));
                day = date;
                before = null;
            }

            var fact = facts.GetValueOrDefault(task.Id) ?? AgentRunFacts.None;
            var failed = task.Status == AgentTaskStatus.Failed;
            var state = failed ? ", failed" : task.Status == AgentTaskStatus.Cancelled ? ", cancelled" : run.Quiet ? ", nothing new" : string.Empty;
            var many = fact.Cairn is { CallsPerStone: > 1 } big ? $", {big.CallsPerStone} calls to a stone" : string.Empty;
            var told = posts.TryGetValue(task.Id, out var post);
            stops.Add(new AgentTrailStop(
                AgentTrailStopKind.Run,
                run.Quiet ? string.Empty : When(task).Time,
                run.Quiet ? null : AgentChatView.Initials(task.AgentName),
                $"{task.AgentName}, {DisplayFormat.DayAndClock(at)}, {CallsText(task)}{state}{many}{(told ? ". Its report is below" : string.Empty)}",
                GapOf(before, at),
                told ? AgentSections.PostHref(post) : AgentSections.TrailHref(task.Id),
                fact.Cairn,
                failed,
                told,
                task.Id));
            before = before is { } last && last > at ? last : at;
        }

        return stops;
    }

    /// <summary>
    /// What comes next: work whose turn comes, then the jobs, the soonest first. Work that something holds back will not run next, but the owner should see
    /// it: it stands right after the first that will.
    /// </summary>
    /// <param name="held">Why a task does not start; null when only its turn has not come.</param>
    public static IReadOnlyList<AgentTurnAhead> Ahead(IReadOnlyList<AgentTask> queued, IReadOnlyList<AgentJob> jobs, IReadOnlyList<AgentOverviewRow> rows, Func<AgentTask, string?> held, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queued);
        ArgumentNullException.ThrowIfNull(held);
        var tasks = queued.OrderByDescending(task => task.Priority).ThenBy(task => task.Id).Select(task =>
        {
            var why = held(task);
            return new AgentTurnAhead($"task-{task.Id}", task.AgentId, task.AgentName, why ?? Reason(task, jobs, NoClients).What, why is null ? "in the queue" : "waits", AgentSections.TrailHref(task.Id), why is not null);
        }).ToList();
        var planned = NextJobs(jobs, rows).Select(item =>
        {
            var at = item.Job.NextRunUtc!.Value;
            var clock = at.ToLocalTime().Date == now.ToLocalTime().Date ? at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : DisplayFormat.DayAndClock(at);
            return new AgentTurnAhead($"job-{item.Job.Id}", item.Job.AgentId, item.Agent, $"{item.Job.Settings.Name}, {clock}", In(at - now), AgentSections.JobsHref(item.Job.AgentId), false);
        });
        List<AgentTurnAhead> coming = [.. tasks.Where(turn => !turn.Held), .. planned];
        return [.. coming.Take(1), .. tasks.Where(turn => turn.Held), .. coming.Skip(1)];
    }

    /// <summary>How far off something is, without seconds: "in 27 min", "in 3 h 10 min", "in 2 days", "due now".</summary>
    public static string In(TimeSpan ahead)
    {
        if (ahead <= TimeSpan.Zero)
        {
            return "due now";
        }

        var minutes = (int)Math.Ceiling(ahead.TotalMinutes);
        return minutes switch
        {
            1 => "in a minute",
            < 60 => string.Create(CultureInfo.InvariantCulture, $"in {minutes} min"),
            < 24 * 60 => string.Create(CultureInfo.InvariantCulture, $"in {minutes / 60} h{(minutes % 60 == 0 ? string.Empty : $" {minutes % 60} min")}"),
            _ => $"in {AgentWords.Count(minutes / (24 * 60), "day")}",
        };
    }

    /// <summary>The jobs that run next, the soonest first: those that are on, of agents that are on.</summary>
    public static IReadOnlyList<(AgentJob Job, string Agent)> NextJobs(IReadOnlyList<AgentJob> jobs, IReadOnlyList<AgentOverviewRow> rows)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(rows);
        var on = rows.Where(row => row.Agent.Settings.Enabled).ToDictionary(row => row.Agent.Id, row => row.Agent.Name);
        return [.. jobs.Where(job => job.Settings.Enabled && job.NextRunUtc is not null && on.ContainsKey(job.AgentId)).OrderBy(job => job.NextRunUtc).ThenBy(job => job.Id).Select(job => (job, on[job.AgentId]))];
    }

    /// <summary>What stands at the end of the trail about what comes: "refine-memory walks next, in 20 min."; null without a job.</summary>
    public static string? NextText(IReadOnlyList<(AgentJob Job, string Agent)> next, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(next);
        return next.Count == 0 ? null : $"{next[0].Job.Settings.Name} walks next, {AgentsView.NextRunIn(next[0].Job, now)}.";
    }

    private static DateTimeOffset EndedAt(AgentTask task) => task.FinishedUtc ?? task.StartedUtc ?? task.CreatedUtc;

    // The clock can go back between two runs; they still stand side by side.
    private static int GapOf(DateTimeOffset? before, DateTimeOffset at)
    {
        if (before is not { } last)
        {
            return 0;
        }

        var index = Array.FindIndex(Gaps, step => at - last < step);
        return index < 0 ? Gaps.Length : index;
    }

    private static List<TranscriptRow> CallsOf(IReadOnlyList<TranscriptRow> rows)
    {
        var start = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind == TranscriptKind.Note && rows[i].Text.StartsWith(AgentsView.StartedNote, StringComparison.Ordinal))
            {
                start = i;
            }
        }

        return [.. rows.Skip(start).Where(row => row.Kind == TranscriptKind.Call)];
    }

    private static bool IsHeading(IReadOnlyList<ProseSpan> line) => line.Count > 0 && line.All(span => span.Bold || string.IsNullOrWhiteSpace(span.Text) || span.Text == ":");

    // Whole sentences while they fit; a first sentence longer than that is cut.
    private static string Sentences(string text)
    {
        if (text.Length <= LeadChars)
        {
            return text;
        }

        var end = text.LastIndexOf(". ", LeadChars, StringComparison.Ordinal);
        return end > 0 ? text[..(end + 1)] : AgentToolText.Short(text, LeadChars);
    }

    private static string Number(int value) => value < Numbers.Length ? Numbers[value] : value.ToString(CultureInfo.InvariantCulture);

    private static string Capital(int value)
    {
        var word = Number(value);
        return char.ToUpperInvariant(word[0]) + word[1..];
    }
}
