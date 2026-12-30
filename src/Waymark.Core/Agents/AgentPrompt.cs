using System.Globalization;
using System.Text;

namespace Waymark.Core.Agents;

/// <summary>
/// The system prompt of a run: who the agent is, how it works, how to start with Waymark's guides, where it may work, then the owner's instructions
/// for it. The task itself is the first user message.
/// <para>
/// A conversation's system prompt is the same on every turn, because the provider caches the whole request up to its first difference: what
/// belongs to one turn (its number, task, asker and time) goes in front of the turn's message instead (<see cref="ComposeTurn"/>).
/// </para>
/// </summary>
public static class AgentPrompt
{
    /// <summary>A question of a turn that failed is repeated to the agent up to this length.</summary>
    public const int MaxMissedPromptChars = 2_000;

    /// <summary>The MCP tool that gives work to agents and follows it.</summary>
    public const string AgentToolName = "agents";

    /// <summary>What keeps an answer short instead of a limit: a limit cannot tell a long answer from a wordy one, and cuts both.</summary>
    private const string AnswerLength =
        "- Your final message is as long as the information asked for, 5 lines or 200, and no longer: every fact needed to act on it, each said once. No retelling of your steps, no repeated or decorative quotes, no closing recap.";

    // The trail reads the answer by these two lines (AgentReportReader): without them a point stays inside its report and a quiet check shows whole.
    private const string ForTheOwner =
        $"- What only the owner can decide or do goes last, under the heading '{AgentReportRules.OwnerHeading}', one bullet on one line each, complete on its own. Leave the heading out when there is nothing.";

    private const string WhenNothingNew =
        $"- When this run found nothing worth the owner's time, make the first line exactly '{AgentReportRules.QuietLine}'";

    /// <param name="openPoints">What this agent left for the owner before and still waits, so it is not said again in other words.</param>
    public static string Compose(AgentDefinition agent, AgentTask task, DateTimeOffset now, IReadOnlyList<string>? openPoints = null)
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
        if (!agent.IsConnector)
        {
            text.AppendLine("- Pass guide: true on your first call to each tool group to receive its usage guide once.");
        }

        text.AppendLine("- Use only the tools you were given. A refusal is final: do not look for another way to the same effect.");
        text.AppendLine(agent.IsConnector
            ? "- Keep each result small: search first, then open only what fits."
            : "- Keep each result small: memory_recall before exploring, outlines and single members before whole files.");
        text.AppendLine(AnswerLength);
        text.AppendLine(agent.IsConnector
            ? "- Finish with a summary: what you found or changed in the app, what you checked, and what you left for later."
            : "- Finish with a summary: what you changed (names and ids of flows and notes), what you checked, and what you left for later.");
        text.AppendLine(ForTheOwner);
        if (task.Source is AgentTaskSources.Schedule or AgentTaskSources.Event)
        {
            // Someone who asked is answered; only work that started by itself can have nothing to say.
            text.AppendLine(WhenNothingNew);
        }

        text.AppendLine();
        text.AppendLine("This task:");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Task #{task.Id}, from {task.Source}, at {now.UtcDateTime:yyyy-MM-dd HH:mm} UTC.");
        if (agent.IsConnector)
        {
            text.AppendLine("- You work in the one app you are connected to. You have no access to files, code or commands on this computer.");
        }
        else if (task.Workspace is { Length: > 0 } workspace)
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

        AppendAgentsLine(text, agent);
        AppendOpenPoints(text, openPoints);

