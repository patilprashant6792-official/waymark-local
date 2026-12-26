using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Ui;

/// <summary>The agents' open work for the top of Home's Agents family. <see cref="MoreWaits"/> says that more is queued than is shown.</summary>
public sealed record AgentWorkNow(IReadOnlyList<LineItem> Items, bool MoreWaits)
{
    public static AgentWorkNow None { get; } = new([], false);
}

/// <summary>
/// Looks up the agent work Home's lines are about, in one read for all of them, and lists what the agents work on now. The work is not only what the
/// calls show: a task runs on after its call returned, and a job has no call at all.
/// </summary>
public sealed class AgentLines(IAgentTaskStore tasks, IAgentStore agents, AgentReadiness readiness, TimeProvider time)
{
    public const int MaxWaiting = 10;
    private const int MaxRunning = 50;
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

        var found = new Dictionary<long, AgentTask>();
        foreach (var chunk in wanted.Chunk(MaxAtOnce))
        {
            foreach (var task in await tasks.ListByIdsAsync(chunk, ct))
            {
                found[task.Id] = task;
            }
        }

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

    /// <summary>What the agents work on, longest at it first, then what waits, next in line first.</summary>
    /// <param name="watched">A task whose line is open: it stays in the list after it ended, so the owner reads its end.</param>
    public async Task<AgentWorkNow> OpenAsync(long? watched, CancellationToken ct)
    {
        var running = await tasks.ListAsync(new AgentTaskQuery(Status: AgentTaskStatus.Running, Limit: MaxRunning), ct);
        var queued = await tasks.ListAsync(new AgentTaskQuery(Status: AgentTaskStatus.Queued, Limit: MaxRunning), ct);
        List<AgentTask> shown = [.. running.OrderBy(task => task.StartedUtc), .. queued.OrderByDescending(task => task.Priority).ThenBy(task => task.Id).Take(MaxWaiting)];
        if (watched is { } id && shown.All(task => task.Id != id) && await tasks.GetAsync(id, ct) is { } ended)
        {
            shown.Insert(0, ended);
        }

        return shown.Count == 0 ? AgentWorkNow.None : new AgentWorkNow(await FillAsync([.. shown.Select(AgentLineView.ItemOf)], ct), queued.Count > MaxWaiting);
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
