using Waymark.Core.Connectors;
namespace Waymark.Core.Agents;

/// <summary>
/// Whether an agent can be asked more after it answered. Both kinds run on the same queue and engine; a conversation agent's turns also keep what
/// was said and read before. Its scheduled jobs stay single tasks: nobody is there to answer.
/// </summary>
public enum AgentKind
{
    /// <summary>Each task stands alone: the agent decides, finishes and forgets.</summary>
    Task,

    /// <summary>Work someone gives it opens a conversation, which the asker continues with the agents tool (ask) or on the task's page.</summary>
    Conversation
}
/// <summary>How an agent's file-changing (Confirm) tool calls run: at once, or after the owner approves each one in the bell.</summary>
public enum AgentApprovalMode
{
    Auto,
    Ask
}

/// <summary>
/// Bounds of one task. A daily token budget of 0 means no budget. How long one answer may be is not among them: an answer is as long as the
/// question takes, and the provider gives every reply the room its model has.
/// </summary>
public sealed record AgentLimits(int MaxTurns, int TaskTimeoutSeconds, long DailyTokenBudget);

/// <summary>
/// What the owner configures for one agent. Tools are tool names (the allowlist the server enforces); Workspaces are workspace names, empty meaning
/// every workspace. Provider is the id of an <see cref="IAgentModelProvider"/> ("anthropic"). Delegates are the ids of the agents this one may give
/// work to with the agents tool; empty means none. Scheduled work is kept apart, as the agent's jobs (<see cref="AgentJob"/>). Kind says whether
/// the asker can go on asking (<see cref="AgentKind"/>). News says what of its work the owner wants to hear about and what is routine; empty means the
/// general rule every agent has (<see cref="AgentPrompt"/>).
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
    bool Enabled,
    AgentKind Kind = AgentKind.Task,
    string News = "");

/// <summary>
/// A built-in agent's link to the manifest it came from: the manifest id (also its name), the manifest version last applied, and whether Waymark
/// stopped shipping it (then it is switched off and kept for its history).
/// </summary>
public sealed record BuiltInAgentInfo(string Id, int Version, bool Retired);

/// <summary>
/// A saved agent. <paramref name="BuiltIn"/> is set for an agent Waymark ships and maintains (see <see cref="BuiltInAgents"/>);
/// <paramref name="ConnectorId"/> for an agent of a connected app, which works in that app and in no workspace. <paramref name="Access"/> is how far
/// such an agent may go, and <paramref name="IsConnectorMain"/> marks the one the app was connected with: its connector decides its name and
/// instructions, and only disconnecting the app ends it. The owner may add others and delete them.
/// </summary>
/// <param name="MadeBy">The client that created it through the agents tool; null when the owner or Waymark did.</param>
/// <param name="MadeByAgentId">The agent that created it, when one did: that agent may give it work and ask to change it.</param>
/// <param name="IdleMinutes">Set for a temporary agent: it is deleted, with everything it did, this long after its last work ended.</param>
/// <param name="MayCreate">The owner lets this agent create agents (<see cref="AgentCreationRules.MayMake"/>).</param>
public sealed record AgentDefinition(
    long Id,
    AgentSettings Settings,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    string ChangedBy,
    BuiltInAgentInfo? BuiltIn = null,
    long? ConnectorId = null,
    ConnectorAccess Access = ConnectorAccess.Look,
    bool IsConnectorMain = false,
    string? MadeBy = null,
    long? MadeByAgentId = null,
    int? IdleMinutes = null,
    bool MayCreate = false)
{
    public string Name => Settings.Name;

    /// <summary>Who the agent is in the audit trail, on the Home line and as the author of the notes it writes.</summary>
    public string ClientId => AgentRules.ClientIdOf(Settings.Name);

    public bool IsBuiltIn => BuiltIn is not null;

    /// <summary>Its tools come from its connector: it works in that app and nowhere else.</summary>
    public bool IsConnector => ConnectorId is not null;

    public bool IsTemporary => IdleMinutes is not null;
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
/// ThreadId continues that conversation; OpensThread starts one with this task (the queue sets it for a conversation agent). Answers: the task carries
/// the owner's answer to a question of the wall; when that question is no longer open, the task that already acts on it is returned as a duplicate.
/// Comments: the task answers what the owner wrote under a post, and its answer becomes the reply there.
/// RequestedByAgentId is the agent behind RequestedBy, when an agent asked: names can change and be used again, its number never is.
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
    long? JobId = null,
    long? ThreadId = null,
    bool OpensThread = false,
    AgentWallAnswer? Answers = null,
    long? RequestedByAgentId = null,
    AgentWallComment? Comments = null);

