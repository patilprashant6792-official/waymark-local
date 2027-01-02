using System.Globalization;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Notifications;

namespace Waymark.Host.Ui;

/// <summary>One half of an agent's page: its address below /agents/{id} and its name on the switch.</summary>
public sealed record AgentSection(string Slug, string Title)
{
    public string Href(long agentId) => Slug.Length == 0 ? AgentSections.Root(agentId) : $"{AgentSections.Root(agentId)}/{Slug}";
}

/// <summary>One tab of an agent's settings, with an address of its own below /agents/{id}.</summary>
public sealed record AgentSettingsTab(string Slug, string Title, string Icon)
{
    public string Href(long agentId) => $"{AgentSections.Root(agentId)}/{Slug}";
}

/// <summary>What the address names under Work: a conversation, a task, or an empty box for something new; nothing means the newest.</summary>
public sealed record AgentPlace(long? Chat = null, long? TaskId = null, bool New = false);

/// <summary>The three sides of the agents' page, in the order of the switch: what is new, who it is from, and only then every run.</summary>
public enum AgentsSide
{
    /// <summary>What they ask and report.</summary>
    Wall,

    /// <summary>Who they are.</summary>
    Team,

    /// <summary>Everything they did.</summary>
    Trail
}

/// <summary>
/// The two halves of an agent's page: Work (what was asked and what it answered) and Settings (who it is, when it works, what it may do), which has tabs.
/// The addresses the settings had before still work: links to them are in notes, tasks and browser histories.
/// </summary>
public static class AgentSections
{
    // The parts of the settings when they were one long page: an address with one of them opens the tab it became.
    private const string OldJobsAnchor = "agent-jobs";
    private const string OldLimitsAnchor = "agent-far";
    private const string OldToolsAnchor = "agent-may";
    private const string OldModelAnchor = "agent-model";
    private const string OldAutomation = "automation";

    public static readonly AgentSection Work = new(string.Empty, "Work");
    public static readonly AgentSection Settings = new("settings", "Settings");

    public static IReadOnlyList<AgentSection> All { get; } = [Work, Settings];

    public static readonly AgentSettingsTab ProfileTab = new("profile", "Profile", Icons.Material.Outlined.Person);
    public static readonly AgentSettingsTab InstructionsTab = new("instructions", "Instructions", Icons.Material.Outlined.Description);
    public static readonly AgentSettingsTab ModelTab = new("model", "Model and limits", Icons.Material.Outlined.Speed);
    public static readonly AgentSettingsTab ToolsTab = new("tools", "Tools", Icons.Material.Outlined.Build);
    public static readonly AgentSettingsTab HandoffsTab = new("handoffs", "Hand-offs", Icons.Material.Outlined.SubdirectoryArrowRight);
    public static readonly AgentSettingsTab ScheduleTab = new("schedule", "Schedule", Icons.Material.Outlined.Schedule);
    public static readonly AgentSettingsTab VersionsTab = new("versions", "Versions", Icons.Material.Outlined.History);

    /// <summary>For an agent of a connected app: what it may do with the app's tools, at the address of the tools.</summary>
    public static readonly AgentSettingsTab PermissionsTab = ToolsTab with { Title = "Permissions" };
    public static readonly AgentSettingsTab AppTab = new("app", "Its app", Icons.Material.Outlined.Cable);

    private static readonly IReadOnlyList<AgentSettingsTab> AgentTabs = [ProfileTab, InstructionsTab, ModelTab, ToolsTab, HandoffsTab, ScheduleTab, VersionsTab];
    private static readonly IReadOnlyList<AgentSettingsTab> ConnectorTabs = [ProfileTab, InstructionsTab, ModelTab, PermissionsTab, AppTab, ScheduleTab, VersionsTab];

    /// <summary>The tabs of an agent's settings. An app's agent hands no work on and has its app instead.</summary>
    public static IReadOnlyList<AgentSettingsTab> TabsOf(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.IsConnector ? ConnectorTabs : AgentTabs;
    }

