namespace Waymark.Core.Agents;

/// <summary>
/// The wall: posts, questions, the owner's comments, and how far the owner has seen it. A question's count changes only together with the row that says who
/// asked. An answer and a comment are written with the task that acts on them (<see cref="IAgentTaskStore"/>), and closed by the trigger that ends it.
/// </summary>
public interface IWallStore
{
    /// <summary>Counts, answers or files what an agent asks, in one write.</summary>
    Task<WallAskOutcome> AskAsync(NewWallAsk ask, DateTimeOffset now, CancellationToken ct);

    /// <summary>Files a report for a verdict; returns its number.</summary>
    Task<long> PostAsync(NewWallPost post, DateTimeOffset now, CancellationToken ct);

    /// <summary>How much a run said with the wall tool already.</summary>
    Task<(int Asks, int Posts)> CountOfRunAsync(long taskId, CancellationToken ct);

    Task<WallBrief> BriefAsync(string? workspace, int open, int answered, DateTimeOffset answeredSince, DateTimeOffset now, CancellationToken ct);

    Task<WallReview> WaitingAsync(int limit, CancellationToken ct);

    /// <summary>What waits for a verdict and could get one now: asks, and posts of runs that ended well.</summary>
    Task<int> CountWaitingAsync(CancellationToken ct);

    /// <summary>Gives a waiting ask its verdict; null when it was written, otherwise why not.</summary>
    Task<string?> DecideAskAsync(long askId, WallAskVerdict verdict, IReadOnlyList<long> targets, string? reason, DateTimeOffset now, CancellationToken ct);

    /// <summary>Gives a waiting post its verdict; null when it was written, otherwise why not.</summary>
    Task<string?> DecidePostAsync(long postId, WallPostStatus status, long? joinTo, string? reason, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// What waited too long: asks become questions as they were asked, posts are kept as not reviewed. Points from before the wall only with
    /// <paramref name="imported"/>. Returns how many changed.
    /// </summary>
    Task<int> FallBackAsync(DateTimeOffset waitingSince, bool imported, DateTimeOffset now, CancellationToken ct);

    /// <summary>How many open questions stand as they were asked, because nobody judged them. One the owner answered or put off is left out.</summary>
    Task<int> CountUnsortedAsync(CancellationToken ct);

    /// <summary>
    /// Takes those questions off the wall and lets their asks wait for a verdict again, for as long as it takes, like points from before the wall.
    /// Returns how many questions.
    /// </summary>
    Task<int> SortAgainAsync(CancellationToken ct);
    /// <summary>The newest activity first.</summary>
    Task<IReadOnlyList<WallPost>> PostsAsync(WallPostQuery query, CancellationToken ct);

    Task<int> CountPostsAsync(IReadOnlyList<WallPostStatus> statuses, DateTimeOffset since, CancellationToken ct);

    Task<IReadOnlyList<WallComment>> CommentsAsync(IReadOnlyCollection<long> postIds, CancellationToken ct);

    /// <summary>The ones asked last first, with who asked.</summary>
    Task<IReadOnlyList<WallQuestion>> QuestionsAsync(WallQuestionQuery query, DateTimeOffset now, CancellationToken ct);

    /// <summary>How a question was asked, the newest first.</summary>
    Task<IReadOnlyList<WallAsk>> AsksAsync(long questionId, int limit, CancellationToken ct);

    /// <summary>The question an ask belongs to; null while it waits, and when it asks nothing.</summary>
    Task<long?> QuestionOfAskAsync(long askId, CancellationToken ct);

    Task<IReadOnlyDictionary<long, WallRunMarks>> MarksAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct);

    Task<WallQuestion?> GetQuestionAsync(long id, CancellationToken ct);

    Task<WallPost?> GetPostAsync(long id, CancellationToken ct);

    /// <summary>Moves a question from one state to another; false when it was in none of <paramref name="from"/>.</summary>
    Task<bool> SetQuestionStatusAsync(long id, IReadOnlyList<WallQuestionStatus> from, WallQuestionStatus to, DateTimeOffset now, CancellationToken ct);

    /// <summary>The owner settles several open questions at once; returns how many were still open.</summary>
    Task<int> DismissAsync(IReadOnlyCollection<long> ids, DateTimeOffset now, CancellationToken ct);
    /// <summary>Keeps the owner's answer to an open question that no agent can act on; false when it was not open any more.</summary>
    Task<bool> AnswerWithoutWorkAsync(long id, string answer, DateTimeOffset now, CancellationToken ct);

    Task<bool> SnoozeAsync(long id, DateTimeOffset? until, CancellationToken ct);

    /// <summary>Makes one time a question was asked a question of its own again; null when it is not one of several.</summary>
    Task<long?> SplitAsync(long askId, DateTimeOffset now, CancellationToken ct);

    /// <summary>The owner puts a post on the wall, or says that keeping it off was right.</summary>
    Task<bool> OverruleAsync(long postId, bool post, DateTimeOffset now, CancellationToken ct);

    /// <summary>The posts the owner judged last, as examples for the next verdicts.</summary>
    Task<IReadOnlyList<WallPost>> OverrulesAsync(int limit, CancellationToken ct);

    /// <summary>Waymark's own post, once for a key: said again, it is counted. With <paramref name="count"/> false a second time changes nothing.</summary>
    Task<int> SystemPostAsync(NewWallPost post, string repeatKey, bool count, DateTimeOffset now, CancellationToken ct);

    Task<WallCounts> CountsAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>The newest first.</summary>
    Task<IReadOnlyList<WallEvent>> EventsAsync(long after, int limit, CancellationToken ct);

    /// <summary>How far the owner has seen the wall; 0 before the first time.</summary>
    Task<long> SeenAsync(CancellationToken ct);

    /// <summary>Only ever forward; false when it was there already.</summary>
    Task<bool> MoveSeenAsync(long no, DateTimeOffset now, CancellationToken ct);

    /// <summary>How many open questions each agent asked.</summary>
    Task<IReadOnlyDictionary<long, int>> WaitingByAgentAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>The newest post of each agent.</summary>
    Task<IReadOnlyDictionary<long, WallPost>> LastPostsAsync(CancellationToken ct);

    /// <summary>Whether the end of this task changed something on the wall, or freed a report for its verdict.</summary>
    Task<bool> TouchesAsync(long taskId, CancellationToken ct);

    /// <summary>
    /// Closes the open questions nobody asked again since <paramref name="askedBefore"/> and the owner did not answer; one they put off keeps its time. Returns
    /// how many. They stay to be opened again, like those the owner settled.
    /// </summary>
    Task<int> ExpireAsync(DateTimeOffset askedBefore, DateTimeOffset now, CancellationToken ct);

    Task<int> PruneAsync(DateTimeOffset closedBefore, DateTimeOffset heldBefore, CancellationToken ct);
}