public sealed record AgentUsage(long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens)
{
    public static AgentUsage Zero { get; } = new(0, 0, 0, 0);

    /// <summary>Every token the provider counted: fresh input, cached input (read and written) and output.</summary>
    public long Total => InputTokens + OutputTokens + CacheReadTokens + CacheWriteTokens;

    /// <summary>
    /// What a daily budget counts, and so what the pages show: cached input that was only read costs about a tenth and would swamp the figure.
    /// </summary>
    public long Counted => InputTokens + OutputTokens + CacheWriteTokens;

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
/// <param name="ThreadId">The conversation this task is a turn of; null for a task that stands alone. The number stays when the conversation is gone.</param>
/// <param name="ThreadTurn">Which turn of the conversation it is, from 1; 0 without one.</param>
/// <param name="RequestedByAgentId">The agent that asked, when one did: what decides whose task it is, whatever that agent is called by now.</param>
/// <param name="Cost">What it cost so far, its interrupted starts included; null when it used no model, or ran before costs were kept.</param>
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
    AgentEndReason? EndReason = null,
    long? ThreadId = null,
    int ThreadTurn = 0,
    long? RequestedByAgentId = null,
    AgentCost? Cost = null)
{
    public bool IsFinished => Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled;

    public bool IsOpen => Status is AgentTaskStatus.Queued or AgentTaskStatus.Running;
}

/// <summary>
/// How a run ended, written once when it ends. EndReason says why, so the pages can offer the fix that matches. Thread is the conversation as it
/// is after this turn, saved in the same write; null when the turn leaves the saved conversation as it was. Report is what the answer holds for the
/// trail, kept in that write too; null for a run that did not succeed.
/// </summary>
public sealed record AgentTaskOutcome(
    AgentTaskStatus Status,
    string? Summary,
    string? Error,
    AgentUsage Usage,
    int Turns,
    int ToolCalls,
    string? Model,
    AgentEndReason? EndReason = null,
    AgentThreadSave? Thread = null,
    AgentReport? Report = null);

/// <summary>
/// A conversation with one agent: its workspace is fixed when it opens. Turns counts the turns asked for; SavedTurn is the last one whose messages
/// are in the saved history, also when it ended early but what it read was kept (a turn that was cancelled or refused leaves the history as it was).
/// </summary>
/// <param name="OpenedBy">The client or agent that opened it, by the name it had then; null for the owner.</param>
/// <param name="OpenedByAgentId">The agent that opened it, when one did: only that one may go on with it.</param>
public sealed record AgentThread(
    long Id,
    long AgentId,
    string? Workspace,
    string? OpenedBy,
    int Turns,
    int SavedTurn,
    DateTimeOffset CreatedUtc,
    DateTimeOffset LastUsedUtc,
    long? OpenedByAgentId = null);

/// <param name="Json">The saved messages (<see cref="AgentHistoryJson"/>); null while no turn has ended yet, or when they cannot be read.</param>
/// <param name="Unreadable">Something is saved but cannot be decrypted here (the key of this computer's account changed).</param>
public sealed record AgentThreadHistory(string? Json, bool Unreadable);

public sealed record AgentThreadSave(long ThreadId, int Turn, string HistoryJson);

public enum AgentStepKind
{
    Text,
    ToolCall,
    ToolResult,
    Note,
    Error
}

