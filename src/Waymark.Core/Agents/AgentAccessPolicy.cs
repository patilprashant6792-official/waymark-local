using System.Text.Json;

namespace Waymark.Core.Agents;

/// <summary>
/// What one running task may do, carried by its short-lived credential: the tools it may list and call, and the workspaces it may name
/// (null: every workspace). Built when the task starts and dropped when it ends.
/// </summary>
public sealed record AgentGrant(
    string Id,
    long AgentId,
    string AgentName,
    long TaskId,
    IReadOnlySet<string> Tools,
    IReadOnlySet<string>? Workspaces,
    DateTimeOffset ExpiresUtc)
{
    public string ClientId => AgentRules.ClientIdOf(AgentName);
}

/// <summary>
/// The server-side check of an agent's tool call. It is applied by the tool pipeline to every list and call made with an agent credential, so
/// an agent cannot reach a tool or a workspace the owner did not give it, whatever its prompt says. Pure, so it is tested on its own.
/// </summary>
public static class AgentAccessPolicy
{
    public const string WorkspaceArgument = "workspace";

    // JSON-in-a-string arguments (filesJson, patchesJson, optionsJson) can name a source workspace too; they are read at most this deep and this big.
    private const int MaxDepth = 16;
    private const int MaxEmbeddedJsonChars = 2_000_000;

    /// <summary>Tools that, given no workspace, act on the computer itself (a system script, a system terminal).</summary>
    public static IReadOnlySet<string> SystemLevelTools { get; } = new HashSet<string>(StringComparer.Ordinal) { "cmd_shell", "cmd_terminal" };

    /// <summary>Whether tools/list shows the tool to this agent. A withheld tool is never shown, even when the grant names it.</summary>
    public static bool Lists(AgentGrant grant, string tool)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return tool is not null && grant.Tools.Contains(tool) && !AgentToolProfiles.IsWithheld(tool);
    }

    /// <summary>Null when the call may run; otherwise the reason it is refused, worded for the model.</summary>
    public static string? Refusal(AgentGrant grant, string tool, IDictionary<string, JsonElement>? arguments)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (!string.IsNullOrEmpty(tool) && AgentToolProfiles.IsWithheld(tool))
        {
            return $"Background agents do not use '{tool}': the owner's instructions for '{grant.AgentName}' say how to work. Continue with the tools you have.";
        }

        if (string.IsNullOrEmpty(tool) || !grant.Tools.Contains(tool))
        {
            return $"The agent '{grant.AgentName}' may not use '{tool}'. Its tools are chosen by the owner in Waymark's Base camp; continue with the tools you have.";
        }

        if (grant.Workspaces is null)
        {
            return null;
        }

        IReadOnlyList<string> named = arguments is null ? [] : WorkspacesNamed(arguments);

        // Without a workspace these run on the computer itself, outside every workspace: not for an agent the owner limited to some.
        if (named.Count == 0 && SystemLevelTools.Contains(tool))
        {
            return $"The agent '{grant.AgentName}' may run '{tool}' only inside one of its workspaces: {string.Join(", ", grant.Workspaces.Order(StringComparer.OrdinalIgnoreCase))}. Pass workspace.";
        }

        foreach (var workspace in named)
        {
            if (workspace == "*")
            {
                return $"The agent '{grant.AgentName}' may not search every workspace at once. Name one of: {string.Join(", ", grant.Workspaces.Order(StringComparer.OrdinalIgnoreCase))}.";
            }

            if (!grant.Workspaces.Contains(workspace))
            {
                return $"The agent '{grant.AgentName}' may not work in '{workspace}'. It may use: {string.Join(", ", grant.Workspaces.Order(StringComparer.OrdinalIgnoreCase))}.";
            }
        }

        return null;
    }

    /// <summary>
    /// Every workspace a call names, trimmed and without empty ones: the top-level workspace argument and any "workspace" property inside an
    /// argument, also inside a string that holds JSON (a copy source in filesJson, say). An empty workspace means none (the overview) and is skipped.
    /// </summary>
    public static IReadOnlyList<string> WorkspacesNamed(IDictionary<string, JsonElement> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var found = new List<string>();
        foreach (var (key, value) in arguments)
        {
            if (string.Equals(key, WorkspaceArgument, StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.String)
            {
                Add(found, value.GetString());
            }
            else
            {
                Walk(value, found, 0);
            }
        }

        return found;
    }

    private static void Walk(JsonElement element, List<string> found, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, WorkspaceArgument, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    {
                        Add(found, property.Value.GetString());
                    }
                    else
                    {
                        Walk(property.Value, found, depth + 1);
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, found, depth + 1);
                }

                break;
            case JsonValueKind.String:
                var text = element.GetString();
                if (text is { Length: > 1 and <= MaxEmbeddedJsonChars } && (text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[')))
                {
                    try
                    {
                        using var document = JsonDocument.Parse(text);
                        Walk(document.RootElement, found, depth + 1);
                    }
                    catch (JsonException)
                    {
                        // Plain text that happens to start with a bracket.
                    }
                }

                break;
        }
    }

    private static void Add(List<string> found, string? name)
    {
        var trimmed = name?.Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            found.Add(trimmed);
        }
    }
}
