using MudBlazor;

namespace Waymark.Host.Ui;

/// <summary>One tab of an agent's page: its address below /agents/{id} and how the tab strip shows it.</summary>
public sealed record AgentSection(string Slug, string Title, string Icon)
{
    public string Href(long agentId) => Slug.Length == 0 ? $"agents/{agentId}" : $"agents/{agentId}/{Slug}";
}

/// <summary>
/// The tabs of an agent's page, in order: what it did (Overview), what it is told (Instructions), what it may use (Tools), what starts it and
/// who it hands work to (Automation), and every task it ran (Runs).
/// </summary>
public static class AgentSections
{
    public static readonly AgentSection Overview = new(string.Empty, "Overview", Icons.Material.Outlined.Dashboard);
    public static readonly AgentSection Instructions = new("instructions", "Instructions", Icons.Material.Outlined.Description);
    public static readonly AgentSection Tools = new("tools", "Tools", Icons.Material.Outlined.Build);
    public static readonly AgentSection Automation = new("automation", "Automation", Icons.Material.Outlined.Schedule);
    public static readonly AgentSection Runs = new("runs", "Runs", Icons.Material.Outlined.History);

    public static IReadOnlyList<AgentSection> All { get; } = [Overview, Instructions, Tools, Automation, Runs];

    /// <summary>The section an address segment names; Overview for none or an unknown one.</summary>
    public static AgentSection Find(string? slug) =>
        All.FirstOrDefault(section => string.Equals(section.Slug, slug ?? string.Empty, StringComparison.OrdinalIgnoreCase)) ?? Overview;
}