    /// <summary>The tab an address segment names; the first for none, an unknown one, or one this agent does not have.</summary>
    public static AgentSettingsTab TabOf(AgentDefinition agent, string? slug)
    {
        var tabs = TabsOf(agent);
        return tabs.FirstOrDefault(tab => string.Equals(tab.Slug, slug, StringComparison.OrdinalIgnoreCase))
            ?? (string.Equals(slug, OldAutomation, StringComparison.OrdinalIgnoreCase) ? ScheduleTab : tabs[0]);
    }

    /// <summary>The tab an address from before the tabs means by the part of the page it names; null when it names none.</summary>
    public static AgentSettingsTab? TabOfAnchor(string? anchor) => anchor switch
    {
        OldJobsAnchor => ScheduleTab,
        OldLimitsAnchor or OldModelAnchor => ModelTab,
        OldToolsAnchor => ToolsTab,
        _ => null,
    };

    /// <summary>What the page of the agents is called: where the team comes back to, with its wall, its people and its trail.</summary>
    public const string Title = "Base camp";

    /// <summary>The page opens on the wall: what the agents ask and report.</summary>
    public const string Wall = "agents";
    public const string WallView = "wall";

    /// <summary>Its second side: the agents themselves.</summary>
    public const string TeamView = "team";
    public const string Team = $"{Wall}?view={TeamView}";

    /// <summary>Its third side: what every agent did, from where the owner was.</summary>
    public const string TrailView = "trail";
    public const string Trail = $"{Wall}?view={TrailView}";

    /// <summary>The team with only some of them, as the page's own filter shows it.</summary>
    public static string TeamHref(AgentTeamFilter filter) => AgentTeamView.SlugOf(filter) is { } slug ? $"{Team}&show={slug}" : Team;

    /// <summary>The team with one agent's details open and the list of calls that wait for a decision.</summary>
    public static string TeamDecideHref(long agentId) => string.Create(CultureInfo.InvariantCulture, $"{Team}&who={agentId}&{ApprovalNoticeText.OpenTrayQuery}");

    /// <summary>What Claude may do with agents: create them, ask to change them, and the limits.</summary>
    public const string Rules = $"{Wall}/rules";

    /// <summary>What was kept off the wall, and the owner's rules for it.</summary>
    public const string Held = $"{Wall}/held";

    /// <summary>The same page at the owner's rules, ready to be changed.</summary>
    public const string WallRulesId = "held-rules";
    public const string HouseRules = $"{Held}#{WallRulesId}";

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

    /// <summary>The half an address segment names, its tabs and those of the older page included; Work for none or an unknown one.</summary>
    public static AgentSection Find(string? slug) =>
        slug is not null && (string.Equals(slug, Settings.Slug, StringComparison.OrdinalIgnoreCase) || string.Equals(slug, OldAutomation, StringComparison.OrdinalIgnoreCase)
            || AgentTabs.Concat(ConnectorTabs).Any(tab => string.Equals(tab.Slug, slug, StringComparison.OrdinalIgnoreCase)))
            ? Settings : Work;

    public static string JobsHref(long agentId) => ScheduleTab.Href(agentId);

    /// <summary>One conversation in the chat.</summary>
    public static string ConversationHref(long agentId, long threadId) => string.Create(CultureInfo.InvariantCulture, $"{Root(agentId)}?chat={threadId}");

    /// <summary>One task in the chat: on its own, or as the turn of its conversation.</summary>
    public static string TaskHref(long agentId, long taskId) => string.Create(CultureInfo.InvariantCulture, $"{Root(agentId)}?task={taskId}");

    /// <summary>An empty message box, for a new conversation or a new task.</summary>
    public static string NewHref(long agentId) => $"{Root(agentId)}?new=true";

    /// <summary>Settings with a new job filled in from a task.</summary>
    public static string JobFromTaskHref(long agentId, long taskId) => string.Create(CultureInfo.InvariantCulture, $"{ScheduleTab.Href(agentId)}?fromTask={taskId}");

    /// <summary>The parts of Settings a failed run sends the owner to: its limits, its tools or its model.</summary>
    public static string LimitsHref(long agentId) => ModelTab.Href(agentId);

    public static string ToolsHref(long agentId) => ToolsTab.Href(agentId);

    public static string ModelHref(long agentId) => ModelTab.Href(agentId);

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
