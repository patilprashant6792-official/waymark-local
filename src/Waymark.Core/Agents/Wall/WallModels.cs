namespace Waymark.Core.Agents;

public enum WallQuestionStatus
{
    /// <summary>Waits for the owner.</summary>
    Open,

    /// <summary>The owner answered, and an agent acts on it.</summary>
    Answered,

    /// <summary>The run that acted on the answer ended well.</summary>
    Resolved,

    /// <summary>The owner closed it without giving anyone work.</summary>
    Dismissed,

    /// <summary>The owner does not want to be asked this; agents are told to decide themselves.</summary>
    Muted
}

/// <summary>What became of one time an agent asked.</summary>
public enum WallAskVerdict
{
    /// <summary>The words of a question that was there.</summary>
    Exact,

    /// <summary>The agent named the question itself.</summary>
    Named,

    /// <summary>A question of its own.</summary>
    New,

    /// <summary>A question that was there, in other words.</summary>
    Same,

    /// <summary>A line that repeats one or more questions.</summary>
    Restated,

    /// <summary>It asks nothing.</summary>
    NotQuestion,

    /// <summary>Nobody judged it in time, so it is shown as it was asked.</summary>
    Fallback
}

public enum WallAskSource
{
    /// <summary>The wall tool.</summary>
    Tool,

    /// <summary>Read out of a finished answer, under the heading for the owner.</summary>
    Report,

    /// <summary>A point from before the wall.</summary>
    Import
}

public enum WallPostKind
{
    /// <summary>Work that made a difference.</summary>
    Done,

    /// <summary>Something found, nothing changed.</summary>
    Found,
    Warning,

    /// <summary>Waymark's own word about the team.</summary>
    System
}

/// <summary>What an agent thinks of its own update. An opinion: the agent that keeps the wall decides.</summary>
public enum WallPostLabel
{
    /// <summary>It changes what the owner does, decides or relies on.</summary>
    News,

    /// <summary>Upkeep and checks. It is handed in all the same, because another agent may see more in it.</summary>
    Routine
}
public enum WallPostStatus
{
    /// <summary>Waits for its run to end and for a verdict.</summary>
    Pending,
    Published,
    Held,

    /// <summary>Another post of the same run says it.</summary>
    Joined,

    /// <summary>Nobody judged it in time. It is not on the wall, and the owner can put it there.</summary>
    Unreviewed
}

public enum WallCommentStatus
{
    /// <summary>The owner's, and its run has not ended.</summary>
    Sent,
    Replied,
    Failed,

    /// <summary>The agent's own words.</summary>
    Reply
}

public enum WallEventKind
{
    Post,
    Question,

    /// <summary>A question was asked so often that the owner is told again.</summary>
    Repeat,
    Reply,
    ReplyFailed,

    /// <summary>The owner's answer did not settle its question.</summary>
    CameBack
}

/// <summary>An agent that asked. AgentId is null once it is gone; the name stays.</summary>
public sealed record WallAsker(long? AgentId, string Name);

/// <summary>A question for the owner, once, however often and by whomever it is asked.</summary>
/// <param name="Workspace">Null for agents that work in no workspace.</param>
/// <param name="Blocking">An agent stopped a piece of work until the owner says.</param>
/// <param name="Options">Short answers the agent offers.</param>
/// <param name="TimesAsked">In how many runs it was asked.</param>
/// <param name="HiddenAsks">How often it was asked while the owner did not want to hear it.</param>
/// <param name="AnswerFailed">Why the owner's last answer did not settle it.</param>
/// <param name="PostId">The post of the run that asked first, when it has one.</param>
/// <param name="Askers">Who asked, the newest first; filled in lists for the page.</param>
public sealed record WallQuestion(
    long Id,
    string? Workspace,
    string Text,
    WallQuestionStatus Status,
    bool Blocking,
    IReadOnlyList<string> Options,
    int TimesAsked,
    int HiddenAsks,
    string? Answer,
    DateTimeOffset? AnsweredUtc,
    long? AnswerTaskId,
    string? AnswerFailed,
    DateTimeOffset? SnoozeUntilUtc,
    long? PostId,
    DateTimeOffset CreatedUtc,
    DateTimeOffset LastAskedUtc,
    DateTimeOffset? ClosedUtc)
{
    public IReadOnlyList<WallAsker> Askers { get; init; } = [];
}

/// <summary>One time an agent asked, in its own words. Without a verdict it waits for one.</summary>
public sealed record WallAsk(
    long Id,
    long? QuestionId,
    string? Workspace,
    long? AgentId,
    string AgentName,
    long? TaskId,
    string Text,
    WallAskSource Source,
    bool Blocking,
    WallAskVerdict? Verdict,
    string? Reason,
    DateTimeOffset AskedUtc);

