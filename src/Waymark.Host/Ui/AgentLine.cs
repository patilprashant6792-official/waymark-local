using System.Globalization;
using System.Text.RegularExpressions;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;

namespace Waymark.Host.Ui;

/// <summary>
/// The agent work a line of Home is about: a call of the agents tool names an agent and a task, and what that task does now is what the owner wants to
/// know, not that a status was asked. It says how the work stands now, also on the line of an older call.
/// </summary>
/// <param name="Agent">The agent's name (several: "a, b"); empty while only the task's number is known.</param>
/// <param name="TaskIds">The tasks that can be opened; empty when the call named none or they are no longer kept.</param>
public sealed record AgentLine(string Agent, IReadOnlyList<long> TaskIds)
{
    /// <summary>What the agent was asked, as a title.</summary>
    public string? Asked { get; init; }

    /// <summary>How the work stands: "Working: Read LineView.cs", "Done · 3 min 2 s · 12 calls", "Queued: No provider key".</summary>
    public string? Doing { get; init; }

    public StatusState State { get; init; } = StatusState.Off;

    /// <summary>True while an agent works on it.</summary>
    public bool Live { get; init; }

    /// <summary>True while all of it still waits for its turn, or for something the owner must do.</summary>
    public bool Waits { get; init; }

    /// <summary>How long it has been running; null unless it runs.</summary>
    public string? Running { get; init; }

    /// <summary>The conversation, for the line of a whole piece of work that is one; null for a task that stands alone and for the line of a call.</summary>
    public long? ThreadId { get; init; }

    /// <summary>How many times that conversation was asked something; 0 without one.</summary>
    public int Turns { get; init; }
}

/// <summary>Reads which agent work a call was about, and says how that work stands. Pure, so it is tested on its own.</summary>
public static partial class AgentLineView
{
    /// <summary>The arguments of the agents tool a line is read from.</summary>
    public const string AgentArgument = "agent";
    public const string PromptArgument = "prompt";
    public const string TaskArgument = "taskId";
    public const string TasksArgument = "taskIds";
    public const string ConversationArgument = "conversationId";
    public const string SpecsArgument = "specs";
    public const string RequestArgument = "requestId";

    /// <summary>The first letter of the keys of the lines of whole pieces of work on Home: a task that stands alone, and a conversation.</summary>
    private const char TaskKey = 't';
    private const char TalkKey = 'h';

    /// <summary>
    /// The work a stored call was about, from its arguments and the start of its answer (<see cref="AgentToolText.Task"/>: "Task #442 for name: ..."); null when
    /// it names neither an agent nor a task, such as a list of the agents.
    /// </summary>
    public static AgentLine? Of(IReadOnlyDictionary<string, string>? arguments, string? answer)
    {
        string? Get(string name) => arguments is not null && arguments.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
        var report = answer is null ? Match.Empty : Report().Match(answer);
        var ids = IdsIn(Get(TasksArgument));
        if (ids.Count == 0)
        {
            ids = IdsIn(report.Success ? report.Groups[1].Value : Get(TaskArgument));
        }

        var agent = Get(AgentArgument) ?? (report.Success ? report.Groups[2].Value : string.Empty);
        if (agent.Length == 0 && ids.Count == 0)
        {
            return null;
        }

        return new AgentLine(agent, ids)
        {
            Asked = Get(PromptArgument) is { } prompt ? AgentChatView.Title(prompt) : null,
            // What the answer said then: replaced by how the task stands now, as long as the task is kept.
            Doing = report.Success && ids.Count == 1 ? Capital(report.Groups[3].Value.Split(". ", 2)[0].TrimEnd('.')) : null,
        };
    }