/// <summary>One line of a task's transcript: what the model said, a call it made, what came back, or Waymark's own note.</summary>
/// <param name="CallId">On what came back: the call's row in the audit trail, which keeps the whole input and output for a while.</param>
/// <param name="Intent">On a call: what it asked for, in a few words.</param>
public sealed record AgentStep(AgentStepKind Kind, string Text, string? Tool = null, bool IsError = false, long? CallId = null, string? Intent = null);

public sealed record StoredAgentStep(long Id, long TaskId, int Seq, AgentStep Step, DateTimeOffset CreatedUtc);

/// <summary>
/// Newest first; BeforeId pages towards older tasks. RequestedBy keeps the tasks one client asked for, RequestedByAgentId those one agent asked for;
/// ParentTaskId the tasks one running task asked for. Source keeps one kind of asker (<see cref="AgentTaskSources"/>); OpenOnly keeps the queued
/// and running tasks; JobId the tasks one job queued; ThreadId the turns of one conversation. AskedOnly keeps the tasks someone asked for that are
/// no turn of a conversation; Text those whose prompt, answer or error contains it, ignoring case.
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
    long? JobId = null,
    long? ThreadId = null,
    bool AskedOnly = false,
    string? Text = null,
    long? RequestedByAgentId = null);

/// <summary>
/// Pieces of work, each by its newest task: a conversation counts once, whatever its number of turns, and a task that stands alone is one of its
/// own. Open keeps what is queued or runs, otherwise what has ended, the last to end first. ClientsOnly keeps the work an MCP client gave.
/// </summary>
public sealed record AgentWorkQuery(bool Open, bool ClientsOnly, int Limit);
/// <summary>What the Agents page shows beside each agent.</summary>
public sealed record AgentTaskSummary(long AgentId, int Queued, int Running, AgentTaskStatus? LastStatus, DateTimeOffset? LastFinishedUtc, long TokensToday);

/// <summary>Who asked for work: the kind of asker (<see cref="AgentTaskSources"/>) and, for a client or an agent, its id.</summary>
public sealed record AgentAsker(string Source, string? RequestedBy);

/// <summary>One conversation as a list shows it. It outlives its saved messages: Kept is false once only its turns are left to read.</summary>
public sealed record AgentConversationSummary(
    long ThreadId,
    string FirstPrompt,
    int Turns,
    IReadOnlyList<AgentAsker> Askers,
    long LastTaskId,
    AgentTaskStatus LastStatus,
    DateTimeOffset LastAtUtc,
    bool Kept);

/// <summary>What an agent does on its own, one row per job and one for the Waymark events that wake it: how often today, and its newest run.</summary>
public sealed record AgentRoutine(string Source, long? JobId, int Today, int FailedToday, long LastTaskId, AgentTaskStatus LastStatus, DateTimeOffset LastAtUtc);

/// <summary>What an agent is doing now: its running task, where it works and the newest call of it, if it made one.</summary>
/// <param name="Workspace">The one workspace of the task; null when it uses its own, or works in an app.</param>
public sealed record AgentNow(long AgentId, long TaskId, string Prompt, string? Tool, string? Intent, string? Workspace = null);

/// <summary>What an agent spent on one UTC day.</summary>
public sealed record AgentDayTokens(DateOnly Day, long Tokens);

public enum EnqueueResult
{
    Queued,
    Duplicate,
    UnknownAgent,
    AgentDisabled,
    WorkspaceNotAllowed,
    Invalid,

    /// <summary>The conversation's last turn still waits or runs; Task is that turn.</summary>
    ConversationBusy,

    /// <summary>The conversation cannot go on: gone, out of turns, or its agent no longer holds conversations.</summary>
    ConversationClosed
}

/// <param name="Task">The queued task, or for a duplicate or a busy conversation the one already waiting.</param>
public sealed record EnqueueOutcome(EnqueueResult Result, AgentTask? Task, string Message)
{
    public bool Accepted => Result == EnqueueResult.Queued;
}
