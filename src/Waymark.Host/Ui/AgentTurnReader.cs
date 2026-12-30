using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Ui;

/// <summary>Reads one task as a turn of a chat: its transcript, where it sits among handed-on work, and its calls as Home draws them.</summary>
public static class AgentTurnReader
{
    /// <param name="calls">Where the lines of the task's calls are kept, by call id.</param>
    public static async Task<AgentChatTurn> ReadAsync(AgentAdminService admin, LineService lines, AgentTask task, Dictionary<long, LineItem> calls, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(admin);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(calls);
        var rows = AgentsView.Transcript(await admin.ListStepsAsync(task.Id, ct));
        var chain = task.ParentTaskId is not null || task.JobId is not null || rows.Any(row => row.Tool == AgentPrompt.AgentToolName)
            ? await admin.ChainAsync(task.Id, ct)
            : null;
        foreach (var (id, line) in await lines.ForCallsAsync([.. rows.Where(row => row.CallId is not null).Select(row => row.CallId!.Value)], ct))
        {
            calls[id] = line;
        }

        return new AgentChatTurn(task, AgentChatView.Parts(task, rows), chain, task.IsFinished ? AgentsView.TaskChanges(rows) : null, AgentTrailView.Care(task, rows));
    }
}
