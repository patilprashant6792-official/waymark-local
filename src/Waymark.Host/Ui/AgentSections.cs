using System.Globalization;

namespace Waymark.Host.Ui;

/// <summary>One half of an agent's page: its address below /agents/{id} and its name on the switch.</summary>
public sealed record AgentSection(string Slug, string Title)
{
    public string Href(long agentId) => Slug.Length == 0 ? AgentSections.Root(agentId) : $"{AgentSections.Root(agentId)}/{Slug}";
}

/// <summary>What the address names under Work: a conversation, a task, or an empty box for something new; nothing means the newest.</summary>
public sealed record AgentPlace(long? Chat = null, long? TaskId = null, bool New = false);

/// <summary>The three sides of the agents' page.</summary>
public enum AgentsSide
{
    /// <summary>What they ask and report.</summary>
    Wall,

    /// <summary>Everything they did.</summary>
    Trail,

    /// <summary>Who they are.</summary>
    Team
}

/// <summary>
/// The two halves of an agent's page: Work (what was asked and what it answered) and Settings (who it is, when it works, what it may do). The
/// addresses of the five tabs the page had before still work: links to them are in notes, tasks and browser histories.
/// </summary>
public static class AgentSections
{
    /// <summary>The id of the jobs part of Settings, for links that go straight there.</summary>
    public const string JobsAnchor = "agent-jobs";
    public const string LimitsAnchor = "agent-far";
    public const string ToolsAnchor = "agent-may";
    public const string ModelAnchor = "agent-model";

    private const string OldInstructions = "instructions";
    private const string OldTools = "tools";
    private const string OldAutomation = "automation";

    public static readonly AgentSection Work = new(string.Empty, "Work");
    public static readonly AgentSection Settings = new("settings", "Settings");

    public static IReadOnlyList<AgentSection> All { get; } = [Work, Settings];

    /// <summary>What the page of the agents is called: where the team comes back to, with its wall, its trail and its people.</summary>
    public const string Title = "Base camp";

    /// <summary>The page opens on the wall: what the agents ask and report.</summary>
    public const string Wall = "agents";
    public const string WallView = "wall";

    /// <summary>Its second side: what every agent did, from where the owner was.</summary>
    public const string TrailView = "trail";
    public const string Trail = $"{Wall}?view={TrailView}";

    /// <summary>Its third side: the agents themselves, as cards.</summary>
    public const string TeamView = "team";
    public const string Team = $"{Wall}?view={TeamView}";

    /// <summary>What Claude may do with agents: create them, ask to change them, and the limits.</summary>
    public const string Rules = $"{Wall}/rules";

    /// <summary>What was kept off the wall, and the owner's rules for it.</summary>
    public const string Held = $"{Wall}/held";

    /// <summary>The wall with only what one agent asks and reports.</summary>
    public static string WallHref(long? who) => who is { } agent ? string.Create(CultureInfo.InvariantCulture, $"{Wall}?view={WallView}&who={agent}") : Wall;

    /// <summary>The ids of one report and one question on the wall, and the addresses that go straight to them.</summary>
    public static string PostId(long id) => string.Create(CultureInfo.InvariantCulture, $"post-{id}");

    public static string QuestionId(long id) => string.Create(CultureInfo.InvariantCulture, $"question-{id}");

    public static string PostHref(long id) => $"{Wall}#{PostId(id)}";

    public static string QuestionHref(long id) => $"{Wall}#{QuestionId(id)}";
    /// <summary>The trail with one run open, and as narrow as it was: one agent's runs, or those that failed today.</summary>
    public static string TrailHref(long? run = null, long? who = null, bool failed = false)
    {
        var parts = new List<string>(3);
        if (run is { } task)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"run={task}"));
        }

        if (who is { } agent)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"who={agent}"));
        }

        if (failed)
        {
            parts.Add("failed=true");
        }

        return parts.Count == 0 ? Trail : $"{Trail}&{string.Join('&', parts)}";
    }

    /// <summary>
    /// Which side an address means: the one it names, and without a name the wall. Links from before the wall name a run, an agent or failed runs but no
    /// side; they are the trail's.
    /// </summary>
    public static AgentsSide SideOf(string? view, bool namesRuns) => view?.ToLowerInvariant() switch
    {
        TeamView => AgentsSide.Team,
        TrailView => AgentsSide.Trail,
        null when namesRuns => AgentsSide.Trail,
        _ => AgentsSide.Wall,
    };

    public static string SideHref(AgentsSide side) => side switch
    {
        AgentsSide.Trail => Trail,
        AgentsSide.Team => Team,
        _ => Wall,
    };

    /// <summary>The id of a run's entry on the trail, to bring it into view.</summary>
    public static string RunId(long taskId) => string.Create(CultureInfo.InvariantCulture, $"run-{taskId}");

    /// <summary>The half an address segment names, the tabs of the older page included; Work for none or an unknown one.</summary>
    public static AgentSection Find(string? slug) => slug?.ToLowerInvariant() switch
    {
        "settings" or OldInstructions or OldTools or OldAutomation => Settings,
        _ => Work,
    };

    public static string JobsHref(long agentId) => $"{Settings.Href(agentId)}#{JobsAnchor}";

    /// <summary>One conversation in the chat.</summary>
    public static string ConversationHref(long agentId, long threadId) => string.Create(CultureInfo.InvariantCulture, $"{Root(agentId)}?chat={threadId}");

    /// <summary>One task in the chat: on its own, or as the turn of its conversation.</summary>
    public static string TaskHref(long agentId, long taskId) => string.Create(CultureInfo.InvariantCulture, $"{Root(agentId)}?task={taskId}");

    /// <summary>An empty message box, for a new conversation or a new task.</summary>
    public static string NewHref(long agentId) => $"{Root(agentId)}?new=true";

    /// <summary>Settings with a new job filled in from a task.</summary>
    public static string JobFromTaskHref(long agentId, long taskId) => string.Create(CultureInfo.InvariantCulture, $"{Settings.Href(agentId)}?fromTask={taskId}#{JobsAnchor}");

    /// <summary>The parts of Settings a failed run sends the owner to: its limits, its tools or its model.</summary>
    public static string LimitsHref(long agentId) => $"{Settings.Href(agentId)}#{LimitsAnchor}";

    public static string ToolsHref(long agentId) => $"{Settings.Href(agentId)}#{ToolsAnchor}";

    public static string ModelHref(long agentId) => $"{Settings.Href(agentId)}#{ModelAnchor}";

    /// <summary>The address of what was open under Work, to go back to it.</summary>
    public static string WorkHref(long agentId, AgentPlace place)
    {
        ArgumentNullException.ThrowIfNull(place);
        return place switch
        {
            { New: true } => NewHref(agentId),
            { TaskId: { } task } => TaskHref(agentId, task),
            { Chat: { } chat } => ConversationHref(agentId, chat),
            _ => Work.Href(agentId),
        };
    }

    /// <summary>The audit trail with one agent's tool calls only, all that are kept.</summary>
    public static string CallsHref(string clientId) => $"audit?kind=tool&q={Uri.EscapeDataString(clientId)}";

    internal static string Root(long agentId) => string.Create(CultureInfo.InvariantCulture, $"agents/{agentId}");
}
