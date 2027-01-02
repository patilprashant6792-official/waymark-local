using System.Text.Json;

namespace Waymark.Core.Agents;

/// <summary>What one tool call returned, as text for the model.</summary>
/// <param name="CallId">The call's row in the audit trail; null when it never got that far.</param>
/// <param name="FullChars">How long the text was before Waymark cut it; null when it is whole.</param>
public sealed record AgentToolOutput(string Text, bool IsError, long? CallId = null, long? FullChars = null);

/// <summary>
/// The tools of one running task. The host's implementation is an MCP client on Waymark's own endpoint, signed in with the task's credential, so
/// every call passes the same pipeline (switches, pause, secret hiding, audit) as any other client's.
/// </summary>
public interface IAgentToolHost : IAsyncDisposable
{
    Task<IReadOnlyList<ModelToolSpec>> ListToolsAsync(CancellationToken ct);

    /// <summary>A tool that fails returns IsError with the reason; only cancellation throws.</summary>
    Task<AgentToolOutput> CallAsync(string name, JsonElement arguments, CancellationToken ct);
}

public enum AgentApprovalDecision
{
    Approved,
    Denied,
    TimedOut
}

/// <summary>A tool of a connected app in the owner's words: what it does ("Comment on a ticket") and in which app.</summary>
public sealed record AgentToolLabel(string Action, string App);

/// <param name="Arguments">The call's arguments as JSON, whole: the owner decides on exactly what will be sent.</param>
/// <param name="Label">Set for a tool of a connected app.</param>
public sealed record AgentApprovalRequest(long TaskId, long AgentId, string AgentName, string Tool, string Arguments, string? Workspace, AgentToolLabel? Label = null);

/// <summary>Holds a call until the owner decides. Waits at most the gate's own limit, then answers TimedOut.</summary>
public interface IAgentApprovalGate
{
    Task<AgentApprovalDecision> RequestAsync(AgentApprovalRequest request, CancellationToken ct);
}

/// <summary>Receives the transcript and the running totals while a task runs, so the Agents page can follow it live.</summary>
public interface IAgentRunObserver
{
    Task StepAsync(AgentStep step, CancellationToken ct);

    Task ProgressAsync(AgentUsage usage, int turns, int toolCalls, CancellationToken ct);

    /// <summary>
    /// A reply came back and is paid for: what each request behind it used. It comes before the <see cref="ProgressAsync"/> of the same reply, so a page
    /// that is told of the progress finds the cost of it.
    /// </summary>
    Task SpentAsync(IReadOnlyList<AgentUsage> requests, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The conversation after a finished step, every tool call with its result: what the next turn starts from when this one stops later without
    /// an ending of its own (out of time, the provider failed). Only a turn of a conversation reports it.
    /// </summary>
    void Checkpoint(AgentHistory history);
}

/// <summary>Everything one run needs, resolved before it starts.</summary>
/// <param name="ConfirmTools">Tools that change files or run commands; with <see cref="AgentApprovalMode.Ask"/> each call to one waits for the owner.</param>
/// <param name="Conversation">Set for a turn of a conversation: what was said before, and when to summarize it. Null for a task that stands alone.</param>
/// <param name="DescribeCall">What a call asks for, in a few words for its transcript line, from the tool and its arguments.</param>
/// <param name="AppTools">The tools of a connected app among the agent's tools. What they return is the owner's private content, so the transcript says only how much came back.</param>
/// <param name="WorksWithoutTools">The agent answers from the task alone (<see cref="BuiltInAgents.WorksWithoutTools"/>): having no tools is how it is meant to run, not a fault.</param>
public sealed record AgentRunPlan(
    long TaskId,
    long AgentId,
    string AgentName,
    string Model,
    string ApiKey,
    string System,
    string Prompt,
    string? Workspace,
    AgentApprovalMode ApprovalMode,
    IReadOnlySet<string> ConfirmTools,
    int MaxTurns,
    AgentConversationPlan? Conversation = null,
    Func<string, JsonElement, string?>? DescribeCall = null,
    IReadOnlyDictionary<string, AgentToolLabel>? AppTools = null,
    bool WorksWithoutTools = false);

/// <param name="History">The conversation so far; null on its first turn.</param>
/// <param name="CompactionTriggerTokens">Above this many input tokens a provider that can summarizes the older part.</param>
public sealed record AgentConversationPlan(AgentHistory? History, int CompactionTriggerTokens);

/// <param name="ProviderFailure">Set when the run ended because the provider refused or failed, so the worker can stop picking up work for it a while.</param>
/// <param name="EndReason">Why the run ended, recorded with the task.</param>
/// <param name="History">The conversation to save: set when a conversation's turn was done, at its turn limit, or its answer was cut off; else null, and what it did until then is the observer's last checkpoint.</param>
public sealed record AgentRunResult(
    AgentTaskStatus Status,
    string? Summary,
    string? Error,
    AgentUsage Usage,
    int Turns,
    int ToolCalls,
    ModelFailure? ProviderFailure = null,
    TimeSpan? RetryAfter = null,
    AgentEndReason? EndReason = null,
    AgentHistory? History = null);

/// <summary>Sizes that keep a long run inside the model's context and the transcript readable.</summary>
/// <param name="MaxToolResultChars">A longer tool result is cut before the model sees it.</param>
/// <param name="StepTextChars">A transcript line is cut to this for storage.</param>
/// <param name="ContextBudgetChars">Above this size of conversation, older tool results are shortened.</param>
/// <param name="KeepRecentToolResults">The newest tool-result messages are never shortened.</param>
/// <param name="MaxAgentAnswerChars">The same limit for the agents tool: another agent's whole answer, with the lines around it.</param>
public sealed record AgentRunnerOptions(
    int MaxToolResultChars = 20_000,
    int StepTextChars = 4_000,
    int ContextBudgetChars = 400_000,
    int KeepRecentToolResults = 6,
    int MaxAgentAnswerChars = AgentRules.MaxAnswerChars + 2_000);
