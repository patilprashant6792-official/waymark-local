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
        "Gives work to the owner's background agents in Waymark and follows it. Each agent has its own model (often a cheaper one), instructions, tools and workspaces; some also run jobs on a schedule.\n" +
        "USE: for self-contained work an agent's description fits (keep a workspace's flows and notes current, review a change, research a question), so your own context stays on the user's task. " +
        "Not for a quick read you can do yourself with the code tools.\n" +
        "ACTIONS: list (the agents you may use: purpose, model, workspaces, state, jobs) → run (queue a task, get its id) → status (follow it) or cancel; tasks lists the tasks you asked for, newest first.\n" +
        "PARAMS: each parameter's text names the actions that read it; others ignore it. prompt must stand on its own: the agent sees nothing of this conversation, so name the files, the goal and what to return. " +
        "waitSeconds is clamped to 0-45; 0 returns the task id at once, the right choice for long work: call status later. " +
        "workspace keeps the task to one workspace; left out, the agent uses its own, and an agent passing work on from several workspaces must name one. " +
        "priority 'high' goes ahead of normal requests, and every request goes ahead of scheduled jobs. With agent set, tasks shows an MCP client that agent's whole queue, not only its own tasks.\n" +
        "BEHAVIOR: run spends tokens on the agent's model, billed to the owner's provider account, and the agent then acts with its own tools, workspaces and approvals, which can change files: the owner sets what it may do, not you. " +
        "One queue: each agent runs one task at a time, highest priority first. A wait ends when the task ends or the time is up; the task keeps running either way. " +
        "cancel stops a queued task at once and a running one after its current step; an ended task is left as it was. " +
        "Refused, with the reason: an agent that is switched off, agents switched off in this Waymark or served over --stdio, a 51st open task of one client (11th of one agent task); " +
        "for a calling agent also an agent the owner did not list for it, itself, one above it in the chain, a fourth level, and a wait that could never end.\n" +
        "RETURNS: plain text: run and status give the task id and its state (queued with its place in line, or why it cannot start, such as a spent budget, which you tell the owner; running; or done with the agent's final answer or why it did not finish); list and tasks give a page of rows and the next page to ask for.")]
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
