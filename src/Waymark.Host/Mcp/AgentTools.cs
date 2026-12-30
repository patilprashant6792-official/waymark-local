using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Waymark.Core.Agents;
using Waymark.Core.Calls;
using Waymark.Host.Agents;

namespace Waymark.Host.Mcp;

/// <summary>
/// The agents tool: how Claude Code, an orchestrator, or one of Waymark's own background agents finds the agents, gives them work and asks them more.
/// A Read tool: it changes no file itself, and what the agent it calls may do is set by that agent's own tools and approvals. Which agents a
/// background agent may call is the owner's choice, per agent (May call on its page). Creating and changing agents is the owner's choice too: whether at
/// all, whether they are asked first, and which background agents may do it.
/// </summary>
[McpServerToolType]
public sealed class AgentTools(AgentDelegationService delegation, AgentRequests requests, ICallerContext caller, AgentCallerContext agentCaller)
{
    public const string ToolName = AgentPrompt.AgentToolName;

    [McpServerTool(Name = ToolName, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Gives work to the owner's background agents in Waymark, talks with them and follows their work. Each agent has its own model (often a cheaper one), instructions, tools and workspaces; some also run jobs on a schedule.\n" +
        "USE: for self-contained work an agent's description fits (keep a workspace's flows and notes current, review a change, research a question), so your own context stays on the user's task. " +
        "Not for a quick read you can do yourself with the code tools.\n" +
        "ACTIONS: list (the agents you may use: purpose, model, workspaces, state, jobs, and which hold a conversation) → run (queue a task, get its id) → status (follow it) → ask (go on in the conversation the answer came with) or cancel; " +
        "tasks lists the tasks you asked for, newest first, or the turns of one conversation. create makes new agents, update asks for a change to one.\n" +
        "TALKING: an agent that list marks 'conversation' answers with a conversationId and remembers everything it was told and read. Judge the answer: if it is thin, unproven, unclear, cut off or asks you something, ask in that conversation, naming exactly what is missing, instead of a new run that starts from nothing. " +
        "Stop when you can act on what you have. Put several open points in one ask; start a new run for an unrelated subject.\n" +
        "CREATING: when no listed agent fits work that is worth its own context, create makes 1 to 5 agents in one call, each with its first task in prompt. A temporary one (the default) is deleted with all its work once it was idle for its time, so take what you need from its answers; choose permanent only for work that will come back. " +
        "Give each the fewest tools and workspaces its job needs. The owner may have to approve: you then get a requestId to follow with status, and no agent exists yet. update changes only the fields you send and always waits for the owner. You cannot delete an agent or set budgets, limits or approvals.\n" +
        "PARAMS: each parameter's text names the actions that read it; others ignore it. The prompt of a run must stand on its own: the agent sees nothing of your conversation with the user, so name the files, the goal and what to return. The prompt of an ask may refer to what was said in that conversation. " +
        "waitSeconds is clamped to 0-45; 0 returns the task id at once, the right choice for long work: call status later. Asked several agents at once: one status with taskIds follows them all. " +
        "workspace keeps the task to one workspace, and a conversation stays in the one it began in; left out, the agent uses its own, and an agent passing work on from several workspaces must name one. " +
        "priority 'high' goes ahead of normal requests, and every request goes ahead of scheduled jobs. With agent set, tasks shows an MCP client that agent's whole queue, not only its own tasks.\n" +
        "BEHAVIOR: run and ask spend tokens on the agent's model, billed to the owner's provider account, and the agent then acts with its own tools, workspaces and approvals, which can change files: the owner sets what it may do, not you. A run spends tokens on reading from nothing, an ask only on what is new. " +
        "One queue: each agent runs one task at a time, highest priority first. A wait ends when the task ends or the time is up; the task keeps running either way. " +
        "cancel stops a queued task at once and a running one after its current step; an ended task is left as it was, and its conversation stays open. " +
        "Refused, with the reason: an agent that is switched off, agents switched off in this Waymark or served over --stdio, a 51st open task of one client (11th of one agent task); " +
        "an ask while the last turn still works, past the owner's limit of turns, or in a conversation no longer kept (days after its last use, or gone with a temporary agent); " +
        "create or update where the owner switched that off, past the number of temporary agents allowed at once, or while 10 requests already wait; " +
        "for a calling agent also an agent the owner did not list for it, itself, one above it in the chain, work handed on deeper than the owner's limit of levels, a conversation it did not open, creating agents without the owner's permission or with more than it has itself, and a wait that could never end.\n" +
        "RETURNS: plain text: run, ask and status give the task id and its state (queued with its place in line, or why it cannot start, such as a spent budget, which you tell the owner; running; or done with the agent's final answer or why it did not finish) and, for a conversation, its id and the call that goes on with it; " +
        "create and update give the agents and task ids, or the requestId that waits for the owner; list and tasks give a page of rows and the next page to ask for.")]
    public Task<string> Agents(
        [Description("'list', 'run', 'ask', 'status', 'tasks', 'cancel', 'create' or 'update'")]
        string action,
        [Description("run: the agent's name, as list shows it. tasks: only that agent's tasks. update: the agent to change")]
        string? agent = null,
        [Description("run: what the agent should do, precise and self-contained. ask: what is still open, in as few words as it takes. At most 20,000 characters")]
        string? prompt = null,
        [Description("run: the one workspace the task works in; leave out to let the agent use its own workspaces")]
        string? workspace = null,
        [Description("run, ask: 'normal' (default) or 'high', which goes ahead of normal requests")]
        string? priority = null,
        [Description("run, ask, status, create, update: seconds to wait for the task to end, or for the owner to decide, 0 to 45 (default 0: do not wait)")]
        int? waitSeconds = null,
        [Description("status, cancel: the task id run, ask or tasks returned")]
        long? taskId = null,
        [Description("ask: the conversation to go on with, the number its answers came with. status, cancel: its newest turn, instead of taskId. tasks: all its turns")]
        long? conversationId = null,
        [Description("list: words of an agent's name or description")]
        string? query = null,
        [Description("tasks: only tasks in this state: queued, running, succeeded, failed or cancelled")]
        string? status = null,
        [Description("list, tasks: page number, starting at 1 (default 1)")]
        int? page = null,
        [Description("list, tasks: items per page (default 20, at most 50)")]
        int? pageSize = null,
        [Description("status: several task ids, comma separated (at most 10), instead of taskId: waits until all have ended or the time is up")]
        string? taskIds = null,
        [Description("create: 1 to 5 agents to make. update: one entry with only the fields to change; lists replace the old ones")]
        IReadOnlyList<AgentSpec>? specs = null,
        [Description("status, cancel: the request create or update returned while it waits for the owner")]
        long? requestId = null,
        CancellationToken cancellationToken = default)
    {
        var who = new AgentToolCaller(caller.Client, agentCaller.Grant);
        return RunAsync(async () => ActionOf(action) switch
        {
            "list" => await delegation.ListAsync(who, query, page, pageSize, cancellationToken).ConfigureAwait(false),
            "run" => await delegation.RunAsync(who, agent, prompt, workspace, priority, waitSeconds, cancellationToken).ConfigureAwait(false),
            "ask" => await delegation.AskAsync(who, conversationId, taskId, prompt, priority, waitSeconds, cancellationToken).ConfigureAwait(false),
            "create" => await requests.CreateAsync(who, specs, waitSeconds, cancellationToken).ConfigureAwait(false),
            "update" => await requests.UpdateAsync(who, agent, specs, waitSeconds, cancellationToken).ConfigureAwait(false),
            "status" when requestId is { } request => await requests.StatusAsync(who, request, waitSeconds, cancellationToken).ConfigureAwait(false),
            "cancel" when requestId is { } request => await requests.WithdrawAsync(who, request, cancellationToken).ConfigureAwait(false),
            "status" when !string.IsNullOrWhiteSpace(taskIds) => await delegation.StatusOfSeveralAsync(who, taskIds, waitSeconds, cancellationToken).ConfigureAwait(false),
            "status" => await delegation.StatusAsync(who, await delegation.TaskIdOfAsync(who, taskId, conversationId, cancellationToken).ConfigureAwait(false), waitSeconds, cancellationToken).ConfigureAwait(false),
            "tasks" when conversationId is { } conversation => await delegation.ConversationAsync(who, conversation, cancellationToken).ConfigureAwait(false),
            "tasks" => await delegation.TasksAsync(who, agent, status, page, pageSize, cancellationToken).ConfigureAwait(false),
            "cancel" => await delegation.CancelAsync(who, await delegation.TaskIdOfAsync(who, taskId, conversationId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException($"Unknown action '{action}'. agents accepts: list, run, ask, status, tasks, cancel, create, update."),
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
