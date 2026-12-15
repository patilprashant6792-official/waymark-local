namespace Waymark.Core.Agents;

/// <summary>How an agent's file-changing (Confirm) tool calls run: at once, or after the owner approves each one on the Agents page.</summary>
public enum AgentApprovalMode
{
    Auto,
    Ask
}

/// <summary>Bounds of one task. A daily token budget of 0 means no budget.</summary>
public sealed record AgentLimits(int MaxTurns, int MaxOutputTokens, int TaskTimeoutSeconds, long DailyTokenBudget);

/// <summary>
/// What the owner configures for one agent. Tools are tool names (the allowlist the server enforces); Workspaces are workspace names, empty meaning
/// every workspace. Provider is the id of an <see cref="IAgentModelProvider"/> ("anthropic"). Delegates are the ids of the agents this one may give
/// work to with the agents tool; empty means none. Scheduled work is kept apart, as the agent's jobs (<see cref="AgentJob"/>).
/// </summary>
public sealed record AgentSettings(
    string Name,
    string Description,
    string Provider,
    string Model,
    string Instructions,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Workspaces,
    AgentApprovalMode ApprovalMode,
    AgentLimits Limits,
    IReadOnlyList<long> Delegates,
    bool Enabled);

/// <summary>
/// A built-in agent's link to the manifest it came from: the manifest id (also its name), the manifest version last applied, and whether Waymark
/// stopped shipping it (then it is switched off and kept for its history).
/// </summary>
public sealed record BuiltInAgentInfo(string Id, int Version, bool Retired);

/// <summary>A saved agent. <paramref name="BuiltIn"/> is set for an agent Waymark ships and maintains (see <see cref="BuiltInAgents"/>).</summary>
public sealed record AgentDefinition(
    long Id,
    AgentSettings Settings,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    string ChangedBy,
    BuiltInAgentInfo? BuiltIn = null)
{
    public string Name => Settings.Name;

    /// <summary>Who the agent is in the audit trail, on the Home line and as the author of the notes it writes.</summary>
    public string ClientId => AgentRules.ClientIdOf(Settings.Name);

    public bool IsBuiltIn => BuiltIn is not null;
}

public enum AgentTaskStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>Where a task came from. The queue accepts any of them the same way.</summary>
public static class AgentTaskSources
{
    /// <summary>The owner, with Run on the Agents page.</summary>
    public const string Manual = "manual";

    /// <summary>One of the agent's jobs.</summary>
    public const string Schedule = "schedule";

    /// <summary>An MCP client (Claude Code, an orchestrator) through the agents tool.</summary>
    public const string Api = "api";

    public const string Event = "event";

    /// <summary>Another agent, from inside its own task, through the agents tool.</summary>
    public const string Agent = "agent";

    public static IReadOnlyList<string> All { get; } = [Manual, Schedule, Api, Event, Agent];
}

/// <summary>
/// How the queue orders work: higher first, then oldest first. Work someone asks for now goes ahead of routine jobs; the owner's own Run goes
/// first of all. An agent still runs one task at a time, so a high-priority task starts when that agent's current task ends.
/// </summary>
public static class AgentPriorities
{
    public const int Job = 0;
    public const int Normal = 50;
    public const int High = 80;
    public const int Owner = 90;
    public const int Max = 100;
}

/// <summary>
/// A request for work. DedupeKey: while a task of the same agent with the same key is queued or running, a new one is skipped (a job that
/// fires while its last run still works). Higher Priority runs first. ParentTaskId, RequestedBy, Depth and JobId record who asked (see <see cref="AgentTask"/>).
/// </summary>
public sealed record NewAgentTask(
    long AgentId,
    string Prompt,
    string? Workspace,
    string Source,
    string? DedupeKey = null,
    int Priority = 0,
    long? ParentTaskId = null,
    string? RequestedBy = null,
    int Depth = 0,
    long? JobId = null);

public sealed record AgentUsage(long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens)
{
    public static AgentUsage Zero { get; } = new(0, 0, 0, 0);

