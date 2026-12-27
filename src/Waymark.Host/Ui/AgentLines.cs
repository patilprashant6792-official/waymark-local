using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Ui;

/// <summary>What is still going, pinned above Home's calls. <see cref="More"/> counts the agents' open pieces of work that are not shown.</summary>
public sealed record WorkNow(IReadOnlyList<LineItem> Items, int More)
{
    public static WorkNow None { get; } = new([], 0);
}

/// <summary>
/// Looks up the agent work Home's lines are about, in one read for all of them, and gives each piece of work a line of its own: a conversation, or a
/// task that stands alone, however many calls asked for it. The work is not only what the calls show: a task runs on after its call returned, and a
/// job has no call at all.
/// </summary>
public sealed class AgentLines(IAgentTaskStore tasks, IAgentStore agents, AgentReadiness readiness, TimeProvider time)
{
    /// <summary>How many queued pieces of work the Agents family shows.</summary>
    public const int MaxWaiting = 10;

    private const int MaxOpen = 100;
    private const int MaxAtOnce = 500;

    /// <summary>The lines with how the work of each stands now; a line that is not about an agent's work stays as it is.</summary>
    public async Task<IReadOnlyList<LineItem>> FillAsync(IReadOnlyList<LineItem> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        var wanted = items.SelectMany(item => item.Work?.TaskIds ?? []).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return items;
        }

        var found = new List<AgentTask>();
        foreach (var chunk in wanted.Chunk(MaxAtOnce))
        {
            found.AddRange(await tasks.ListByIdsAsync(chunk, ct));
        }

        return await ResolveAsync(items, found, ct);
    }

    /// <summary>The open work, one line each: what runs, longest at it first, then what waits, next in line first.</summary>
    /// <param name="clientsOnly">Only the work an MCP client gave or made a call about, not what is only the owner's, the jobs' or another agent's.</param>
    public async Task<IReadOnlyList<LineItem>> OpenAsync(bool clientsOnly, CancellationToken ct)
    {
        var open = await tasks.ListWorkAsync(new AgentWorkQuery(Open: true, clientsOnly, MaxOpen), ct);
        return await LinesOfAsync(
        [
            .. open.Where(task => task.Status == AgentTaskStatus.Running).OrderBy(task => task.StartedUtc),
            .. open.Where(task => task.Status == AgentTaskStatus.Queued).OrderByDescending(task => task.Priority).ThenBy(task => task.Id),
        ], ct);
    }

    /// <summary>The ended work clients gave, asked about or went on with, one line each, the last to end first.</summary>
    public async Task<IReadOnlyList<LineItem>> EndedAsync(int limit, CancellationToken ct) =>
        await LinesOfAsync(await tasks.ListWorkAsync(new AgentWorkQuery(Open: false, ClientsOnly: true, limit), ct), ct);

    /// <summary>The line of one piece of work by its key, open or ended and whoever gave it; null when it is no longer kept.</summary>
    public async Task<LineItem?> OfAsync(string key, CancellationToken ct)
    {
        var task = AgentLineView.TalkOf(key) is { } thread ? (await tasks.ListAsync(new AgentTaskQuery(ThreadId: thread, Limit: 1), ct)).FirstOrDefault()
            : AgentLineView.TaskOf(key) is { } id ? await tasks.GetAsync(id, ct)
            : null;
        return task is null ? null : (await LinesOfAsync([task], ct))[0];
    }

    /// <summary>
    /// Whether this task's work has a line of its own: one of those shown, or a client's, which gets one even when it is older than those.
    /// </summary>
    /// <param name="shown">The keys of the lines of work on the page.</param>
    public async Task<bool> HasLineAsync(long taskId, IReadOnlySet<string> shown, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shown);
        return await tasks.GetAsync(taskId, ct) is { } task && (task.Source == AgentTaskSources.Api || shown.Contains(AgentLineView.KeyOf(task)));
    }

    private Task<IReadOnlyList<LineItem>> LinesOfAsync(IReadOnlyList<AgentTask> work, CancellationToken ct) =>
        ResolveAsync([.. work.Select(AgentLineView.ItemOf)], work, ct);

    private async Task<IReadOnlyList<LineItem>> ResolveAsync(IReadOnlyList<LineItem> items, IReadOnlyList<AgentTask> known, CancellationToken ct)
    {
        var found = known.DistinctBy(task => task.Id).ToDictionary(task => task.Id);
        var at = time.GetUtcNow();
        var now = found.Values.Any(task => task.Status == AgentTaskStatus.Running) ? (await tasks.ListNowAsync(ct)).ToDictionary(row => row.TaskId) : [];
        var holds = await HoldsAsync(found.Values.Where(task => task.Status == AgentTaskStatus.Queued).Select(task => task.AgentId).Distinct(), at, ct);
        return
        [
            .. items.Select(item => item.Work is { TaskIds.Count: > 0 } work && AgentLineView.Resolve(work, found, now, holds, at) is var line
                ? item with { Work = line, Intent = line.Asked ?? item.Intent }
                : item),
        ];
    }

    private async Task<IReadOnlyDictionary<long, AgentHold>> HoldsAsync(IEnumerable<long> agentIds, DateTimeOffset at, CancellationToken ct)
    {
        var holds = new Dictionary<long, AgentHold>();
        foreach (var id in agentIds)
        {
            if (await agents.GetAsync(id, ct) is { } agent
                && await readiness.HoldAsync(agent, await tasks.TokensSinceAsync(id, AgentWorker.StartOfDay(at), ct), ct) is { } hold)
            {
                holds[id] = hold;
            }
        }

        return holds;
    }
}
