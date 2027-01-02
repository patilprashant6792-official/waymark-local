using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Tools;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;

namespace Waymark.Host.Ui;

public enum ChatPartKind
{
    Said,
    Calls,
    Note,
    Error,
}

/// <summary>One piece of an agent's reply: words, a run of tool calls folded into one line, a note of Waymark, or an error on the way.</summary>
public sealed record ChatPart(ChatPartKind Kind, string Text, IReadOnlyList<TranscriptRow> Calls);

/// <summary>One question and its answer in the chat.</summary>
/// <param name="Chain">Where the task sits when it was handed on, came from a job or handed work on; null when it stands alone.</param>
/// <param name="Changes">What it changed: "2 file changes, 1 flow saved".</param>
/// <param name="Care">A warning when most of its calls failed although it says it is done; null otherwise.</param>
public sealed record AgentChatTurn(AgentTask Task, IReadOnlyList<ChatPart> Parts, AgentTaskChain? Chain, string? Changes, string? Care = null);

/// <summary>A line of the list on the left: a conversation, something asked, or what one job does.</summary>
/// <param name="Key">Which piece of work it is; <see cref="AgentChatView.KeyOf"/> gives the same key for the task that is open.</param>
/// <param name="ThreadId">The conversation it opens, or null.</param>
/// <param name="TaskId">The task it opens; null for a conversation, which opens at its end.</param>
/// <param name="LastTaskId">Its newest run, whose cairn stands beside it.</param>
public sealed record AgentWorkRow(
    string Key,
    string Href,
    string Title,
    string Sub,
    StatusState State,
    string StateText,
    bool Live,
    DateTimeOffset At,
    long? ThreadId,
    long? TaskId,
    long LastTaskId);

/// <summary>A task a search found: where it opens, its title, and the words around the match.</summary>
public sealed record AgentWorkHit(long TaskId, string Href, string Title, string Agent, string Excerpt, StatusState State, string StateText, DateTimeOffset At);

/// <summary>The one status line of an agent's card.</summary>
/// <param name="Detail">The whole reason, for the tooltip, when the text is only its short form.</param>
public sealed record AgentCardLine(StatusState State, string Text, bool Live = false, string? Detail = null);

/// <summary>How an agent's work reads as a chat and as cards. Pure, so it is tested on its own.</summary>
public static class AgentChatView
{
    public const int TitleChars = 200;
    public const string UnknownClient = "An AI app";

    /// <summary>From this many letters on a search also looks through the work.</summary>
    public const int MinQuery = 2;

    // The second line Waymark writes before the model starts, after AgentsView.StartedNote: how the run was set up says nothing about the answer.
    private const string ConversationNote = "Conversation ";

    private const int ExcerptBefore = 40;
    private const int ExcerptChars = 140;
    private const int MaxDeeds = 3;
    private const int SameStartChars = 200;

    /// <summary>
    /// A task's transcript as the pieces of one reply. Calls that follow each other become one piece. The last words of a task that is done are
    /// its whole answer: the transcript keeps only the start of a long one. An error that the task ended with is left to the failure line.
    /// </summary>
    public static IReadOnlyList<ChatPart> Parts(AgentTask task, IReadOnlyList<TranscriptRow> rows)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(rows);
        if (task.IsFinished)
        {
            rows = [.. rows.Select(row => row is { Kind: TranscriptKind.Call, Result: null } ? row with { Stopped = true } : row)];
        }
        var parts = new List<ChatPart>();
        var calls = new List<TranscriptRow>();
        foreach (var row in rows)
        {
            if (row.Kind == TranscriptKind.Call)
            {
                calls.Add(row);
                continue;
            }

            if (IsSetup(row) || (row.Kind == TranscriptKind.Error && task.IsFinished && string.Equals(row.Text, task.Error, StringComparison.Ordinal)))
            {
                continue;
            }

            CloseCalls();
            var kind = row.Kind switch { TranscriptKind.Said => ChatPartKind.Said, TranscriptKind.Error => ChatPartKind.Error, _ => ChatPartKind.Note };
            parts.Add(new ChatPart(kind, row.Text, []));
        }