    /// <summary>What a call asked for, for a line that shows no work of its own; the action is already beside the tool's name.</summary>
    /// <param name="get">The call's arguments, cleaned and cut.</param>
    public static string? Asks(Func<string, string?> get)
    {
        ArgumentNullException.ThrowIfNull(get);
        var tasks = (get(TasksArgument) ?? get(TaskArgument)) is { } ids ? "#" + ids.Replace(" ", string.Empty, StringComparison.Ordinal).Replace(",", ", #", StringComparison.Ordinal) : null;
        var talk = get(ConversationArgument) is { } conversation ? "conversation " + conversation : get(RequestArgument) is { } request ? "request " + request : null;
        return get("action")?.ToLowerInvariant() switch
        {
            "create" => "Create " + (get(SpecsArgument) ?? "agents"),
            "update" => "Change " + (get(AgentArgument) ?? "an agent"),
            "list" => get("query") is { } query ? $"Agents that match “{query}”" : "Which agents there are",
            "tasks" => talk is not null ? "The turns of " + talk : get(AgentArgument) is { } one ? "The tasks of " + one : "The tasks it asked for",
            "status" => "How " + (tasks ?? talk ?? "a task") + " stands",
            "cancel" => "Stop " + (tasks ?? talk ?? "a task"),
            _ => string.Join(": ", new[] { get(AgentArgument) ?? talk ?? tasks, get(PromptArgument) }.Where(part => part is not null)) is { Length: > 0 } words ? words : null,
        };
    }

    /// <summary>The names in the specs of a create call, read as text because the kept copy of a long call holds only its start. Null when there are none.</summary>
    public static string? SpecNames(string? specs) =>
        specs is null ? null : string.Join(", ", SpecName().Matches(specs).Select(match => match.Groups[1].Value)) is { Length: > 0 } names ? names : null;

    [GeneratedRegex("\"name\"\\s*:\\s*\"([A-Za-z0-9-]{2,40})\"", RegexOptions.CultureInvariant, 200)]
    private static partial Regex SpecName();

    /// <summary>The line with how its tasks stand now. Without any task left it keeps the words of the call, and there is nothing to open.</summary>
    /// <param name="tasks">The tasks that are still kept, by id.</param>
    /// <param name="now">What each running task does, by task id.</param>
    /// <param name="holds">Why an agent's queued work cannot start, by agent id.</param>
    public static AgentLine Resolve(AgentLine line, IReadOnlyDictionary<long, AgentTask> tasks, IReadOnlyDictionary<long, AgentNow> now, IReadOnlyDictionary<long, AgentHold> holds, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(holds);
        var found = line.TaskIds.Select(id => tasks.GetValueOrDefault(id)).OfType<AgentTask>().ToList();
        if (found.Count == 0)
        {
            return line with { TaskIds = [] };
        }

        var running = found.Where(task => task.Status == AgentTaskStatus.Running).ToList();
        line = line with
        {
            Agent = string.Join(", ", found.Select(task => task.AgentName).Distinct(StringComparer.Ordinal)),
            TaskIds = [.. found.Select(task => task.Id)],
            Live = running.Count > 0,
            Waits = found.All(task => task.Status == AgentTaskStatus.Queued),
            Running = running.Count > 0 ? AgentsView.Duration(running.MinBy(task => task.StartedUtc)!, at) : null,
        };
        if (found.Count > 1)
        {
            var worst = found.MinBy(task => Rank(task.Status))!;
            return line with
            {
                Asked = AgentWords.Count(found.Count, "task"),
                State = AgentsView.TaskState(worst).State,
                Doing = Capital(string.Join(", ", found.GroupBy(task => task.Status).OrderBy(group => Rank(group.Key)).Select(group =>
                    string.Create(CultureInfo.InvariantCulture, $"{group.Count()} {AgentsView.TaskState(group.Key).Text.ToLowerInvariant()}")))),
            };
        }

        var (state, doing) = Standing(found[0], now.GetValueOrDefault(found[0].Id), holds.GetValueOrDefault(found[0].AgentId), at);
        return line with { Asked = AgentChatView.Title(found[0].Prompt), State = state, Doing = doing };
    }

    /// <summary>
    /// The line of one piece of work, by its newest task. A conversation keeps its key from turn to turn, so it stays one line; the time is when it
    /// began while it is open, and when it ended after that.
    /// </summary>
    public static LineItem ItemOf(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var ran = task.StartedUtc is { } from && task.FinishedUtc is { } to && to > from ? (int?)Math.Min(int.MaxValue, (to - from).TotalMilliseconds) : null;
        var at = task.IsOpen ? task.StartedUtc ?? task.CreatedUtc : task.FinishedUtc ?? task.CreatedUtc;
        return new LineItem(
            KeyOf(task),
            at,
            task.IsOpen ? LineVerdict.Running : task.Status == AgentTaskStatus.Failed ? LineVerdict.Failed : LineVerdict.Passed,
            AgentPrompt.AgentToolName,
            task.Workspace,
            AgentEndReasons.Headline(task.Status, task.EndReason),
            null,
            ran,
            null,
            null,
            0,
            null,
            null,
            null,
            Actor: task.RequestedBy)
        {
            Work = new AgentLine(task.AgentName, [task.Id]) { ThreadId = task.ThreadId, Turns = task.ThreadTurn },
            // Said on its own: an open line keeps its place, but not the time of an earlier turn.
            WhenUtc = at,
        };
    }

