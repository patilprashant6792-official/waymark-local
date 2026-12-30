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

    /// <summary>A reply reached the most its model can write at once, so it was cut off.</summary>
    OutputLimit,

    /// <summary>The conversation outgrew the model's context window.</summary>
    ContextFull,

    /// <summary>The model declined to go on.</summary>
    ModelRefused,

    /// <summary>The model stopped in a way the runner does not expect.</summary>
    ModelError,

    /// <summary>The provider was busy, out of reach or failed; trying again later may work.</summary>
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

    /// <summary>The provider refused the key.</summary>
    KeyRejected,

    /// <summary>The provider refused the request itself, such as a model id it does not know: the same request fails again.</summary>
    RequestRejected,

    /// <summary>The client or the agent that had asked for it cancelled it.</summary>
    CancelledByCaller,

    /// <summary>While the task waited, the owner took its workspace away from the agent, or switched the workspace off.</summary>
    WorkspaceTaken,
}

/// <summary>The one thing a task's page offers after it ended, besides reading the transcript.</summary>
public enum AgentEndFix
{
    /// <summary>Nothing to fix: it ended as asked.</summary>
    None,

    /// <summary>Queue the same task again.</summary>
    RunAgain,

    /// <summary>Raise the agent's limits (turns or time), then run it again.</summary>
    RaiseLimits,

    /// <summary>Save or test the provider key on the Setup page.</summary>
    AddKey,

    /// <summary>Give the agent tools it may use.</summary>
    ChangeTools,

    /// <summary>Resume Waymark, then queue it again.</summary>
    Resume,

    /// <summary>Allow Waymark's agents in the task's workspace (on the workspace's page), then queue it again.</summary>
    AllowWorkspace,

    /// <summary>Pick a model the provider knows.</summary>
    ChangeModel,

    /// <summary>Let the agent work in the task's workspace again.</summary>
    ChangeWorkspaces,
}

/// <summary>What each ending means for the owner. Pure.</summary>
public static class AgentEndReasons
{
    /// <summary>Which ending a provider's failure is: the key, the request, or the provider itself.</summary>
    public static AgentEndReason OfFailure(ModelFailure failure) => failure switch
    {
        ModelFailure.Unauthorized => AgentEndReason.KeyRejected,
        ModelFailure.BadRequest => AgentEndReason.RequestRejected,
        _ => AgentEndReason.ProviderFailed,
    };

    /// <summary>
    /// Whether a conversation's turn that ended this way without an ending of its own still hands its finished steps to the next turn. Not one
    /// somebody stopped, and not one whose messages the provider refused or could not hold: with those saved, every later turn could fail too.
    /// </summary>
    public static bool KeepsFinishedSteps(AgentEndReason reason) =>
        reason is AgentEndReason.TimeLimit or AgentEndReason.ProviderFailed or AgentEndReason.KeyRejected or AgentEndReason.ConnectFailed;

    public static AgentEndFix FixOf(AgentEndReason? reason) => reason switch
    {
        null => AgentEndFix.RunAgain,
        AgentEndReason.Done or AgentEndReason.CancelledByOwner or AgentEndReason.CancelledByCaller or AgentEndReason.CancelledWithParent => AgentEndFix.None,
        AgentEndReason.TurnLimit or AgentEndReason.TimeLimit => AgentEndFix.RaiseLimits,
        AgentEndReason.NoKey or AgentEndReason.KeyRejected => AgentEndFix.AddKey,
        AgentEndReason.RequestRejected => AgentEndFix.ChangeModel,
        AgentEndReason.NoTools => AgentEndFix.ChangeTools,
        AgentEndReason.Paused => AgentEndFix.Resume,
        AgentEndReason.WorkspaceOff => AgentEndFix.AllowWorkspace,
        AgentEndReason.WorkspaceTaken => AgentEndFix.ChangeWorkspaces,
        _ => AgentEndFix.RunAgain,
    };

    /// <summary>The ending in a few words, for the outcome line of a task: "Stopped at the turn limit".</summary>
    public static string Headline(AgentTaskStatus status, AgentEndReason? reason) => (status, reason) switch
    {
        (AgentTaskStatus.Queued, _) => "Waiting in the queue",
        (AgentTaskStatus.Running, _) => "Working",
        (AgentTaskStatus.Succeeded, _) => "Done",
        (_, AgentEndReason.TurnLimit) => "Stopped at the turn limit",
        (_, AgentEndReason.OutputLimit) => "The answer was cut off",
        (_, AgentEndReason.TimeLimit) => "Stopped at the time limit",
        (_, AgentEndReason.ContextFull) => "The conversation outgrew the model's context",
        (_, AgentEndReason.ModelRefused) => "The model declined to go on",
        (_, AgentEndReason.ModelError) => "The model stopped unexpectedly",
        (_, AgentEndReason.ProviderFailed) => "The model provider refused or failed",
        (_, AgentEndReason.KeyRejected) => "The provider did not accept the key",
        (_, AgentEndReason.RequestRejected) => "The provider refused the request",
        (_, AgentEndReason.NoTools) => "No tools were available to it",
        (_, AgentEndReason.NoKey) => "No provider key is saved",
        (_, AgentEndReason.ProviderMissing) => "Its provider is not available",
        (_, AgentEndReason.ConnectFailed) => "It could not reach Waymark",
        (_, AgentEndReason.AgentDeleted) => "The agent was deleted",
        (_, AgentEndReason.Paused) => "Stopped because Waymark was paused",
        (_, AgentEndReason.WorkspaceOff) => "Waymark agents are off in this workspace",
        (_, AgentEndReason.WorkspaceTaken) => "It may no longer work in this workspace",
        (_, AgentEndReason.ConversationLost) => "Its conversation could not be read",
        (_, AgentEndReason.CancelledByOwner) => "Cancelled by you",
        (_, AgentEndReason.CancelledByCaller) => "Cancelled by whoever asked for it",
        (_, AgentEndReason.CancelledWithParent) => "Cancelled with the task that handed it on",
        (_, AgentEndReason.Interrupted) => "Waymark stopped while it ran",
        (AgentTaskStatus.Cancelled, _) => "Cancelled",
        _ => "Failed",
    };
}