    /// <summary>Every token the provider counted: fresh input, cached input (read and written) and output.</summary>
    public long Total => InputTokens + OutputTokens + CacheReadTokens + CacheWriteTokens;

    public AgentUsage Add(AgentUsage other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new AgentUsage(
            InputTokens + other.InputTokens,
            OutputTokens + other.OutputTokens,
            CacheReadTokens + other.CacheReadTokens,
            CacheWriteTokens + other.CacheWriteTokens);
    }
}

/// <param name="ParentTaskId">The running task that asked for this one with the agents tool; null for work from the owner, a job or an MCP client.</param>
/// <param name="RequestedBy">The client that asked: an agent's client id (agent:name), an MCP client's id, or null for the owner and jobs.</param>
/// <param name="Depth">0 for work nobody delegated; one more than the parent's for delegated work.</param>
/// <param name="JobId">The job that queued it, when a job did.</param>
/// <param name="EndReason">Why it ended, once it has; null while it is open, and for tasks that ended before reasons were recorded.</param>
public sealed record AgentTask(
    long Id,
    long AgentId,
    string AgentName,
    string Prompt,
    string? Workspace,
    string Source,
    string? DedupeKey,
    int Priority,
    AgentTaskStatus Status,
    int Attempts,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? FinishedUtc,
    string? Summary,
    string? Error,
    AgentUsage Usage,
    int Turns,
    int ToolCalls,
    string? Model,
    long? ParentTaskId = null,
    string? RequestedBy = null,
    int Depth = 0,
    long? JobId = null,
    AgentEndReason? EndReason = null)
{
    public bool IsFinished => Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled;

    public bool IsOpen => Status is AgentTaskStatus.Queued or AgentTaskStatus.Running;
}

/// <summary>How a run ended, written once when it ends. EndReason says why, so the pages can offer the fix that matches.</summary>
public sealed record AgentTaskOutcome(AgentTaskStatus Status, string? Summary, string? Error, AgentUsage Usage, int Turns, int ToolCalls, string? Model, AgentEndReason? EndReason = null);

public enum AgentStepKind
{
    Text,
    ToolCall,
    ToolResult,
    Note,
    Error
}

/// <summary>One line of a task's transcript: what the model said, a call it made, what came back, or Waymark's own note.</summary>
public sealed record AgentStep(AgentStepKind Kind, string Text, string? Tool = null, bool IsError = false);

public sealed record StoredAgentStep(long Id, long TaskId, int Seq, AgentStep Step, DateTimeOffset CreatedUtc);

/// <summary>
/// Newest first; BeforeId pages towards older tasks. RequestedBy keeps the tasks one client asked for (an agent's client id or an MCP client's);
/// ParentTaskId the tasks one running task asked for. Source keeps one kind of asker (<see cref="AgentTaskSources"/>); OpenOnly keeps the queued
/// and running tasks; JobId the tasks one job queued.
/// </summary>
public sealed record AgentTaskQuery(
    long? AgentId = null,
    AgentTaskStatus? Status = null,
    long? BeforeId = null,
    int Limit = 50,
    string? RequestedBy = null,
    long? ParentTaskId = null,
    string? Source = null,
    bool OpenOnly = false,
    long? JobId = null);

/// <summary>What the Agents page shows beside each agent.</summary>
public sealed record AgentTaskSummary(long AgentId, int Queued, int Running, AgentTaskStatus? LastStatus, DateTimeOffset? LastFinishedUtc, long TokensToday);

public enum EnqueueResult
{
    Queued,
    Duplicate,
    UnknownAgent,
    AgentDisabled,
    WorkspaceNotAllowed,
    Invalid
}

/// <param name="Task">The queued task, or for a duplicate the one already waiting.</param>
public sealed record EnqueueOutcome(EnqueueResult Result, AgentTask? Task, string Message)
{
    public bool Accepted => Result == EnqueueResult.Queued;
}
