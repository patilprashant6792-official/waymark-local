using System.Text.Json;

namespace Waymark.Core.Agents;

/// <summary>What one tool call returned, as text for the model.</summary>
public sealed record AgentToolOutput(string Text, bool IsError);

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

/// <param name="Arguments">The call's arguments as compact JSON, cut for display.</param>
public sealed record AgentApprovalRequest(long TaskId, long AgentId, string AgentName, string Tool, string Arguments, string? Workspace);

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
}

/// <summary>Everything one run needs, resolved before it starts.</summary>
/// <param name="ConfirmTools">Tools that change files or run commands; with <see cref="AgentApprovalMode.Ask"/> each call to one waits for the owner.</param>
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
    int MaxOutputTokens);

/// <param name="ProviderFailure">Set when the run ended because the provider refused or failed, so the worker can stop picking up work for it a while.</param>
/// <param name="EndReason">Why the run ended, recorded with the task.</param>
public sealed record AgentRunResult(
    AgentTaskStatus Status,
    string? Summary,
    string? Error,
    AgentUsage Usage,
    int Turns,
    int ToolCalls,
    ModelFailure? ProviderFailure = null,
    TimeSpan? RetryAfter = null,
    AgentEndReason? EndReason = null);

/// <summary>Sizes that keep a long run inside the model's context and the transcript readable.</summary>
/// <param name="MaxToolResultChars">A longer tool result is cut before the model sees it.</param>
/// <param name="StepTextChars">A transcript line is cut to this for storage.</param>
/// <param name="ContextBudgetChars">Above this size of conversation, older tool results are shortened.</param>
/// <param name="KeepRecentToolResults">The newest tool-result messages are never shortened.</param>
public sealed record AgentRunnerOptions(
    int MaxToolResultChars = 20_000,
    int StepTextChars = 4_000,
    int ContextBudgetChars = 400_000,
    int KeepRecentToolResults = 6);
