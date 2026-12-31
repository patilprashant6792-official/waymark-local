using System.Security.Claims;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Waymark.Core.Agents;

namespace Waymark.Host.Agents;

/// <summary>
/// The agent branch of the tool pipeline, in one place so the pipeline and its end-to-end test run the same code: a caller signed in with an agent
/// grant sees and calls only the grant's tools and workspaces; a caller whose grant ended sees nothing and is refused; every other caller is untouched.
/// </summary>
public static class AgentToolAccess
{
    public const string EndedRefusal = "This agent's task has ended; its access ended with it.";

    /// <summary>The tools a caller may see from the ones the switches left on.</summary>
    public static IList<Tool> Filter(AgentGrants grants, ClaimsPrincipal? user, IList<Tool> tools)
    {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(tools);
        var (grant, ended) = grants.FromUser(user);
        if (grant is null && !ended)
        {
            // The wall is between the owner and their agents; whoever talks with the owner already has no use for it.
            return [.. tools.Where(tool => !WallRules.IsWallTool(tool.Name))];
        }

        return grant is null ? [] : [.. tools.Where(tool => AgentAccessPolicy.Lists(grant, tool.Name))];
    }

    /// <summary>Null when the caller is no agent or the call is within its grant; otherwise the reason the call is refused.</summary>
    public static string? Refusal(AgentGrants grants, ClaimsPrincipal? user, string tool, IDictionary<string, JsonElement>? arguments)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var (grant, ended) = grants.FromUser(user);
        if (ended)
        {
            return EndedRefusal;
        }

        return grant is null ? null : AgentAccessPolicy.Refusal(grant, tool, arguments);
    }
}
