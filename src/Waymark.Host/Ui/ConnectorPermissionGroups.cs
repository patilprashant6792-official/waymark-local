using Waymark.Core.Connectors;
using Waymark.Host.Connectors;

namespace Waymark.Host.Ui;

/// <summary>The tools of an app as the permissions of one agent list them.</summary>
public static class ConnectorPermissionGroups
{
    /// <summary>
    /// What waits for the owner first, then what changes something, then what looks; each with the tools that hold every word of the search. A group
    /// without such a tool is left out.
    /// </summary>
    public static IReadOnlyList<ConnectorToolGroup> Of(ConnectorAgentRow row, string? query)
    {
        var words = (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return
        [
            .. ConnectorsView.Groups(row)
                .Select(group => group with { Tools = [.. group.Tools.Where(tool => words.All(word => Has(tool, word)))] })
                .Where(group => group.Tools.Count > 0)
                .OrderBy(group => group.ToCheck ? 0 : group.Tools[0].Kind == ConnectorToolKind.Change ? 1 : 2),
        ];
    }

    private static bool Has(ConnectorTool tool, string word) =>
        tool.Label.Contains(word, StringComparison.OrdinalIgnoreCase) || tool.RemoteName.Contains(word, StringComparison.OrdinalIgnoreCase)
        || tool.Description?.Contains(word, StringComparison.OrdinalIgnoreCase) == true;
}