    public static string KeyOf(long taskId) => TaskKey + taskId.ToString(CultureInfo.InvariantCulture);

    public static string KeyOf(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.ThreadId is { } thread ? TalkKey + thread.ToString(CultureInfo.InvariantCulture) : KeyOf(task.Id);
    }

    /// <summary>The conversation a line's key stands for; null for any other line.</summary>
    public static long? TalkOf(string? key) => IdOf(key, TalkKey);

    /// <summary>Whether a key is that of a whole piece of work, not of one call.</summary>
    public static bool IsWork(string? key) => TaskOf(key) is not null || TalkOf(key) is not null;

    /// <summary>The task a line's key stands for (<see cref="KeyOf"/>); null for the line of a call.</summary>
    public static long? TaskOf(string? key) => IdOf(key, TaskKey);

    private static long? IdOf(string? key, char kind) =>
        key is { Length: > 1 } && key[0] == kind && long.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>
    /// The line that goes on for an open one: a call on its way gets a new line once it has returned, and whoever watches its agent must not lose it
    /// just as the answer comes. The same key while the line is still there, or when no returned call is about the same tasks.
    /// </summary>
    /// <param name="open">The open line as it was last seen.</param>
    /// <param name="items">The lines as they are now.</param>
    public static string Successor(LineItem open, IReadOnlyList<LineItem> items)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(items);
        if (open is not { CallId: null, Work.TaskIds: { Count: > 0 } tasks } || IsWork(open.Key) || items.Any(item => item.Key == open.Key))
        {
            return open.Key;
        }

        // Several calls can be about one task (run, then status): this one is the first that returned after it began.
        return items.Where(item => item.CallId is not null && item.AtUtc >= open.AtUtc && item.Work is { } work && work.TaskIds.SequenceEqual(tasks))
            .MinBy(item => item.AtUtc)?.Key ?? open.Key;
    }

    private static (StatusState State, string Doing) Standing(AgentTask task, AgentNow? now, AgentHold? hold, DateTimeOffset at) => task.Status switch
    {
        AgentTaskStatus.Queued when hold is not null => (StatusState.Attention, "Queued: " + hold.Brief),
        AgentTaskStatus.Queued => (StatusState.Off, "Queued"),
        AgentTaskStatus.Running => (StatusState.Working, (now?.Intent is { Length: > 0 } intent ? intent : WordsOf(now?.Tool)) is { } what ? "Working: " + what : "Working"),
        AgentTaskStatus.Succeeded => (StatusState.Healthy, AgentChatView.TurnMeta(task, at) is { Length: > 0 } figures ? "Done · " + figures : "Done"),
        _ => (AgentsView.TaskState(task).State, AgentEndReasons.Headline(task.Status, task.EndReason)),
    };

    // Which of several tasks speaks for all: what still works, then what failed, then what waits.
    private static int Rank(AgentTaskStatus status) => status switch
    {
        AgentTaskStatus.Running => 0,
        AgentTaskStatus.Failed => 1,
        AgentTaskStatus.Queued => 2,
        AgentTaskStatus.Cancelled => 3,
        _ => 4,
    };

    private static List<long> IdsIn(string? text) =>
        [.. (text ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()];

    // A tool of a connected app has a long name made of its parts ("con_microsoft_learn_microsoft_docs_search"): as words it can be read.
    private static string? WordsOf(string? tool) => string.IsNullOrEmpty(tool) ? null
        : ConnectorRules.IsConnectorTool(tool) ? Capital(tool[ConnectorRules.ToolPrefix.Length..].Replace('_', ' '))
        : tool;
    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // Only the first line of the answer: an agent's own words further down could look the same.
    [GeneratedRegex(@"\ATask #(\d{1,18}) for ([^\s:]{1,100}): ([^\r\n]*)", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Report();
}
