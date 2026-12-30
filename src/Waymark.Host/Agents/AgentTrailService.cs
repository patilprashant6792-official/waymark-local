using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>The stretch of trail the page opens with.</summary>
/// <param name="From">The number it starts after: the owner's place, or the last day on a first visit.</param>
/// <param name="FromUtc">When the owner stood there; null on a first visit.</param>
/// <param name="Count">Every run after it, also those too old to be among <paramref name="Runs"/>.</param>
/// <param name="Runs">The newest of them, in the order they ended.</param>
/// <param name="Moved">The owner has been to the end on this visit already, so their place is further on than From.</param>
public sealed record AgentTrailStretch(long From, DateTimeOffset? FromUtc, AgentTrailCount Count, IReadOnlyList<AgentTrailRun> Runs, bool Moved = false);

/// <summary>What the owner's answer to a point became.</summary>
/// <param name="Task">The task that acts on it; null when it was refused.</param>
public sealed record AgentAnswerOutcome(AgentTask? Task, string Message)
{
    public bool Taken => Task is not null;
}

/// <summary>
/// What the trail of the Agents page asks for: the runs since the owner was here, what each did, their place, and the points left for them. Moving the
/// place is no change worth an audit row; an answer to a point, and settling one, are.
/// </summary>
public sealed class AgentTrailService(
    IAgentTrailStore trail,
    IAgentTaskStore tasks,
    IAgentQueue queue,
    IAuditStore audit,
    IEventBus events,
    TimeProvider time,
    ILogger<AgentTrailService> logger)
{
    /// <summary>After weeks away the newest runs are enough to read; a line says how many came before them.</summary>
    public const int MaxRuns = 300;

    /// <summary>How many earlier runs one step back shows.</summary>
    public const int StepBack = 60;

    public const int MaxPoints = 100;
    public const int RunsPerCard = 9;

    /// <summary>Opening a run and coming back is one visit: until then the page still starts where it did.</summary>
    public static readonly TimeSpan Visit = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan FirstVisit = TimeSpan.FromDays(1);

    public async Task<AgentTrailStretch> SinceLastVisitAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var (from, fromUtc, moved) = await trail.PlaceAsync(ct) switch
        {
            { } place when now - place.AtUtc >= Visit => (place.No, place.AtUtc, false),
            { PreviousNo: { } before } place => (before, place.PreviousUtc, true),
            _ => (await trail.BeforeAsync(now - FirstVisit, ct), (DateTimeOffset?)null, false),
        };
        return new AgentTrailStretch(from, fromUtc, await trail.CountAsync(from, ct), await trail.ListAsync(from, null, MaxRuns, ct), moved);
    }

    /// <summary>The same stretch again, with what ended since; the place it starts from does not move while the page is open.</summary>
    public async Task<AgentTrailStretch> RefreshAsync(AgentTrailStretch stretch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stretch);
        return stretch with { Count = await trail.CountAsync(stretch.From, ct), Runs = await trail.ListAsync(stretch.From, null, MaxRuns, ct) };
    }

    /// <summary>The runs just before one, in the order they ended.</summary>
    public Task<IReadOnlyList<AgentTrailRun>> EarlierAsync(long before, int count, CancellationToken ct) => trail.ListAsync(0, before, count, ct);

    public Task<IReadOnlyList<AgentTrailRun>> OfTasksAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct) => trail.ListByTasksAsync(taskIds, ct);

    /// <summary>The runs of the last day of every agent, for its card.</summary>
    public async Task<ILookup<long, AgentTrailRun>> LastDayAsync(CancellationToken ct) =>
        (await trail.RecentByAgentAsync(time.GetUtcNow() - TimeSpan.FromDays(1), RunsPerCard, ct)).ToLookup(run => run.Task.AgentId);

    /// <summary>What each of these runs did, from its transcript; a run without one has made no calls.</summary>
    public async Task<IReadOnlyDictionary<long, AgentRunFacts>> FactsAsync(IReadOnlyCollection<long> taskIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(taskIds);
        var facts = new Dictionary<long, AgentRunFacts>();
        foreach (var some in taskIds.Distinct().Chunk(MaxRuns))
        {
            var outlines = await trail.OutlinesAsync(some, ct);
            foreach (var id in some)
            {
                facts[id] = AgentTrailView.Facts(id, AgentsView.Transcript(outlines.GetValueOrDefault(id) ?? []));
            }
        }

        return facts;
    }

    /// <summary>The owner has seen everything up to this run.</summary>
    public Task<bool> MoveForwardAsync(long no, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return trail.MoveForwardAsync(no, now, now - Visit, ct);
    }

    public Task<bool> PutBackAsync(CancellationToken ct) => trail.PutBackAsync(ct);

    public Task<IReadOnlyList<AgentPoint>> OpenPointsAsync(CancellationToken ct) => trail.OpenPointsAsync(null, null, MaxPoints, ct);

    public Task<int> CountOpenPointsAsync(CancellationToken ct) => trail.CountOpenPointsAsync(ct);

    /// <summary>
    /// Gives the agent the owner's answer as work: the next turn of the conversation the point came from when that can go on, otherwise a task of its
    /// own, with the point's words in it. The queue checks everything it always checks; its refusal is the message.
    /// </summary>
    public async Task<AgentAnswerOutcome> AnswerAsync(long pointId, string answer, CancellationToken ct)
    {
        var text = (answer ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return new AgentAnswerOutcome(null, "Write what you decided first.");
        }

        if (await trail.GetPointAsync(pointId, ct) is not { } point)
        {
            return new AgentAnswerOutcome(null, "This point is no longer kept: its agent was deleted.");
        }

        if (point.Status == AgentPointStatus.Answered && point.AnswerTaskId is { } busy && await tasks.GetAsync(busy, ct) is { } underWay)
        {
            return new AgentAnswerOutcome(underWay, $"You answered this already: task #{busy} acts on it.");
        }

        if (point.Status != AgentPointStatus.Open)
        {
            return new AgentAnswerOutcome(null, "This point is settled already.");
        }

        // The whole message counts, not only what the owner typed.
        var prompt = PromptOf(point, text);
        if (AgentRules.PromptError(prompt) is not null)
        {
            return new AgentAnswerOutcome(null, $"That is {prompt.Length - AgentRules.MaxPromptLength:N0} characters too long, with the agent's own words around it. Shorten it.");
        }

        var task = new NewAgentTask(point.AgentId, prompt, point.Workspace, AgentTaskSources.Manual, Priority: AgentPriorities.Owner, Answers: new AgentPointAnswer(point.Id, text));
        var thread = point.TaskId is { } left ? (await tasks.GetAsync(left, ct))?.ThreadId : null;
        var outcome = await queue.EnqueueAsync(task with { ThreadId = thread }, ct);
        if (thread is not null && outcome.Result == EnqueueResult.ConversationClosed)
        {
            outcome = await queue.EnqueueAsync(task, ct);
        }

        if (outcome.Accepted && outcome.Task is { } queued)
        {
            await AuditAsync("agent.point.answered", point, $"#{queued.Id}", ct);
            await events.PublishAsync(new AgentPointsChanged());
            return new AgentAnswerOutcome(queued, outcome.Message);
        }

        // Answered in another tab between the look and the write: the queue gave back the task that answers it.
        if (outcome.Task is { } other && (await trail.GetPointAsync(pointId, ct))?.AnswerTaskId == other.Id)
        {
            return new AgentAnswerOutcome(other, $"You answered this already: task #{other.Id} acts on it.");
        }

        return new AgentAnswerOutcome(null, outcome.Message);
    }

    /// <summary>The owner says it is done, without giving anyone work; false when it was not open any more.</summary>
    public async Task<bool> SettleAsync(long pointId, CancellationToken ct) =>
        await trail.SettlePointAsync(pointId, time.GetUtcNow(), ct) && await ChangedAsync("agent.point.settled", pointId, ct);

    public async Task<bool> ReopenAsync(long pointId, CancellationToken ct) =>
        await trail.ReopenPointAsync(pointId, ct) && await ChangedAsync("agent.point.reopened", pointId, ct);

    /// <summary>What the agent is told: its own words first, because a single run remembers nothing of what it left.</summary>
    internal static string PromptOf(AgentPoint point, string answer)
    {
        var where = point.TaskId is { } task ? $" in task #{task}" : string.Empty;
        return $"You left this for the owner{where}:\n{point.Text}\n\nThe owner answers:\n{answer}\n\nDo what follows from this answer and say what you did. What the owner settled here is settled: do not ask it again.";
    }

    private async Task<bool> ChangedAsync(string action, long pointId, CancellationToken ct)
    {
        if (await trail.GetPointAsync(pointId, ct) is { } point)
        {
            await AuditAsync(action, point, null, ct);
        }

        await events.PublishAsync(new AgentPointsChanged());
        return true;
    }

    private async Task AuditAsync(string action, AgentPoint point, string? args, CancellationToken ct)
    {
        try
        {
            var what = $"point {point.Id}" + (args is null ? string.Empty : $", {args}");
            await audit.AppendAsync(AuditEntries.Create(time, AuditCategory.Config, action, AuthDefaults.AdminActor, AgentRules.ClientIdOf(point.AgentName), AuditOutcome.Ok, what), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not write the audit row for {Action}", action);
        }
    }
}