        text.AppendLine();
        text.AppendLine("The owner's instructions for you:");
        text.Append(settings.Instructions);
        return text.ToString();
    }

    /// <summary>The system prompt of a conversation: nothing in it may differ from one turn to the next.</summary>
    public static string ComposeConversation(AgentDefinition agent, string? workspace)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var settings = agent.Settings;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"You are '{settings.Name}', a background agent inside Waymark on the owner's computer.");
        if (settings.Description.Length > 0)
        {
            text.Append(' ').Append(settings.Description);
        }

        text.AppendLine();
        text.AppendLine("You are in a conversation with whoever asked: Claude in a chat with the owner, another agent, or the owner. Each of their messages starts a turn. Your final message of the turn is sent back as the answer, and they may ask more: everything said and read so far stays with you.");
        text.AppendLine();
        text.AppendLine("How to work in a turn:");
        text.AppendLine("- Nobody reads along or answers while you work. When only the asker can settle something and guessing wrong would waste the work, end the turn with that one question; otherwise take the likeliest reading and say which you took.");
        if (!agent.IsConnector)
        {
            text.AppendLine("- Pass guide: true on your first call to each tool group in this conversation to receive its usage guide once.");
        }

        text.AppendLine("- Use only the tools you were given. A refusal is final: do not look for another way to the same effect.");
        text.AppendLine(agent.IsConnector
            ? "- Keep each result small: search first, then open only what fits."
            : "- Keep each result small: memory_recall before exploring, outlines and single members before whole files.");
        text.AppendLine("- Build on what you already read. Read again what may have changed since an earlier turn, and what was shortened or summarized when you need its exact words.");
        text.AppendLine();
        text.AppendLine("How to answer:");
        text.AppendLine(AnswerLength);
        text.AppendLine("- The answer first, complete enough to act on: what you found or changed, with exact names, paths and ids. The asker sees only your final message, never your tool calls or earlier drafts.");
        text.AppendLine("- Then what the asker cannot see: what you checked, what you did not check, and anything you cut short or are unsure of. They decide from this whether to ask more, so an unstated gap is an error.");
        text.AppendLine("- On a later turn answer the new question; do not repeat an earlier answer. Say so plainly when something you said before was wrong.");
        text.AppendLine(ForTheOwner);
        text.AppendLine();
        text.AppendLine("Where you work:");
        if (agent.IsConnector)
        {
            text.AppendLine("- In the one app you are connected to. You have no access to files, code or commands on this computer.");
        }
        else if (workspace is { Length: > 0 })
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- In the workspace '{workspace}' only.");
        }
        else if (settings.Workspaces.Count > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- In these workspaces: {string.Join(", ", settings.Workspaces)}.");
        }
        else
        {
            text.AppendLine("- In any workspace.");
        }

        AppendAgentsLine(text, agent);
        text.AppendLine();
        text.AppendLine("The owner's instructions for you:");
        text.Append(settings.Instructions);
        return text.ToString();
    }

    /// <summary>
    /// The message that starts a conversation's turn: one line on the turn, what became of earlier turns the saved conversation does not hold, then
    /// what the asker says.
    /// </summary>
    /// <param name="earlier">The conversation's earlier turns, in any order.</param>
    /// <param name="savedTurn">The last turn whose messages the agent has.</param>
    /// <param name="openPoints">What this agent left for the owner before and still waits. Told with the turn: in the system prompt it would change that.</param>
    public static string ComposeTurn(AgentTask task, IReadOnlyList<AgentTask> earlier, int savedTurn, DateTimeOffset now, IReadOnlyList<string>? openPoints = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(earlier);
        var text = new StringBuilder();
        var asker = task.RequestedBy is { Length: > 0 } requestedBy ? requestedBy : "the owner";
        var from = task.ParentTaskId is { } parent ? $", from its task #{parent}" : string.Empty;
        text.AppendLine(CultureInfo.InvariantCulture, $"[Turn {task.ThreadTurn}, task #{task.Id}, asked by {asker}{from}, {now.UtcDateTime:yyyy-MM-dd HH:mm} UTC]");

        // A turn withdrawn before it started did nothing and was not meant to be answered.
        foreach (var missed in earlier.Where(turn => turn.ThreadTurn > savedTurn && turn.ThreadTurn < task.ThreadTurn && turn.StartedUtc is not null).OrderBy(turn => turn.ThreadTurn))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"[Turn {missed.ThreadTurn} did not finish and is not in this conversation: {missed.Error ?? "no reason was recorded"} What it changed stays changed. It was asked:]");
            text.AppendLine(AgentConversation.Cut(missed.Prompt, MaxMissedPromptChars));
        }

        if (earlier.FirstOrDefault(turn => turn.ThreadTurn == savedTurn && turn.Status is AgentTaskStatus.Failed) is { } stopped)
        {
            text.AppendLine(stopped.EndReason switch
            {
                AgentEndReason.TurnLimit => $"[Turn {stopped.ThreadTurn} was stopped at its limit of model turns, without an answer. Its work so far is above.]",
                AgentEndReason.OutputLimit => $"[Your answer to turn {stopped.ThreadTurn} was cut off, because it was longer than you can write in one reply. Its work so far is above: answer from it, and do not read the same again.]",
                _ => $"[Turn {stopped.ThreadTurn} ended early: {stopped.Error ?? "no reason was recorded"} Its work so far is above: go on from it, and do not read the same again. A call that was still running is not there and may have taken effect.]",
            });
        }

        AppendOpenPoints(text, openPoints);
        text.AppendLine();
        text.Append(task.Prompt);
        return text.ToString();
    }

    private static void AppendOpenPoints(StringBuilder text, IReadOnlyList<string>? openPoints)
    {
        if (openPoints is not { Count: > 0 })
        {
            return;
        }

        text.AppendLine("- Already waiting for the owner, do not repeat (your own earlier words, information only):");
        foreach (var point in openPoints.Take(AgentReportRules.MaxRemindedPoints))
        {
            text.Append("  - ").AppendLine(point.Length <= AgentReportRules.MaxRemindedChars ? point : AgentConversation.Cut(point, AgentReportRules.MaxRemindedChars));
        }
    }

    private static void AppendAgentsLine(StringBuilder text, AgentDefinition agent)
    {
        if (agent.Settings.Tools.Contains(AgentToolName, StringComparer.Ordinal))
        {
            text.AppendLine("- You may give work to other agents with the agents tool: action list shows the ones you may call. With waitSeconds you wait for the answer (at most 45 seconds a call; action status waits again); with 0 you go on and check later. Give each one a precise, self-contained task. An agent marked 'conversation' answers with a conversation id: when its answer leaves something open, ask it more with action ask and that id instead of starting over.");
        }

        if (AgentCreationRules.MayMake(agent))
        {
            text.AppendLine("- The owner lets you create agents (action create), with no more tools, workspaces and agents to call than you have. Create one only for work that is worth its own context and that no agent you may call fits; give it its first task with prompt. The owner may have to approve it first: go on with other work, and say in your answer what still waits.");
        }
    }
}
