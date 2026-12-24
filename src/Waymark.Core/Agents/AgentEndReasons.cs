namespace Waymark.Core.Agents;

/// <summary>
/// Why a task ended, recorded with its ending so a page can say what to do next without reading the message. Stored as its lower-case name;
/// a value this version does not know reads back as null, never as an error.
/// </summary>
public enum AgentEndReason
{
    /// <summary>The model ended its turn: the task is done.</summary>
    Done,

    /// <summary>It used every turn the agent allows.</summary>
    TurnLimit,

    /// <summary>A reply hit the agent's output token limit.</summary>
    OutputLimit,

    /// <summary>The conversation outgrew the model's context window.</summary>
    ContextFull,

    /// <summary>The model declined to go on.</summary>
    ModelRefused,

    /// <summary>The model stopped in a way the runner does not expect.</summary>
    ModelError,

    /// <summary>The provider refused or failed (rate limit, overload, a bad key).</summary>
    ProviderFailed,

    /// <summary>None of the agent's tools are available: switched off in Waymark or not allowed for it.</summary>
    NoTools,

    /// <summary>No key is saved for the agent's provider.</summary>
    NoKey,

    /// <summary>The agent's provider is not part of this Waymark.</summary>
    ProviderMissing,

    /// <summary>The agent could not reach Waymark's MCP endpoint.</summary>
    ConnectFailed,

    /// <summary>The agent was deleted before the task started.</summary>
    AgentDeleted,

    /// <summary>Waymark was paused while it ran.</summary>
    Paused,

    /// <summary>It ran past the agent's time limit.</summary>
    TimeLimit,

    /// <summary>The owner cancelled it.</summary>
    CancelledByOwner,

    /// <summary>The task that handed it on was cancelled, and took it along.</summary>
    CancelledWithParent,

    /// <summary>Waymark stopped while it ran, more than once.</summary>
    Interrupted,

    /// <summary>Anything else; the message and the log say what.</summary>
    Unexpected,

    /// <summary>A built-in agent's task named a workspace where Waymark agents are off (switched off while it waited).</summary>
    WorkspaceOff,

    /// <summary>The conversation it continues could not be read back: it expired, or this computer's key for it changed.</summary>
    ConversationLost,
}

/// <summary>The one thing a task's page offers after it ended, besides reading the transcript.</summary>
public enum AgentEndFix
{
    /// <summary>Nothing to fix: it ended as asked.</summary>
    None,

    /// <summary>Queue the same task again.</summary>
    RunAgain,

    /// <summary>Raise the agent's limits (turns, output tokens or time), then run it again.</summary>
    RaiseLimits,

    /// <summary>Save or test the provider key on the Setup page.</summary>
    AddKey,

    /// <summary>Give the agent tools it may use.</summary>
    ChangeTools,

    /// <summary>Resume Waymark, then queue it again.</summary>
    Resume,

    /// <summary>Allow Waymark's agents in the task's workspace (on the workspace's page), then queue it again.</summary>
    AllowWorkspace,
}

/// <summary>What each ending means for the owner. Pure.</summary>
public static class AgentEndReasons
{
    public static AgentEndFix FixOf(AgentEndReason? reason) => reason switch
    {
        null => AgentEndFix.RunAgain,
        AgentEndReason.Done or AgentEndReason.CancelledByOwner or AgentEndReason.CancelledWithParent => AgentEndFix.None,
        AgentEndReason.TurnLimit or AgentEndReason.OutputLimit or AgentEndReason.TimeLimit => AgentEndFix.RaiseLimits,
        AgentEndReason.NoKey or AgentEndReason.ProviderFailed => AgentEndFix.AddKey,
        AgentEndReason.NoTools => AgentEndFix.ChangeTools,
        AgentEndReason.Paused => AgentEndFix.Resume,
        AgentEndReason.WorkspaceOff => AgentEndFix.AllowWorkspace,
        _ => AgentEndFix.RunAgain,
    };

    /// <summary>The ending in a few words, for the outcome line of a task: "Stopped at the turn limit".</summary>
    public static string Headline(AgentTaskStatus status, AgentEndReason? reason) => (status, reason) switch
    {
        (AgentTaskStatus.Queued, _) => "Waiting in the queue",
        (AgentTaskStatus.Running, _) => "Working",
        (AgentTaskStatus.Succeeded, _) => "Done",
        (_, AgentEndReason.TurnLimit) => "Stopped at the turn limit",
        (_, AgentEndReason.OutputLimit) => "A reply hit the output token limit",
        (_, AgentEndReason.TimeLimit) => "Stopped at the time limit",
        (_, AgentEndReason.ContextFull) => "The conversation outgrew the model's context",
        (_, AgentEndReason.ModelRefused) => "The model declined to go on",
        (_, AgentEndReason.ModelError) => "The model stopped unexpectedly",
        (_, AgentEndReason.ProviderFailed) => "The model provider refused or failed",
        (_, AgentEndReason.NoTools) => "No tools were available to it",
        (_, AgentEndReason.NoKey) => "No provider key is saved",
        (_, AgentEndReason.ProviderMissing) => "Its provider is not available",
        (_, AgentEndReason.ConnectFailed) => "It could not reach Waymark",
        (_, AgentEndReason.AgentDeleted) => "The agent was deleted",
        (_, AgentEndReason.Paused) => "Stopped because Waymark was paused",
        (_, AgentEndReason.WorkspaceOff) => "Waymark agents are off in this workspace",
        (_, AgentEndReason.ConversationLost) => "Its conversation could not be read",
        (_, AgentEndReason.CancelledByOwner) => "Cancelled by you",
        (_, AgentEndReason.CancelledWithParent) => "Cancelled with the task that handed it on",
        (_, AgentEndReason.Interrupted) => "Waymark stopped while it ran",
        (AgentTaskStatus.Cancelled, _) => "Cancelled",
        _ => "Failed",
    };
}
