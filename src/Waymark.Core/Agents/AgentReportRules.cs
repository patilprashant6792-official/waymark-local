using System.Security.Cryptography;
using System.Text;
using Waymark.Core.Tools;

namespace Waymark.Core.Agents;

/// <summary>
/// What agents and the trail agree on: the heading for what only the owner can settle, the line of a run that found nothing, and how much of either
/// is kept. <see cref="AgentPrompt"/> tells it to every agent. Pure.
/// </summary>
public static class AgentReportRules
{
    /// <summary>The heading of an answer's last part, one bullet for each point.</summary>
    public const string OwnerHeading = "For the owner";

    /// <summary>The first line of a run that started by itself and found nothing worth reading.</summary>
    public const string QuietLine = "Nothing new.";

    /// <summary>More points than this in one answer is a report, not a list of questions.</summary>
    public const int MaxPointsPerRun = 10;

    public const int MaxPointChars = 1_000;

    private const int CareFrom = 2;
    private const string SaveTool = "memory_save";

    /// <summary>
    /// Tells whether two texts are the same point: the case of letters, the spaces and what ends the sentence make no difference. Nothing else is
    /// guessed, because a wrong guess would hide a point.
    /// </summary>
    public static string KeyOf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', '!', '?', ':', ';', ',', ' ').ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(words)));
    }

    /// <summary>
    /// Whether a run may fold away as a quiet check. What the agent says is not enough: it must have started by itself, with every call answered,
    /// nothing left for the owner, and nothing changed. A run that was started again is shown, as nobody watched its first try. Looking at the
    /// wall touches nothing; what was put on it is checked where the ending is written.
    /// </summary>
    /// <param name="saysSo">Its answer begins with <see cref="QuietLine"/>.</param>
    /// <param name="tools">Every tool it called.</param>
    public static bool IsQuiet(AgentTask task, bool saysSo, int points, int failedCalls, IEnumerable<string> tools)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(tools);
        return saysSo
            && task.Source is AgentTaskSources.Schedule or AgentTaskSources.Event
            && task.Attempts <= 1
            && points == 0
            && failedCalls == 0
            && ChangedNothing(tools);
    }

    /// <summary>
    /// Whether a run only looked, whatever it says of itself. Saving to memory is a change; a tool that may have changed something counts as one that did.
    /// Its own word on the wall is no work.
    /// </summary>
    public static bool ChangedNothing(IEnumerable<string> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.All(tool => tool == WallRules.ToolName || (tool != SaveTool && ToolGroups.Of(tool) is ToolGroup.Guide or ToolGroup.Code or ToolGroup.Memory or ToolGroup.Packages));
    }

    /// <summary>Whether so many of a run's calls failed that its answer may rest on very little.</summary>
    public static bool NeedsCare(int failed, int calls) => failed >= CareFrom && failed * 2 >= calls;
}
