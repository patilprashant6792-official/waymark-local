using Waymark.Core.Tools;

namespace Waymark.Host.Ui;

/// <summary>
/// How a tool family looks wherever the admin UI shows it (the Home line, its family switch, the Tools page): one icon shape per family, so the
/// family never rests on colour alone, and the CSS class that sets <c>--wm-group</c> to the family's colour (components.css).
/// </summary>
public static class ToolGroupView
{
    public static string Icon(ToolGroup group) => group switch
    {
        ToolGroup.Guide => MudBlazor.Icons.Material.Outlined.Explore,
        ToolGroup.Code => MudBlazor.Icons.Material.Outlined.Code,
        ToolGroup.Memory => MudBlazor.Icons.Material.Outlined.Psychology,
        ToolGroup.Files => MudBlazor.Icons.Material.Outlined.EditNote,
        ToolGroup.Packages => MudBlazor.Icons.Material.Outlined.Inventory2,
        ToolGroup.Commands => MudBlazor.Icons.Material.Outlined.PlayCircle,
        ToolGroup.Agents => MudBlazor.Icons.Material.Outlined.SmartToy,
        ToolGroup.Connectors => MudBlazor.Icons.Material.Outlined.Cable,
        _ => MudBlazor.Icons.Material.Outlined.Extension,
    };

    /// <summary>What the family covers, for tooltips and screen readers.</summary>
    public static string Description(ToolGroup group) => group switch
    {
        ToolGroup.Guide => "Guide: the way in, the overview and the workspace guides",
        ToolGroup.Code => "Code: finding and reading source code",
        ToolGroup.Memory => "Memory: flows and notes about the code",
        ToolGroup.Files => "Files: creating, editing, moving and deleting files",
        ToolGroup.Packages => "Packages: what a NuGet, PyPI, npm or Maven package exposes",
        ToolGroup.Commands => "Commands: builds, tests, git, scripts and terminals",
        ToolGroup.Agents => "Agents: giving work to Waymark's background agents",
        ToolGroup.Connectors => "Connectors: what the agents of your connected apps do in them",
        _ => "Other",
    };

    /// <summary>The family switch above the Home line shows the families that have tools, never Other.</summary>
    public static IReadOnlyList<ToolGroup> Switchable { get; } = [.. ToolGroups.Ordered.Where(group => group != ToolGroup.Other)];

    /// <summary>The Home line filter that keeps one family's lines.</summary>
    public static LineFilter FilterOf(ToolGroup group) => group switch
    {
        ToolGroup.Guide => LineFilter.Guide,
        ToolGroup.Code => LineFilter.Code,
        ToolGroup.Memory => LineFilter.Memory,
        ToolGroup.Files => LineFilter.Files,
        ToolGroup.Packages => LineFilter.Packages,
        ToolGroup.Commands => LineFilter.Commands,
        ToolGroup.Agents => LineFilter.Agents,
        ToolGroup.Connectors => LineFilter.Connectors,
        _ => LineFilter.All,
    };

    /// <summary>The family named in the page address (<c>?group=code</c>); null for none or an unknown name.</summary>
    public static ToolGroup? Parse(string? name)
    {
        var wanted = name?.Trim();
        foreach (var group in Switchable)
        {
            if (string.Equals(ToolGroups.Title(group), wanted, StringComparison.OrdinalIgnoreCase))
            {
                return group;
            }
        }

        return null;
    }
}
