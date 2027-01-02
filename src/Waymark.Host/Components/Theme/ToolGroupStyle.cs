using System.Text;
using Waymark.Core.Tools;

namespace Waymark.Host.Components.Theme;

/// <summary>
/// The tool-family colours as CSS variables, written once into the page head from <see cref="DesignSystem"/>: <c>--wm-g-code</c> and friends for
/// the light theme on <c>:root</c>, the dark ones under <c>:root[data-theme="dark"]</c>, which waymark.js sets before Blazor starts. A family
/// without a colour of its own (the way in, anything unknown) uses the hint grey.
/// </summary>
public static class ToolGroupStyle
{
    /// <summary>The variable that holds the colour of the owner's own agents, which belong to no tool family.</summary>
    public const string OwnAgentsVariable = "--wm-g-own";

    /// <summary>The variable that holds a family's colour.</summary>
    public static string Variable(ToolGroup group) => "--" + ToolGroups.Css(group);

    /// <summary>The style sheet; built once, it never changes while the app runs.</summary>
    public static string Css { get; } = Build();

    private static string Build()
    {
        var css = new StringBuilder();
        css.Append(":root{");
        Append(css, DesignSystem.Light.GroupCode, DesignSystem.Light.GroupMemory, DesignSystem.Light.GroupFiles, DesignSystem.Light.GroupPackages, DesignSystem.Light.GroupCommands, DesignSystem.Light.GroupAgents, DesignSystem.Light.GroupConnectors);
        css.Append(OwnAgentsVariable).Append(':').Append(DesignSystem.Light.OwnAgents).Append(';');
        css.Append("}:root[data-theme=\"dark\"]{");
        Append(css, DesignSystem.Dark.GroupCode, DesignSystem.Dark.GroupMemory, DesignSystem.Dark.GroupFiles, DesignSystem.Dark.GroupPackages, DesignSystem.Dark.GroupCommands, DesignSystem.Dark.GroupAgents, DesignSystem.Dark.GroupConnectors);
        css.Append(OwnAgentsVariable).Append(':').Append(DesignSystem.Dark.OwnAgents).Append(';');
        css.Append('}');
        return css.ToString();
    }

    private static void Append(StringBuilder css, string code, string memory, string files, string packages, string commands, string agents, string connectors)
    {
        foreach (var group in ToolGroups.Ordered)
        {
            var colour = group switch
            {
                ToolGroup.Code => code,
                ToolGroup.Memory => memory,
                ToolGroup.Files => files,
                ToolGroup.Packages => packages,
                ToolGroup.Commands => commands,
                ToolGroup.Agents => agents,
                ToolGroup.Connectors => connectors,
                _ => "var(--wm-hint)",
            };
            css.Append(Variable(group)).Append(':').Append(colour).Append(';');
        }
    }
}
