namespace Waymark.Core.Tools;

/// <summary>
/// The families of tools as the owner thinks of them, in the order the guide introduces them: the way in, reading code, the memory of the code,
/// changing files, package APIs and commands. The admin UI gives each its own colour and icon, so the Home line and the Tools page read alike.
/// </summary>
public enum ToolGroup
{
    /// <summary>Anything that is not one of the families below: a tool added later, or a line that is no tool call (a terminal event).</summary>
    Other,

    /// <summary>The way in: the overview and the workspace guides.</summary>
    Guide,

    /// <summary>Finding and reading source code.</summary>
    Code,

    /// <summary>Flows and notes: the memory of a codebase.</summary>
    Memory,

    /// <summary>Creating, editing, moving and deleting files and folders.</summary>
    Files,

    /// <summary>What a NuGet, PyPI or npm package exposes.</summary>
    Packages,

    /// <summary>Builds, tests, git, scripts and terminals: anything that runs a program.</summary>
    Commands,

    /// <summary>Giving work to Waymark's own background agents and following it, and what those agents report on the wall.</summary>
    Agents,

    /// <summary>What the agents of connected apps do in those apps. No other caller has these tools.</summary>
    Connectors,
}

/// <summary>The one place that says which family a tool belongs to. Tools are named by family prefix, so a new tool joins its family by its name.</summary>
public static class ToolGroups
{
    /// <summary>The families in the order the UI lists them; <see cref="ToolGroup.Other"/> comes last.</summary>
    public static IReadOnlyList<ToolGroup> Ordered { get; } =
        [ToolGroup.Guide, ToolGroup.Code, ToolGroup.Memory, ToolGroup.Files, ToolGroup.Packages, ToolGroup.Commands, ToolGroup.Agents, ToolGroup.Connectors, ToolGroup.Other];

    // Longest prefixes first is not needed: no prefix is the start of another.
    private static readonly (string Prefix, ToolGroup Group)[] Prefixes =
    [
        ("waymark_", ToolGroup.Guide),
        ("code_", ToolGroup.Code),
        ("memory_", ToolGroup.Memory),
        ("file_", ToolGroup.Files),
        ("folder_", ToolGroup.Files),
        ("pkg_", ToolGroup.Packages),
        ("cmd_", ToolGroup.Commands),
        ("agents", ToolGroup.Agents),
        (Waymark.Core.Agents.WallRules.ToolName, ToolGroup.Agents),
        (Waymark.Core.Connectors.ConnectorRules.ToolPrefix, ToolGroup.Connectors),
    ];

    /// <summary>
    /// The family of a tool by its name ("code_grep" → Code). A command operation ("dotnet.test", "git.add"), which names a waiting command before
    /// its call returned, is a command too. Unknown or empty names are <see cref="ToolGroup.Other"/>.
    /// </summary>
    public static ToolGroup Of(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return ToolGroup.Other;
        }

        foreach (var (prefix, group) in Prefixes)
        {
            if (toolName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return group;
            }
        }

        // Tool names never contain a dot; command operations always do ("shell.run", "terminal.shell_input").
        return toolName.Contains('.', StringComparison.Ordinal) ? ToolGroup.Commands : ToolGroup.Other;
    }

    /// <summary>The tool-name prefixes of a family, for queries over stored calls; empty for <see cref="ToolGroup.Other"/>.</summary>
    public static IReadOnlyList<string> PrefixesOf(ToolGroup group) =>
        [.. Prefixes.Where(entry => entry.Group == group).Select(entry => entry.Prefix)];

    /// <summary>The family's name as the UI writes it.</summary>
    public static string Title(ToolGroup group) => group switch
    {
        ToolGroup.Guide => "Guide",
        ToolGroup.Code => "Code",
        ToolGroup.Memory => "Memory",
        ToolGroup.Files => "Files",
        ToolGroup.Packages => "Packages",
        ToolGroup.Commands => "Commands",
        ToolGroup.Agents => "Agents",
        ToolGroup.Connectors => "Connectors",
        _ => "Other",
    };

    /// <summary>The CSS class suffix of a family: the UI colours <c>wm-g-code</c> and friends.</summary>
    public static string Css(ToolGroup group) => "wm-g-" + group.ToString().ToLowerInvariant();
}
