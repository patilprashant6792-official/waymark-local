using MudBlazor;

namespace Waymark.Host.Components.Layout;

public enum NavGroup
{
    Start,
    Activity,
    Team,
    Access,
    Setup
}

/// <summary>Which count, if any, the menu shows beside an entry.</summary>
public enum NavBadge
{
    None,
    Approvals,
    Commands,
    Agents
}

/// <param name="Child">Drawn under the entry before it, as a part of it.</param>
/// <param name="PickerOnly">Found with Ctrl K, but not in the menu: the header has a button for it.</param>
/// <param name="Hidden">In neither; the page and its address stay.</param>
public sealed record NavEntry(
    string Title, string Href, string Icon, NavGroup Group, string Hint, string Keywords, NavBadge Badge = NavBadge.None, bool Exact = false, bool Child = false, bool PickerOnly = false, bool Hidden = false);

/// <summary>
/// The one list of pages. The menu and the Ctrl K picker read it, so a page is renamed, added or hidden in exactly one
/// place. All icons are from the outlined set. The menu never scrolls: shell.css makes its rows lower on a low window, which
/// works for <see cref="MaxInMenu"/> of them.
/// </summary>
public static class NavCatalog
{
    /// <summary>More rows than this would not fit a window 600 pixels high. A new page then goes under another one or into the picker only.</summary>
    public const int MaxInMenu = 15;

    public static IReadOnlyList<NavEntry> All { get; } =
    [
        new("Home", string.Empty, Icons.Material.Outlined.Home, NavGroup.Start, "The live line of tool calls, terminal lanes and output", "home dashboard overview start line sequence calls held apps terminal lanes", Exact: true),
        new("Approvals", "approvals", Icons.Material.Outlined.HowToReg, NavGroup.Start, "Commands and apps waiting for your decision", "pairing connect clients approve deny waiting", NavBadge.Approvals),
        new("Console", "console", Icons.Material.Outlined.Computer, NavGroup.Activity, "Commands Claude runs, live", "terminal output shell run", NavBadge.Commands),
        new("Audit", "audit", Icons.Material.Outlined.History, NavGroup.Activity, "Every call, stored, plus the live log", "history log trail live activity watcher auth errors"),
        new("Stats", "stats", Icons.Material.Outlined.Insights, NavGroup.Activity, "Tokens, secrets hidden, workspaces and packages", "stats tokens usage secrets hidden exposure ledger workspaces packages kpi"),
        new(Waymark.Host.Ui.AgentSections.Title, "agents", Icons.Material.Outlined.Cabin, NavGroup.Team, "Your agents: what they ask and report, what they did, and who they are", "agents ai claude anthropic background queue tasks workers schedule memory curator haiku trigger chain job cron give work run wall posts questions reports trail team basecamp", NavBadge.Agents),
        // Under Base camp: an app is used only through agents of its own.
        new("Connectors", "connectors", Icons.Material.Outlined.Cable, NavGroup.Team, "Connected apps, each with its own agents", "apps data docs documentation search context7 deepwiki mdn grep exa install playwright browser chrome devtools mobile simulator angular primer", Child: true),
        new("Host prompt", "guides", Icons.Material.Outlined.MenuBook, NavGroup.Team, "Your instructions for every connected agent", "guides instructions skills teach prompts"),
        new("Workspaces", "workspaces", Icons.Material.Outlined.Folder, NavGroup.Access, "Folders Claude may read", "folders index access rules flows"),
        new("Tools", "tools", Icons.Material.Outlined.Build, NavGroup.Access, "Switch tools on or off", "profiles token"),
        new("Commands", "commands", Icons.Material.Outlined.Tune, NavGroup.Access, "What Claude may run", "gates off ask auto shell trust"),
        new("Packages", "packages", Icons.Material.Outlined.Inventory2, NavGroup.Access, "Package index", "nuget pypi npm maven java packages explorer cache"),
        // Hidden until we decide what it does; the page and its route stay.
        new("Vault", "vault", Icons.Material.Outlined.Lock, NavGroup.Access, "Named secrets", "secrets passwords", Hidden: true),
        new("Access keys", "access-keys", Icons.Material.Outlined.VpnKey, NavGroup.Access, "Keys for clients", "api tokens"),
        new("Safety", "safety", Icons.Material.Outlined.Shield, NavGroup.Access, "Risks and safeguards", "risk danger leak redact secrets"),
        new("Setup", "setup", Icons.Material.Outlined.Settings, NavGroup.Setup, "Tunnel, public address and local MCP address", "ngrok tunnel domain mcp local localhost url connector claude code cursor codex"),
        new("Feedback", "feedback", Icons.Material.Outlined.Feedback, NavGroup.Setup, "Send feedback to the author", "bug idea question report email contact mail", PickerOnly: true)
    ];

    /// <summary>What the Ctrl K picker lists.</summary>
    public static IEnumerable<NavEntry> Visible => All.Where(entry => !entry.Hidden);

    public static IEnumerable<NavEntry> Menu => Visible.Where(entry => !entry.PickerOnly);

    /// <summary>The heading over a group; none over the first, and a line instead over the last.</summary>
    public static string? GroupLabel(NavGroup group) => group switch
    {
        NavGroup.Activity => "Activity",
        NavGroup.Team => "AI team",
        NavGroup.Access => "Access",
        _ => null
    };
}
