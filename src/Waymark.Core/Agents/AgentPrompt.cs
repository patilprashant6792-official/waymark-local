using System.Globalization;
using System.Text;

namespace Waymark.Core.Agents;

/// <summary>
/// The system prompt of a run: who the agent is, that it works alone, how to start with Waymark's guides, where it may work, then the owner's
/// instructions for it. The task itself is the first user message.
/// </summary>
public static class AgentPrompt
{
    /// <summary>The MCP tool that gives work to agents and follows it.</summary>
    public const string AgentToolName = "agents";
    public static string Compose(AgentDefinition agent, AgentTask task, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(task);
        var settings = agent.Settings;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"You are '{settings.Name}', a background agent inside Waymark on the owner's computer.");
        if (settings.Description.Length > 0)
        {
            text.Append(' ').Append(settings.Description);
        }

        text.AppendLine();
        text.AppendLine("You work unattended: nobody reads your messages while you work and nobody can answer questions. Decide, act and finish.");
        text.AppendLine();
        text.AppendLine("How to work:");
        text.AppendLine("- Pass guide: true on your first call to each tool group to receive its usage guide once.");
        text.AppendLine("- Use only the tools you were given. A refusal is final: do not look for another way to the same effect.");
        text.AppendLine("- Keep each result small: memory_recall before exploring, outlines and single members before whole files.");
        text.AppendLine("- Finish with a short summary: what you changed (names and ids of flows and notes), what you checked, and what you left for later.");
        text.AppendLine();
        text.AppendLine("This task:");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Task #{task.Id}, from {task.Source}, at {now.UtcDateTime:yyyy-MM-dd HH:mm} UTC.");
        if (task.Workspace is { Length: > 0 } workspace)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- Work in the workspace '{workspace}' only.");
        }
        else if (settings.Workspaces.Count > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- You may work in these workspaces: {string.Join(", ", settings.Workspaces)}.");
        }
        else
        {
            text.AppendLine("- You may work in any workspace.");
        }

        if (task.RequestedBy is { Length: > 0 } requestedBy)
        {
            var from = task.ParentTaskId is { } parent ? $" from its task #{parent}" : string.Empty;
            text.AppendLine(CultureInfo.InvariantCulture, $"- Asked by {requestedBy}{from}. Your final message is returned to it as the answer: make it complete and self-contained (what you found, what you changed, with names and ids), and say plainly what you could not do.");
        }

        if (settings.Tools.Contains(AgentToolName, StringComparer.Ordinal))
        {
            text.AppendLine("- You may give work to other agents with the agents tool: action list shows the ones you may call. With waitSeconds you wait for the answer (at most 45 seconds a call; action status waits again); with 0 you go on and check later. Give each one a precise, self-contained task.");
        }

        text.AppendLine();
        text.AppendLine("The owner's instructions for you:");
        text.Append(settings.Instructions);
        return text.ToString();
    }
}
