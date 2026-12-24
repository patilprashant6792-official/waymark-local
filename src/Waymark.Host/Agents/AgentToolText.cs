using System.Globalization;
using System.Text;
using Waymark.Core.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>One agent as the agents tool lists it: the agent, its queue today, its jobs, and why its tasks cannot start now (null when they can).</summary>
public sealed record AgentListItem(AgentDefinition Agent, AgentTaskSummary? Summary, IReadOnlyList<AgentJob> Jobs, string? Held = null);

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
            var workspaces = settings.Workspaces.Count == 0 ? "any workspace" : "workspaces: " + string.Join(", ", settings.Workspaces);
            var calls = settings.Tools.Contains(AgentPrompt.AgentToolName, StringComparer.Ordinal) ? ", can call agents" : string.Empty;
            text.AppendLine(CultureInfo.InvariantCulture, $"  {settings.Model} · {workspaces} · {settings.Tools.Count} tools{calls} · {StateOf(item)}");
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
        return text.ToString();
    }

    /// <summary>One task: where it stands, and for a finished task the agent's answer or why it did not finish.</summary>
    /// <param name="ahead">Queued tasks of the same agent that start first, for a queued task.</param>
    /// <param name="note">One more line, such as why Waymark did not wait.</param>
    /// <param name="held">Why a queued task cannot start now, for the client to pass on to the owner; null when it only waits its turn.</param>
    public static string Task(AgentTask task, int? ahead, DateTimeOffset now, string? note, string? held = null)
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
                    $"running for {Duration(now - (task.StartedUtc ?? now))}, {task.Turns} turns and {task.ToolCalls} tool calls so far.");
                break;
            case AgentTaskStatus.Succeeded:
                text.AppendLine(CultureInfo.InvariantCulture, $"done in {Ran(task)}, {task.Turns} turns, {task.ToolCalls} tool calls, {AgentsView.Tokens(task.Usage.Total)} tokens.");
                text.AppendLine("Answer:");
                text.AppendLine(string.IsNullOrWhiteSpace(task.Summary) ? "(The agent ended without a final message.)" : task.Summary.Trim());
                break;
            case AgentTaskStatus.Failed:
                text.AppendLine(CultureInfo.InvariantCulture, $"failed after {Ran(task)}: {task.Error ?? "no reason was recorded"}");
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

        return text.ToString().TrimEnd();
    }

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
            text.Append(CultureInfo.InvariantCulture, $"- #{task.Id} {task.AgentName} · {task.Status.ToString().ToLowerInvariant()} · {Utc(task.CreatedUtc)} · {Short(task.Prompt, MaxPromptChars)}");
            if (task.Status == AgentTaskStatus.Succeeded && !string.IsNullOrWhiteSpace(task.Summary))
            {
                text.Append(" → ").Append(Short(task.Summary, MaxListAnswerChars));
            }
            else if (task.Status is AgentTaskStatus.Failed or AgentTaskStatus.Cancelled && task.Error is { } error)
            {
                text.Append(" → ").Append(Short(error, MaxListAnswerChars));
            }

            text.AppendLine();
        }

        if (more)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"More: the same call with page={page + 1}.");
        }

        text.Append("A whole answer: agents(action='status', taskId=<id>).");
        return text.ToString();
    }

    public static string Duration(TimeSpan span)
    {
        var seconds = Math.Max(0, (long)span.TotalSeconds);
        return seconds switch
        {
            < 60 => $"{seconds} s",
            < 3600 => $"{seconds / 60} min {seconds % 60} s",
            _ => $"{seconds / 3600} h {seconds % 3600 / 60} min",
        };
    }

    public static string Short(string text, int max)
    {
        ArgumentNullException.ThrowIfNull(text);
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..(max - 1)].TrimEnd() + "…";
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
