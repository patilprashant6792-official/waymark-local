using System.Globalization;
using System.Text;
using Waymark.Core.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>One agent as the agents tool lists it: the agent, its queue today, its jobs, and why its tasks cannot start now (null when they can).</summary>
/// <param name="Life">For a temporary agent: that it is one, and how long it is still there.</param>
public sealed record AgentListItem(AgentDefinition Agent, AgentTaskSummary? Summary, IReadOnlyList<AgentJob> Jobs, string? Held = null, string? Life = null);

/// <summary>
/// What the agents tool answers, in plain text for a model: short lines, every id it needs for the next call, and the exact next call where one
/// helps. Pure, so it is tested on its own.
/// </summary>
public static class AgentToolText
{
    public const int MaxPromptChars = 100;
    public const int MaxListAnswerChars = 160;

    public static string List(IReadOnlyList<AgentListItem> items, int page, int pages, int total, string? query, bool callerIsAgent)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (total == 0)
        {
            if (query is not null)
            {
                return $"No agent matches '{query}'. agents(action='list') lists them all.";
            }

            return callerIsAgent
                ? "You may not give work to any agent. The owner chooses which agents this one may call, on its page in Waymark."
                : "There are no agents yet. The owner creates them on the Agents page of Waymark.";
        }

        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Agents, page {page} of {pages} ({total} in all):");
        foreach (var item in items)
        {
            var settings = item.Agent.Settings;
            text.AppendLine(CultureInfo.InvariantCulture, $"- {settings.Name}: {(settings.Description.Length > 0 ? settings.Description : "(no description)")}");
            var workspaces = item.Agent.IsConnector ? "a connected app, in no workspace" : settings.Workspaces.Count == 0 ? "any workspace" : "workspaces: " + string.Join(", ", settings.Workspaces);
            var calls = settings.Tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal) ? ", can call agents" : string.Empty;
            var talks = settings.Kind == AgentKind.Conversation ? " · conversation" : string.Empty;
            var tools = item.Agent.IsConnector ? "the app's own tools" : AgentWords.Count(settings.Tools.Count, "tool");
            var life = item.Life is { } left ? " · " + left : string.Empty;
            text.AppendLine(CultureInfo.InvariantCulture, $"  {settings.Model} · {workspaces} · {tools}{calls}{talks}{life} · {StateOf(item)}");
            if (item.Held is { } held && settings.Enabled)
            {
                text.AppendLine("  cannot start work now: " + held);
            }
            if (item.Jobs.Count > 0)
            {
                var jobs = item.Jobs.Select(job =>
                    $"{job.Settings.Name} ({AgentJobRules.Describe(job.Settings)}{(job.Settings.Enabled ? job.NextRunUtc is { } next ? ", next " + Utc(next) : ", not scheduled" : ", off")})");
                text.AppendLine("  jobs: " + string.Join("; ", jobs));
            }
        }

        if (page < pages)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"More: agents(action='list', page={page + 1}{(query is null ? string.Empty : $", query='{query}'")}).");
        }

        text.Append("Give one work: agents(action='run', agent='<name>', prompt='<a precise, self-contained task>', waitSeconds=0 to go on or up to 45 to wait).");
        if (items.Any(item => item.Agent.Settings.Kind == AgentKind.Conversation))
        {
            text.AppendLine();
            text.Append("An agent marked 'conversation' can be asked more after it answered: agents(action='ask', conversationId=<the number in its answer>, prompt='<what is still open>').");
        }
        return text.ToString();
    }

    /// <summary>One task: where it stands, and for a finished task the agent's answer or why it did not finish.</summary>
    /// <param name="ahead">Queued tasks of the same agent that start first, for a queued task.</param>
    /// <param name="note">One more line, such as why Waymark did not wait.</param>
    /// <param name="held">Why a queued task cannot start now, for the client to pass on to the owner; null when it only waits its turn.</param>
    /// <param name="maxTurns">How many turns a conversation may have; the line on how to go on says when they are used up.</param>
    /// <param name="savedTurn">The last turn whose messages the task's conversation keeps, so the line says whether the agent still has this one's.</param>
    public static string Task(AgentTask task, int? ahead, DateTimeOffset now, string? note, string? held = null, int maxTurns = AgentOptions.DefaultMaxTurnsPerThread, int? savedTurn = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Task #{task.Id} for {task.AgentName}: ");
        switch (task.Status)
        {
            case AgentTaskStatus.Queued:
                text.Append(ahead is null or 0 ? "queued, next in line for this agent" : $"queued, {ahead} ahead of it for this agent");
                text.AppendLine(CultureInfo.InvariantCulture, $" (priority {task.Priority}). {(held is null ? "It starts when the agent is free." : "It cannot start now: " + held)}");
                if (held is not null)
                {
                    text.AppendLine("Tell the owner this reason, so they can act on it. The task stays queued and starts by itself once it can, so do not send it again.");
                }
                break;
            case AgentTaskStatus.Running:
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"running for {Duration(now - (task.StartedUtc ?? now))}, {AgentWords.Count(task.Turns, "turn")} and {AgentWords.Count(task.ToolCalls, "tool call")} so far.");
                break;
            case AgentTaskStatus.Succeeded:
                var cached = task.Usage.CacheReadTokens > 0 ? $" ({AgentsView.Tokens(task.Usage.CacheReadTokens)} more read from the cache)" : string.Empty;
                text.AppendLine(CultureInfo.InvariantCulture, $"done in {Ran(task)}, {AgentWords.Count(task.Turns, "turn")}, {AgentWords.Count(task.ToolCalls, "tool call")}, {AgentsView.Tokens(task.Usage.Counted)} tokens{cached}.");
                text.AppendLine("Answer:");
                text.AppendLine(string.IsNullOrWhiteSpace(task.Summary) ? "(The agent ended without a final message.)" : task.Summary.Trim());
                break;
            case AgentTaskStatus.Failed:
                text.AppendLine(CultureInfo.InvariantCulture, $"failed after {Ran(task)}: {task.Error ?? "no reason was recorded"}");
                if (task.EndReason == AgentEndReason.OutputLimit && !string.IsNullOrWhiteSpace(task.Summary))
                {
                    text.AppendLine("What it wrote until then:");
                    text.AppendLine(task.Summary.Trim());
                }
                break;
            case AgentTaskStatus.Cancelled:
                text.AppendLine(CultureInfo.InvariantCulture, $"cancelled: {task.Error ?? "stopped before it finished"}");
                break;
        }

        if (note is not null)
        {
            text.AppendLine(note);
        }

        if (task.IsOpen)
        {
            text.AppendLine(held is null
                ? $"Wait for it: agents(action='status', taskId={task.Id}, waitSeconds={AgentDelegation.MaxWaitSeconds})."
                : $"Look again later: agents(action='status', taskId={task.Id}).");
        }
        else if (GoOn(task, maxTurns, savedTurn) is { } goOn)
        {
            text.AppendLine(goOn);
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>One conversation: its turns, oldest first, each with what was asked and the start of the answer.</summary>
    public static string Conversation(AgentThread thread, IReadOnlyList<AgentTask> turns, int maxTurns)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(turns);
        var text = new StringBuilder();
        var agent = turns.Count > 0 ? turns[0].AgentName : "the agent";
        text.AppendLine(CultureInfo.InvariantCulture, $"Conversation {thread.Id} with {agent}, {(thread.Workspace is null ? "any workspace" : $"workspace {thread.Workspace}")}, {thread.Turns} of at most {AgentWords.Count(maxTurns, "turn")}, oldest first:");
        foreach (var turn in turns)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- turn {turn.ThreadTurn}, #{turn.Id} · {turn.Status.ToString().ToLowerInvariant()} · {Utc(turn.CreatedUtc)} · {Short(turn.Prompt, MaxListAnswerChars)}{Outcome(turn)}");
        }

        if (turns.Count > 0 && turns[^1].IsOpen)
        {
            text.Append(CultureInfo.InvariantCulture, $"It is still working: agents(action='status', conversationId={thread.Id}, waitSeconds={AgentDelegation.MaxWaitSeconds}).");
        }
        else if (turns.Count > 0 && GoOn(turns[^1], maxTurns, thread.SavedTurn) is { } goOn)
        {
            text.AppendLine(goOn);
            text.Append("A whole answer: agents(action='status', taskId=<id>).");
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>How to go on after a turn of a conversation ended; null for a task that stands alone or a conversation that is lost.</summary>
    private static string? GoOn(AgentTask task, int maxTurns, int? savedTurn)
    {
        if (task.ThreadId is not { } id || task.EndReason == AgentEndReason.ConversationLost)
        {
            return null;
        }

        if (task.ThreadTurn >= maxTurns)
        {
            return $"Conversation {id} has used its {AgentWords.Count(maxTurns, "turn")}. For more, start a new one with action run and say what this one settled.";
        }

        var ask = $"agents(action='ask', conversationId={id}, prompt='<what is still open>', waitSeconds={AgentDelegation.MaxWaitSeconds})";
        if (task.Status == AgentTaskStatus.Succeeded)
        {
            return $"Conversation {id}, turn {task.ThreadTurn} of at most {maxTurns}. The agent keeps everything it read. If the answer is thin, unclear, unproven or asks you something, go on in the same conversation: {ask}. If it is enough, there is nothing to close.";
        }

        var knows = task.StartedUtc is null ? "."
            : savedTurn == task.ThreadTurn ? ". The agent still has what it read in this turn, so ask only for what is missing."
            : ", and the agent is told that this turn did not finish and what it was asked. It no longer has what it read in this turn.";
        return $"Conversation {id}, turn {task.ThreadTurn} of at most {maxTurns}, is still open: {ask} goes on{knows}";
    }

    private static string Outcome(AgentTask task) => task.Status switch
    {
        AgentTaskStatus.Succeeded when !string.IsNullOrWhiteSpace(task.Summary) => " → " + Short(task.Summary, MaxListAnswerChars),
        AgentTaskStatus.Failed or AgentTaskStatus.Cancelled when task.Error is { } error => " → " + Short(error, MaxListAnswerChars),
        _ => string.Empty,
    };
    public static string Tasks(IReadOnlyList<AgentTask> tasks, int page, bool more, string scope)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Count == 0)
        {
            return page == 1 ? $"No tasks ({scope})." : $"No tasks on page {page} ({scope}).";
        }

        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Tasks, {scope}, newest first (page {page}):");
        foreach (var task in tasks)
        {
            var turn = task.ThreadId is { } thread ? $" · conversation {thread}, turn {task.ThreadTurn}" : string.Empty;
            text.Append(CultureInfo.InvariantCulture, $"- #{task.Id} {task.AgentName} · {task.Status.ToString().ToLowerInvariant()}{turn} · {Utc(task.CreatedUtc)} · {Short(task.Prompt, MaxPromptChars)}{Outcome(task)}");

            text.AppendLine();
        }

        if (more)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"More: the same call with page={page + 1}.");
        }

        text.Append("A whole answer: agents(action='status', taskId=<id>).");
        return text.ToString();
    }

    /// <summary>"34 s", "1 min 35 s", "3 h 10 min", from two days on "6 d 23 h".</summary>
    public static string Duration(TimeSpan span)
    {
        var seconds = Math.Max(0, (long)span.TotalSeconds);
        return seconds switch
        {
            < 60 => $"{seconds} s",
            < 3600 => $"{seconds / 60} min {seconds % 60} s",
            < 172_800 => $"{seconds / 3600} h {seconds % 3600 / 60} min",
            _ when seconds % 86_400 < 3600 => $"{seconds / 86_400} d",
            _ => $"{seconds / 86_400} d {seconds % 86_400 / 3600} h",
        };
    }

    public static string Short(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : Start(line, max - 1).TrimEnd() + "…";
    }

    /// <summary>At most the first characters of a text, never half of an emoji.</summary>
    public static string Start(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length <= max ? text : text[..(max > 0 && char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }

    private static string StateOf(AgentListItem item)
    {
        if (!item.Agent.Settings.Enabled)
        {
            return "switched off";
        }

        var queued = item.Summary?.Queued ?? 0;
        var running = item.Summary?.Running ?? 0;
        return (running, queued) switch
        {
            (0, 0) => "idle",
            (0, _) => $"{queued} queued",
            (_, 0) => "busy",
            _ => $"busy, {queued} queued",
        };
    }

    private static string Ran(AgentTask task) =>
        task.StartedUtc is { } started && task.FinishedUtc is { } finished ? Duration(finished - started) : "0 s";

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