        CloseCalls();
        if ((task.Status == AgentTaskStatus.Succeeded || task.EndReason == AgentEndReason.OutputLimit) && task.Summary is { Length: > 0 } answer)
        {
            var last = parts.FindLastIndex(part => part.Kind == ChatPartKind.Said);
            if (last >= 0 && SameStart(parts[last].Text, answer))
            {
                parts.RemoveAt(last);
            }

            parts.Add(new ChatPart(ChatPartKind.Said, answer, []));
        }

        return parts;

        void CloseCalls()
        {
            if (calls.Count > 0)
            {
                parts.Add(new ChatPart(ChatPartKind.Calls, string.Empty, [.. calls]));
                calls.Clear();
            }
        }
    }

    /// <summary>
    /// What a run of calls did, for its folded line: "Searched the code 4 times, read code twice". A call that was stopped did nothing the owner
    /// can rely on, so it is not named as done.
    /// </summary>
    public static string CallsLabel(IReadOnlyList<TranscriptRow> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        if (calls.Count > 0 && calls.All(call => call.Stopped))
        {
            return calls.Count == 1 ? "Stopped before its call came back" : "Stopped before its calls came back";
        }

        var deeds = calls.Where(call => !call.Stopped).GroupBy(call => Deed(call.Tool), StringComparer.Ordinal).Select(group => group.Key + Times(group.Count())).ToList();
        if (deeds.Count == 0)
        {
            return string.Empty;
        }

        var text = string.Join(", ", deeds.Take(MaxDeeds)) + (deeds.Count > MaxDeeds ? " and more" : string.Empty);
        return Capital(text);
    }

    /// <summary>The figures of a folded line: "6 calls · 3 s", with how many failed or were stopped; "working" while the last one has not come back.</summary>
    public static string CallsMeta(IReadOnlyList<TranscriptRow> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        var parts = new List<string>(4) { AgentWords.Count(calls.Count, "call") };
        if (calls.Count(call => call.IsError) is > 0 and var failed)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{failed} failed"));
        }

        if (calls.Count(call => call.Stopped) is > 0 and var stopped)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{stopped} stopped"));
        }

        if (calls.Any(IsOnItsWay))
        {
            parts.Add("working");
        }
        else if (calls.Any(call => !call.Stopped))
        {
            parts.Add(Took(TimeSpan.FromTicks(calls.Sum(call => (call.Took ?? TimeSpan.Zero).Ticks))));
        }

        return string.Join(" · ", parts);
    }

    /// <summary>A call that has not come back and still can.</summary>
    public static bool IsOnItsWay(TranscriptRow call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return call.Result is null && !call.Stopped;
    }

    /// <summary>How a call without its line from the audit trail looks: its row's style and the word at its end.</summary>
    public static (string Css, string? Word) CallState(TranscriptRow call, bool waitsForOwner)
    {
        ArgumentNullException.ThrowIfNull(call);
        return call switch
        {
            { Stopped: true } => ("done", "stopped"),
            { Result: null } => ("processing", waitsForOwner ? "waits for you" : "running"),
            { IsError: true } => ("failed", "failed"),
            _ => ("done", null),
        };
    }

    // Most calls take well under a second: "0 s" would say nothing.
    private static string Took(TimeSpan span) =>
        span < TimeSpan.FromSeconds(1) ? string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)span.TotalMilliseconds)} ms") : AgentToolText.Duration(span);

    /// <summary>
    /// A question as a title: its first line that says something, without list or heading marks. The pages cut it to the room they have; the limit
    /// here only keeps a whole page of text out of one line.
    /// </summary>
    public static string Title(string prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var line = prompt.Split('\n').Select(text => text.Trim().TrimStart('#', '*', '-', '>', ' ')).FirstOrDefault(text => text.Length > 0);
        return line is null ? "(no text)" : AgentToolText.Short(line, TitleChars);
    }

    /// <summary>Who asked, as a name: You, a client by its name, another agent by its name, a job, or Waymark for an event.</summary>
    /// <param name="clients">The names of the registered clients by their id.</param>
    public static string AskerName(string source, string? requestedBy, IReadOnlyDictionary<string, string> clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        return source switch
        {
            AgentTaskSources.Manual => "You",
            AgentTaskSources.Schedule => "A job",
            AgentTaskSources.Event => "Waymark",
            AgentTaskSources.Agent => AgentNameOf(requestedBy) ?? "Another agent",
            // A client Waymark registered carries only an opaque id, so without its name it stays unnamed; any other says who it is.
            _ when requestedBy is { Length: > 0 } client => AgentNameOf(client) ?? clients.GetValueOrDefault(client) ?? HomeFactsService.LocalClientName(client)
                ?? (client.StartsWith(Waymark.Host.Auth.RegistrationEndpoint.ClientIdPrefix, StringComparison.Ordinal) ? UnknownClient : client),
            _ => UnknownClient,
        };
    }

    /// <summary>Everyone who asked in a conversation, the owner last: "Claude and you".</summary>
    public static string People(IReadOnlyList<AgentAsker> askers, IReadOnlyDictionary<string, string> clients)
    {
        ArgumentNullException.ThrowIfNull(askers);
        var names = askers
            .OrderBy(asker => asker.Source == AgentTaskSources.Manual ? 1 : 0)
            .Select(asker => AskerName(asker.Source, asker.RequestedBy, clients))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        for (var i = 1; i < names.Count; i++)
        {
            names[i] = names[i] == "You" ? "you" : names[i];
        }

        return names.Count switch
        {
            0 => string.Empty,
            1 => names[0],
            _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
        };
    }

    public static string KeyOf(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.ThreadId is { } thread ? ConversationKey(thread) : RoutineKey(task.Source, task.JobId) ?? string.Create(CultureInfo.InvariantCulture, $"task-{task.Id}");
    }

    public static string ConversationKey(long threadId) => string.Create(CultureInfo.InvariantCulture, $"chat-{threadId}");

    public static AgentWorkRow Row(long agentId, AgentConversationSummary talk, IReadOnlyDictionary<string, string> clients)
    {
        ArgumentNullException.ThrowIfNull(talk);
        var (state, text) = AgentsView.TaskState(talk.LastStatus);
        var turns = talk.Turns == 1 ? "1 question" : string.Create(CultureInfo.InvariantCulture, $"{talk.Turns} questions");
        return new AgentWorkRow(
            ConversationKey(talk.ThreadId),
            AgentSections.ConversationHref(agentId, talk.ThreadId),
            Title(talk.FirstPrompt),
            $"{People(talk.Askers, clients)} · {turns}{(talk.Kept ? string.Empty : " · to read only")}",
            state,
            text,
            talk.LastStatus == AgentTaskStatus.Running,
            talk.LastAtUtc,
            talk.ThreadId,
            null,
            talk.LastTaskId);
    }

    public static AgentWorkRow Row(AgentTask task, IReadOnlyDictionary<string, string> clients)
    {
        ArgumentNullException.ThrowIfNull(task);
        var (state, text) = AgentsView.TaskState(task);
        var asker = AskerName(task.Source, task.RequestedBy, clients);
        return new AgentWorkRow(
            KeyOf(task),
            AgentSections.TaskHref(task.AgentId, task.Id),
            Title(task.Prompt),
            task.Workspace is { } workspace ? $"{asker} · {workspace}" : asker,
            state,
            text,
            task.Status == AgentTaskStatus.Running,
            LastAt(task),
            task.ThreadId,
            task.Id,
            task.Id);
    }

    public static AgentWorkRow Row(long agentId, AgentRoutine routine, IReadOnlyList<AgentJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(routine);
        ArgumentNullException.ThrowIfNull(jobs);
        var (state, text) = AgentsView.TaskState(routine.LastStatus);
        var runs = routine.Today switch { 0 => "no run today", 1 => "1 run today", var n => string.Create(CultureInfo.InvariantCulture, $"{n} runs today") };
        return new AgentWorkRow(
            RoutineKey(routine.Source, routine.JobId)!,
            AgentSections.TaskHref(agentId, routine.LastTaskId),
            RoutineTitle(routine.Source, routine.JobId, jobs),
            routine.FailedToday > 0 ? string.Create(CultureInfo.InvariantCulture, $"{runs}, {routine.FailedToday} failed") : runs,
            state,
            text,
            routine.LastStatus == AgentTaskStatus.Running,
            routine.LastAtUtc,
            null,
            routine.LastTaskId,
            routine.LastTaskId);
    }

    public static string RoutineTitle(string source, long? jobId, IReadOnlyList<AgentJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return source == AgentTaskSources.Event ? "Woken by Waymark" : jobs.FirstOrDefault(job => job.Id == jobId)?.Settings.Name ?? "A deleted job";
    }

    /// <summary>What opens first: the newest thing of the kind the agent is for, then whatever else it did; null when it has done nothing.</summary>
    public static AgentWorkRow? First(AgentKind kind, IReadOnlyList<AgentWorkRow> conversations, IReadOnlyList<AgentWorkRow> asked, IReadOnlyList<AgentWorkRow> routines)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        ArgumentNullException.ThrowIfNull(asked);
        ArgumentNullException.ThrowIfNull(routines);
        return kind == AgentKind.Conversation
            ? conversations.FirstOrDefault() ?? asked.FirstOrDefault() ?? routines.FirstOrDefault()
            : asked.FirstOrDefault() ?? routines.FirstOrDefault() ?? conversations.FirstOrDefault();
    }

    /// <summary>The agents whose name or description has every word of the search; all of them without one.</summary>
    public static IReadOnlyList<AgentOverviewRow> Matching(IReadOnlyList<AgentOverviewRow> rows, string? query)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var words = (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0
            ? rows
            : [.. rows.Where(row => words.All(word => row.Agent.Name.Contains(word, StringComparison.OrdinalIgnoreCase) || row.Agent.Settings.Description.Contains(word, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>The tasks a search found, newest first, one line per conversation: its other turns are in the chat the line opens.</summary>
    /// <param name="everyTurn">One line per task instead, for a list whose number is counted in tasks.</param>
    public static IReadOnlyList<AgentWorkHit> Hits(IReadOnlyList<AgentTask> tasks, string? query, bool everyTurn = false)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return
        [
            .. (everyTurn ? tasks : tasks.DistinctBy(task => task.ThreadId is { } thread ? (true, thread) : (false, task.Id)))
                .Select(task =>
                {
                    var (state, text) = AgentsView.TaskState(task);
                    return new AgentWorkHit(task.Id, AgentSections.TaskHref(task.AgentId, task.Id), Title(task.Prompt), task.AgentName, Excerpt(task, query), state, text, LastAt(task));
                }),
        ];
    }

    /// <summary>The words around the first match, on one line: in the question, the answer or the error. Without a query, why it failed or what it said.</summary>
    public static string Excerpt(AgentTask task, string? query)
    {
        ArgumentNullException.ThrowIfNull(task);
        var wanted = query?.Trim() ?? string.Empty;
        if (wanted.Length > 0)
        {
            foreach (var text in new[] { task.Prompt, task.Summary, task.Error })
            {
                if (text is not null && text.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) is >= 0 and var at)
                {
                    var from = Math.Max(0, at - ExcerptBefore);
                    from = from > 0 && char.IsLowSurrogate(text[from]) ? from - 1 : from;
                    return (from > 0 ? "…" : string.Empty) + AgentToolText.Short(text[from..], ExcerptChars);
                }
            }
        }

        return AgentToolText.Short(task.Error ?? task.Summary ?? task.Prompt, ExcerptChars);
    }

    /// <summary>What an agent's card says it is doing: the one thing that matters most now, in plain words.</summary>
    public static AgentCardLine Card(AgentOverviewRow row, AgentNow? now, int callsWaiting, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(row);
        var summary = row.Summary;
        if (callsWaiting > 0)
        {
            return new AgentCardLine(StatusState.Attention, "Needs you: answer it in the bell");
        }

        if (summary.Running > 0)
        {
            var doing = now is null ? "on a task" : now.Intent ?? Title(now.Prompt);
            return new AgentCardLine(StatusState.Working, $"Working: {doing}", Live: true);
        }

        if (row.Agent.BuiltIn is { Retired: true })
        {
            return new AgentCardLine(StatusState.Off, "Retired by Waymark");
        }

        if (!row.Agent.Settings.Enabled)
        {
            return new AgentCardLine(StatusState.Off, summary.Queued switch { 0 => "Off", 1 => "Off: 1 task waits", var n => string.Create(CultureInfo.InvariantCulture, $"Off: {n} tasks wait") });
        }

        if (row.Waiting is { } why)
        {
            return new AgentCardLine(StatusState.Attention, row.Brief ?? why, Detail: row.Brief is null ? null : why);
        }

        if (summary.Queued > 0)
        {
            return new AgentCardLine(StatusState.Working, $"{AgentWords.Count(summary.Queued, "task")} queued");
        }

        return summary.LastFinishedUtc is not { } last
            ? new AgentCardLine(StatusState.Healthy, "Ready, nothing asked yet")
            : summary.LastStatus == AgentTaskStatus.Failed
                ? new AgentCardLine(StatusState.Failed, $"Last run failed {DisplayFormat.Ago(last, at)}")
                : new AgentCardLine(StatusState.Healthy, $"Idle, last worked {DisplayFormat.Ago(last, at)}");
    }

    /// <summary>Two letters that stand for an agent: the first of its first two words, without the prefix Waymark's own share.</summary>
    public static string Initials(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var words = name.Split('-', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && (words[0] == "wm" || AgentCreationRules.IsTemporaryName(name)))
        {
            words.RemoveAt(0);
        }

        return words.Count switch
        {
            0 => "?",
            1 => words[0][..Math.Min(2, words[0].Length)].ToUpperInvariant(),
            _ => $"{words[0][0]}{words[1][0]}".ToUpperInvariant(),
        };
    }

    /// <summary>The figures under a reply: how long, how many calls, how much.</summary>
    public static string TurnMeta(AgentTask task, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        var parts = new List<string>(3);
        if (task.StartedUtc is not null)
        {
            parts.Add(AgentsView.Duration(task, now));
        }

        if (task.ToolCalls > 0)
        {
            parts.Add(task.ToolCalls == 1 ? "1 call" : string.Create(CultureInfo.InvariantCulture, $"{task.ToolCalls} calls"));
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

    /// <summary>
    /// The model of a reply, the tokens its cost stands for, and how much it read from the provider's cache: that is not in the tokens that count against
    /// the budget.
    /// </summary>
    public static string? TurnTitle(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var counted = task.Cost is not null && task.Usage.Counted > 0 ? $"{AgentsView.Tokens(task.Usage.Counted)} tokens" : null;
        var cached = task.Usage.CacheReadTokens > 0 ? $"{AgentsView.Tokens(task.Usage.CacheReadTokens)} more tokens were read from the cache; they do not count against the budget" : null;
        string[] parts = [.. new[] { task.Model, counted, cached }.OfType<string>()];
        return parts.Length switch
        {
            0 => null,
            1 => parts[0],
            _ => string.Join(". ", parts) + ".",
        };
    }

    /// <summary>Why a task ended, under its headline; null when that would only say the headline again.</summary>
    public static string? FailureText(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return (task.EndReason, task.Error) switch
        {
            (AgentEndReason.CancelledByOwner, "Cancelled by the owner.") or (AgentEndReason.CancelledByCaller, "Cancelled by whoever asked for it.") => null,
            (AgentEndReason.CancelledByOwner or AgentEndReason.CancelledByCaller, "Cancelled before it started.") => "It had not started.",
            (AgentEndReason.CancelledWithParent, _) => null,
            _ => task.Error,
        };
    }

    /// <summary>What to write in a conversation's box: only what is open, unless the agent lost what it read in the last turn it worked on.</summary>
    public static string AskMoreHint(AgentConversationView talk)
    {
        ArgumentNullException.ThrowIfNull(talk);
        var saved = talk.Thread?.SavedTurn ?? int.MaxValue;
        var lost = talk.Turns.Count(turn => turn.StartedUtc is not null && turn.ThreadTurn > saved);
        return (lost, saved) switch
        {
            (0, _) => "It knows everything above: write only what is still open.",
            (_, 0) => "No turn here finished, so what it read is gone. It is told what was asked.",
            (1, _) => "The last turn did not finish and what it read is gone; it knows everything before that.",
            _ => $"The last {lost} turns did not finish and what they read is gone; it knows everything before that.",
        };
    }

    /// <summary>What stands at the foot of a single run instead of a message box.</summary>
    public static string SingleRunText(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Status == AgentTaskStatus.Succeeded ? "A single run: it did this and forgot it." : "A single run: it remembers nothing of this.";
    }

    /// <summary>A conversation as one agent's page may show it: null when it belongs to another agent, so its message box never opens there.</summary>
    public static AgentConversationView? OwnTalk(AgentConversationView? talk, long agentId) =>
        talk is null || (talk.Thread is { } thread && thread.AgentId != agentId) || talk.Turns.Any(turn => turn.AgentId != agentId) ? null : talk;

    /// <summary>Whether a search found nothing at all; one letter searches the agents only, as it would match nearly every task.</summary>
    /// <param name="hits">What was found in the work; null while it was not looked for yet.</param>
    public static bool NothingFound(string? query, int agents, IReadOnlyList<AgentWorkHit>? hits)
    {
        var length = query?.Trim().Length ?? 0;
        return length > 0 && agents == 0 && (length < MinQuery || hits is { Count: 0 });
    }

    /// <summary>The workspace a new question starts with: the only one it may work in, for an agent that must name one; otherwise the owner picks.</summary>
    public static string FirstWorkspace(AgentDefinition agent, IReadOnlyList<string> choices)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(choices);
        return choices.Count > 0 && (agent.IsBuiltIn || (choices.Count == 1 && agent.Settings.Workspaces.Count == 1)) ? choices[0] : string.Empty;
    }

    /// <summary>All of a family's tools on, or all off when they already are.</summary>
    public static void ToggleFamily(HashSet<string> selected, IReadOnlyList<ToolDescriptor> family)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(family);
        var names = family.Select(tool => tool.Name).ToList();
        if (names.All(selected.Contains))
        {
            selected.ExceptWith(names);
        }
        else
        {
            selected.UnionWith(names);
        }
    }

    private static DateTimeOffset LastAt(AgentTask task) => task.FinishedUtc ?? task.StartedUtc ?? task.CreatedUtc;

    private static string? RoutineKey(string source, long? jobId) => source switch
    {
        AgentTaskSources.Schedule => string.Create(CultureInfo.InvariantCulture, $"job-{jobId ?? 0}"),
        AgentTaskSources.Event => "event",
        _ => null,
    };

    private static string? AgentNameOf(string? requestedBy) =>
        requestedBy is not null && requestedBy.StartsWith(AgentRules.ClientPrefix, StringComparison.Ordinal) && requestedBy.Length > AgentRules.ClientPrefix.Length
            ? requestedBy[AgentRules.ClientPrefix.Length..]
            : null;

    private static bool IsSetup(TranscriptRow row) =>
        row.Kind == TranscriptKind.Note
        && (row.Text.StartsWith(AgentsView.StartedNote, StringComparison.Ordinal) || row.Text.StartsWith(ConversationNote, StringComparison.Ordinal));

    private static bool SameStart(string shown, string whole)
    {
        var length = Math.Min(SameStartChars, Math.Min(shown.Length, whole.Length));
        return string.CompareOrdinal(shown, 0, whole, 0, length) == 0;
    }

    private static string Deed(string? tool) => tool switch
    {
        null or "" => "used a tool",
        "code_search" or "code_grep" => "searched the code",
        "memory_save" => "wrote to memory",
        _ => ToolGroups.Of(tool) switch
        {
            ToolGroup.Guide => "read the guide",
            ToolGroup.Code => "read code",
            ToolGroup.Memory => "looked in memory",
            ToolGroup.Files => "changed files",
            ToolGroup.Packages => "looked up packages",
            ToolGroup.Commands => "ran commands",
            ToolGroup.Agents => "asked other agents",
            ToolGroup.Connectors => "used the app",
            _ => "used " + tool,
        },
    };

    private static string Times(int count) => count switch
    {
        1 => string.Empty,
        2 => " twice",
        _ => string.Create(CultureInfo.InvariantCulture, $" {count} times"),
    };

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
