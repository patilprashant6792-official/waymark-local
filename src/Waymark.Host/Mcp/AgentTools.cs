using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Calls;
using Waymark.Host.Agents;

namespace Waymark.Host.Mcp;

/// <summary>
/// The agents tool: how Claude Code, an orchestrator, or one of Waymark's own background agents finds the agents and gives them work. A Read tool:
/// it changes no file itself, and what the agent it calls may do is set by that agent's own tools and approvals. Which agents a background agent may
/// call is the owner's choice, per agent (May call on its page).
/// </summary>
[McpServerToolType]
public sealed class AgentTools(AgentDelegationService delegation, ICallerContext caller, AgentCallerContext agentCaller)
{
    public const string ToolName = Waymark.Core.Agents.AgentPrompt.AgentToolName;

    [McpServerTool(Name = ToolName, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Gives work to the owner's background agents in Waymark and follows it. Each agent has its own model (often a cheaper one), instructions, tools and workspaces; some also run jobs on a schedule. " +
        "Work goes into one queue: an agent runs one task at a time, the highest priority first, and work asked for here goes ahead of scheduled jobs.\n" +
        "USE: for self-contained work an agent's description fits (keep a workspace's flows and notes current, review a change, research a question), so your own context stays on the user's task. " +
        "Not for a quick read you can do yourself with the code tools.\n" +
        "ACTIONS:\n" +
        "  list: the agents you may use, with their purpose, model, workspaces, state and jobs; query filters by name or description; page/pageSize page through them\n" +
        "  run: queue a task: agent, prompt (precise and self-contained: the agent sees nothing of this conversation), workspace (optional), priority ('normal' or 'high'), " +
        "waitSeconds (0, the default: go on at once; up to 45: wait for the answer)\n" +
        "  status: where one task stands (queued with its place in line, running, or done with the agent's final answer); waitSeconds waits for it to end\n" +
        "  tasks: the tasks you asked for, newest first; agent narrows to one agent (an MCP client then sees that agent's whole queue), status to one state\n" +
        "  cancel: stop a task you asked for, queued or running\n" +
        "BEHAVIOR: a wait ends when the task ends or the time is up, whichever comes first; the task keeps running either way, so call status again to wait longer. " +
        "A background agent may call only the agents the owner listed for it, never itself or an agent already above it in the chain, at most three levels deep, " +
        "and it sees only the tasks it asked for; a wait that could never end (the other agent is busy with work that waits for you) is refused with a note.\n" +
        "RETURNS: plain text with task ids, and for a finished task the agent's answer or why it did not finish.")]
    public Task<string> Agents(
        [Description("'list', 'run', 'status', 'tasks' or 'cancel'")]
        string action,
        [Description("run: the agent's name, as list shows it. tasks: only that agent's tasks")]
        string? agent = null,
        [Description("run: what the agent should do, precise and self-contained (at most 20,000 characters)")]
        string? prompt = null,
        [Description("run: the one workspace the task works in; leave out to let the agent use its own workspaces")]
        string? workspace = null,
        [Description("run: 'normal' (default) or 'high', which goes ahead of normal requests")]
        string? priority = null,
        [Description("run, status: seconds to wait for the task to end, 0 to 45 (default 0: do not wait)")]
        int? waitSeconds = null,
        [Description("status, cancel: the task id run or tasks returned")]
        long? taskId = null,
        [Description("list: words of an agent's name or description")]
        string? query = null,
        [Description("tasks: only tasks in this state: queued, running, succeeded, failed or cancelled")]
        string? status = null,
        [Description("list, tasks: page number, starting at 1 (default 1)")]
        int? page = null,
        [Description("list, tasks: items per page (default 20, at most 50)")]
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        var who = new AgentToolCaller(caller.Client, agentCaller.Grant);
        return RunAsync(() => ActionOf(action) switch
        {
            "list" => delegation.ListAsync(who, query, page, pageSize, cancellationToken),
            "run" => delegation.RunAsync(who, agent, prompt, workspace, priority, waitSeconds, cancellationToken),
            "status" => delegation.StatusAsync(who, taskId, waitSeconds, cancellationToken),
            "tasks" => delegation.TasksAsync(who, agent, status, page, pageSize, cancellationToken),
            "cancel" => delegation.CancelAsync(who, taskId, cancellationToken),
            _ => throw new ArgumentException($"Unknown action '{action}'. agents accepts: list, run, status, tasks, cancel."),
        });
    }

    private static string ActionOf(string? action) => (action ?? string.Empty).Trim().ToLowerInvariant();

    private static async Task<string> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (AgentRefusedException ex)
        {
            // A rule said no (who may call whom, how deep, how much): the audit row says Refused.
            CallFacts.MarkRefused(ex.Message);
            throw new McpException(ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            // The reason is written for the model; the pipeline records the call as failed with it.
            throw new McpException(ex.Message);
        }
    }
}
