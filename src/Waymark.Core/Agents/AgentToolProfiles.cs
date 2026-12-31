using Waymark.Core.Guides;
using Waymark.Core.Tools;

namespace Waymark.Core.Agents;

/// <summary>One preset: a starting set of tools the owner can pick and then adjust.</summary>
public sealed record AgentToolProfile(string Id, string Title, string Description);

/// <summary>
/// Presets for an agent's tools, computed from the registry so a tool added later joins the preset it fits. No preset, and no agent, gets a
/// withheld tool (waymark_guide): the owner teaches each agent the tools it is given instead of the general guides. The pipeline still applies
/// the owner's tool switches on top: a tool switched off for everyone is off for agents too.
/// </summary>
public static class AgentToolProfiles
{
    public const string Memory = "memory";
    public const string Reader = "reader";
    public const string Editor = "editor";
    public const string Orchestrator = "orchestrator";

    private const string DeleteWord = "delete";

    public static IReadOnlyList<AgentToolProfile> All { get; } =
    [
        new(Memory, "Memory", "Reads code and keeps flows and notes: every code_ reading tool plus memory_recall and memory_save. Needs no approvals."),
        new(Reader, "Reader", "Every reading tool for code, memory and package APIs. No command tools, not even the ones that only list or stop runs. Needs no approvals."),
        new(Editor, "Editor", "Everything Reader has, plus creating, editing and moving files (never deleting). File changes follow the agent's approval setting."),
        new(Orchestrator, "Orchestrator", "Everything Reader has, plus the agents tool to give work to the agents you list under May call, and to wait for their answers."),
    ];

    // Reading means a Read-gate tool of the code, memory or package families. Some command tools are Read-gate too (cmd_list, cmd_stop), but they
    // act on running programs, so no preset hands them out; the owner can still pick them one by one.
    private static bool IsReading(ToolDescriptor tool) =>
        tool.Gate == ToolGate.Read && ToolGroups.Of(tool.Name) is ToolGroup.Code or ToolGroup.Memory or ToolGroup.Packages;
    /// <summary>The tool names a preset selects from the registered tools, sorted; empty for an unknown preset.</summary>
    public static IReadOnlyList<string> Resolve(string profile, IEnumerable<ToolDescriptor> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        Func<ToolDescriptor, bool>? wanted = profile switch
        {
            Memory => tool => tool.Gate == ToolGate.Read && ToolGroups.Of(tool.Name) is ToolGroup.Code or ToolGroup.Memory,
            Reader => IsReading,
            Editor => tool => IsReading(tool)
                || (ToolGroups.Of(tool.Name) == ToolGroup.Files && !tool.Name.Contains(DeleteWord, StringComparison.OrdinalIgnoreCase)),
            Orchestrator => tool => IsReading(tool) || ToolGroups.Of(tool.Name) == ToolGroup.Agents,
            _ => null,
        };
        if (wanted is null)
        {
            return [];
        }

        var list = tools as IReadOnlyCollection<ToolDescriptor> ?? tools.ToList();
        return
        [
            .. list.Where(tool => wanted(tool) && !IsWithheld(tool.Name) && !WallRules.IsWallTool(tool.Name))
                .Select(tool => tool.Name)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];
    }

    /// <summary>The preset whose tools equal the selection exactly, or null when the selection is custom.</summary>
    public static string? Match(IReadOnlyCollection<string> selected, IEnumerable<ToolDescriptor> tools)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var list = tools as IReadOnlyCollection<ToolDescriptor> ?? tools.ToList();
        var set = new HashSet<string>(selected.Where(name => !IsWithheld(name) && !WallRules.IsWallTool(name)), StringComparer.Ordinal);
        return All.Select(profile => profile.Id).FirstOrDefault(id => set.SetEquals(Resolve(id, list)));
    }

    /// <summary>
    /// Whether no agent may ever have this tool, whatever its saved settings say: waymark_guide, whose overview and workspace guides teach a
    /// fresh conversation in general. The owner trains each agent on its own tools instead, so agents never call it.
    /// </summary>
    public static bool IsWithheld(string toolName) => string.Equals(toolName, GuideRules.OverviewTool, StringComparison.Ordinal);

    /// <summary>The tools the owner may give an agent: the registered ones less the withheld and the wall's, which every agent has without being given them.</summary>
    public static IReadOnlyList<ToolDescriptor> Offered(IEnumerable<ToolDescriptor> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return [.. tools.Where(tool => !IsWithheld(tool.Name) && !WallRules.IsWallTool(tool.Name))];
    }
}
