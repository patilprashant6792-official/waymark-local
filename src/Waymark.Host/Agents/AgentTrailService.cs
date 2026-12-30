using Waymark.Core.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>The stretch of trail the page opens with.</summary>
/// <param name="From">The number it starts after: the owner's place, or the last day on a first visit.</param>
/// <param name="FromUtc">When the owner stood there; null on a first visit.</param>
/// <param name="Count">Every run after it, also those too old to be among <paramref name="Runs"/>.</param>
/// <param name="Runs">The newest of them, in the order they ended.</param>
/// <param name="Moved">The owner has been to the end on this visit already, so their place is further on than From.</param>
public sealed record AgentTrailStretch(long From, DateTimeOffset? FromUtc, AgentTrailCount Count, IReadOnlyList<AgentTrailRun> Runs, bool Moved = false);

/// <summary>
/// What the trail of the Agents page asks for: the runs since the owner was here, what each did, and their place. Moving the place is no change worth an
/// audit row. What agents ask and report is on the wall (<see cref="Wall.WallService"/>).
/// </summary>
public sealed class AgentTrailService(IAgentTrailStore trail, TimeProvider time)
{
    /// <summary>After weeks away the newest runs are enough to read; a line says how many came before them.</summary>
    public const int MaxRuns = 300;

    /// <summary>How many earlier runs one step back shows.</summary>
    public const int StepBack = 60;

    public const int RunsPerCard = 9;

    /// <summary>Opening a run and coming back is one visit: until then the page still starts where it did.</summary>
    public static readonly TimeSpan Visit = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan FirstVisit = TimeSpan.FromDays(1);

    public async Task<AgentTrailStretch> SinceLastVisitAsync(CancellationToken ct)
    {
        var (from, fromUtc, moved) = await StartAsync(ct);
        return new AgentTrailStretch(from, fromUtc, await trail.CountAsync(from, ct), await trail.ListAsync(from, null, MaxRuns, ct), moved);
    }

    /// <summary>What ended since midnight, by this computer's clock.</summary>
    public async Task<AgentTrailCount> CountTodayAsync(CancellationToken ct)
    {
        var local = time.GetUtcNow().ToLocalTime();
        return await trail.CountAsync(await trail.BeforeAsync(new DateTimeOffset(local.Date, local.Offset).ToUniversalTime(), ct), ct);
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

    private async Task<(long From, DateTimeOffset? FromUtc, bool Moved)> StartAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return await trail.PlaceAsync(ct) switch
        {
            { } place when now - place.AtUtc >= Visit => (place.No, place.AtUtc, false),
            { PreviousNo: { } before } place => (before, place.PreviousUtc, true),
            _ => (await trail.BeforeAsync(now - FirstVisit, ct), null, false),
        };
    }
}
