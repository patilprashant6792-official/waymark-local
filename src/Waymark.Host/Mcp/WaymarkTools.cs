using System.ComponentModel;
using ModelContextProtocol.Server;
using Waymark.Core.Guides;
using Waymark.Core.Tools;

namespace Waymark.Host.Mcp;

/// <summary>Tools that belong to Waymark itself rather than to one of its modules.</summary>
[McpServerToolType]
public sealed class WaymarkTools
{
    // The guide itself is added to this result by the call pipeline (it always counts as asked for), after the secret check and the size limit.
    // With a workspace the pipeline sends that workspace's guide instead, and refuses an unknown or switched-off workspace before this runs.
    // Internal: always on and not on the Tools page. It is the way in, and a successful call also proves the connection works.
    [McpServerTool(Name = GuideRules.OverviewTool, ReadOnly = true, Idempotent = true)]
    [InternalTool]
    [Description(
        "Returns the Waymark overview, or one workspace's guide. The overview: what each tool group (code, packages, files, commands) does, how approvals and long-running commands work, the owner's own instructions, the workspaces, and which tools and gates are on now. " +
        "A workspace's guide: the owner's instructions for it, its saved flows and its command gates.\n" +
        "USE: once at the start of a conversation, before any other Waymark call; with a workspace, once before you change anything in it. Call again only when a result says the overview or guide changed. " +
        "Each group's detailed usage guide comes separately, with guide: true on your first call to that group.\n" +
        "PARAMS: workspace: leave it empty (or '*') for the overview; a name from the overview's workspace list returns that workspace's guide instead.\n" +
        "BEHAVIOR: the guide is placed in the reply before this tool's one-line result, after the usual secret check and size limit. A successful call also proves Waymark is reachable. An unknown or switched-off workspace is an error that lists the workspaces that are on.\n" +
        "RETURNS: the overview or the workspace guide as Markdown, then one line saying where it is.")]
    public static string Overview(
        [Description("Optional: a workspace name as shown in the overview, to receive that workspace's guide. Leave empty (or '*') for the overview.")]
        string? workspace = null) =>
        string.IsNullOrWhiteSpace(workspace) || workspace.Trim() == "*"
            ? "The Waymark overview is in the block above this line."
            : "The guide of that workspace is in the block above this line.";
}