/// <summary>What an agent, or Waymark itself, reported.</summary>
/// <param name="AgentId">Null for Waymark's own posts, and once the agent is gone.</param>
/// <param name="Reason">Why it is not on the wall.</param>
/// <param name="OwnerVerdict">True when the owner put it on the wall against the verdict, false when they said the verdict was right.</param>
/// <param name="Repeats">How often Waymark had the same to say.</param>
/// <param name="ActivityUtc">When something last happened to it; the wall is in this order.</param>
/// <param name="Label">What its agent calls it, for the one that sorts; null when the agent did not hand it in itself.</param>
public sealed record WallPost(
    long Id,
    string? Workspace,
    long? AgentId,
    string AgentName,
    long? TaskId,
    WallPostKind Kind,
    string Title,
    string Body,
    WallPostStatus Status,
    string? Reason,
    long? JoinedTo,
    bool? OwnerVerdict,
    int Repeats,
    DateTimeOffset SubmittedUtc,
    DateTimeOffset? PublishedUtc,
    DateTimeOffset ActivityUtc,
    WallPostLabel? Label = null);

/// <summary>The owner's words under a post, or an agent's reply.</summary>
/// <param name="TaskId">The run that answers it, or that wrote the reply.</param>
/// <param name="ReplyTo">The comment a reply belongs to.</param>
public sealed record WallComment(long Id, long PostId, bool ByOwner, string Text, long? TaskId, long? ReplyTo, WallCommentStatus Status, string? Error, DateTimeOffset CreatedUtc);

/// <summary>Something the owner is told about.</summary>
/// <param name="AgentName">Who it is about.</param>
/// <param name="Text">Its first words: a title, a question or a reply.</param>
/// <param name="TimesAsked">For a question, how often it was asked.</param>
public sealed record WallEvent(long No, WallEventKind Kind, long? PostId, long? QuestionId, string AgentName, string Text, int TimesAsked, bool Blocking, DateTimeOffset AtUtc);

/// <param name="NewEvents">What happened since the owner last saw the wall.</param>
/// <param name="LastEvent">The number of the newest event; the place moves there once the owner saw the wall.</param>
/// <param name="OpenQuestions">Waiting for the owner now, the ones put off left out.</param>
/// <param name="Waiting">Reports without a verdict.</param>
/// <param name="Imported">Points from before the wall that still have to be merged.</param>
public sealed record WallCounts(int NewEvents, long LastEvent, int OpenQuestions, int Waiting, int Imported)
{
    public static WallCounts None { get; } = new(0, 0, 0, 0, 0);
}

/// <summary>An agent asks. The caller's agent, task and workspace come from its grant, never from its words.</summary>
/// <param name="SameAs">The question it says this is.</param>
/// <param name="Replaces">Its own waiting ask that this one takes the place of.</param>
/// <param name="Why">Why it asks what was settled before.</param>
public sealed record NewWallAsk(
    string? Workspace,
    long? AgentId,
    string AgentName,
    long? TaskId,
    string Text,
    WallAskSource Source,
    bool Blocking = false,
    IReadOnlyList<string>? Options = null,
    long? SameAs = null,
    long? Replaces = null,
    string? Why = null);

/// <param name="Label">What the agent calls it; null when Waymark took it from the agent's answer.</param>
public sealed record NewWallPost(
    string? Workspace, long? AgentId, string AgentName, long? TaskId, WallPostKind Kind, string Title, string Body, WallPostLabel? Label = null);

public enum WallAskResult
{
    /// <summary>It waits for a verdict.</summary>
    Filed,

    /// <summary>It is an open question: counted.</summary>
    Counted,

    /// <summary>The owner answered it, and an agent acts on that.</summary>
    BeingAnswered,

    /// <summary>The owner answered it before.</summary>
    Settled,

    /// <summary>The owner closed it without an answer.</summary>
    Dismissed,
    Muted,
    Reopened,

    /// <summary>The same words were judged to ask nothing.</summary>
    NotQuestion,

    /// <summary>The question it names is not one of this workspace.</summary>
    NoSuchQuestion
}

public sealed record WallAskOutcome(WallAskResult Result, WallQuestion? Question = null, long? AskId = null);

/// <summary>What waits for a verdict.</summary>
/// <param name="Asks">The oldest first.</param>
/// <param name="Posts">Only of runs that ended well.</param>
public sealed record WallReview(IReadOnlyList<WallAsk> Asks, IReadOnlyList<WallPost> Posts);

/// <summary>What an agent is told when it starts: what waits for the owner in its workspace, and what they answered lately.</summary>
public sealed record WallBrief(IReadOnlyList<WallQuestion> Open, IReadOnlyList<WallQuestion> Answered, int Muted)
{
    public static WallBrief Empty { get; } = new([], [], 0);

    public bool IsEmpty => Open.Count == 0 && Answered.Count == 0;
}

/// <summary>What one run left on the wall, for its entry on the trail.</summary>
public sealed record WallRunMarks(bool Posted, int Asked, int Repeated);

/// <summary>On a new task: it carries the owner's answer to this question.</summary>
public sealed record AgentWallAnswer(long QuestionId, string Text);

/// <summary>On a new task: it answers the owner's comment on this post.</summary>
/// <param name="Retry">The comment that is sent again; null for a new one.</param>
public sealed record AgentWallComment(long PostId, string Text, long? Retry = null);

/// <param name="Text">Words in the title, the text or the agent's name.</param>
public sealed record WallPostQuery(IReadOnlyList<WallPostStatus> Statuses, string? Workspace = null, long? AgentId = null, string? Text = null, int Limit = 20);

public sealed record WallQuestionQuery(IReadOnlyList<WallQuestionStatus> Statuses, long? AgentId = null, string? Text = null, int Limit = 50, bool WithSnoozed = false);
