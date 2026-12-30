using Waymark.Core.Agents;

namespace Waymark.Host.Ui;

/// <summary>
/// Which work the open trail shows, and which waits behind its "new runs" button: the newest stands on top, so work that starts while the owner reads
/// would push the text away under their eyes. Work that was on the page while it ran stays there when it ends.
/// </summary>
public sealed class AgentTrailArrivals
{
    private readonly HashSet<long> _shown = [];

    public bool Shows(long taskId) => _shown.Contains(taskId);

    /// <summary>What was read again. A page that shows nothing yet has nobody to disturb: it takes everything in.</summary>
    public void Read(IReadOnlyList<AgentTrailRun> runs, IReadOnlyList<AgentTask> open)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(open);
        if (!Ids(runs, open).Any(_shown.Contains))
        {
            TakeIn(runs, open);
        }
    }

    public void TakeIn(IReadOnlyList<AgentTrailRun> runs, IReadOnlyList<AgentTask> open) => _shown.UnionWith(Ids(runs, open));

    /// <summary>The owner asked for this one by its address.</summary>
    public void TakeIn(long taskId) => _shown.Add(taskId);

    public int Waiting(IReadOnlyList<AgentTrailRun> runs, IReadOnlyList<AgentTask> open) => Ids(runs, open).Distinct().Count(id => !_shown.Contains(id));

    /// <summary>The number up to which every run is on the page: the owner's place never passes one that still waits. 0 when there is none.</summary>
    public long CompleteTo(IReadOnlyList<AgentTrailRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        return runs.TakeWhile(run => _shown.Contains(run.Task.Id)).LastOrDefault()?.No ?? 0;
    }

    private static IEnumerable<long> Ids(IReadOnlyList<AgentTrailRun> runs, IReadOnlyList<AgentTask> open) => runs.Select(run => run.Task.Id).Concat(open.Select(task => task.Id));
}
