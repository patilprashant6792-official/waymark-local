using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>What the trail reads, and when.</summary>
public partial class AgentTrail
{
    private async Task LoadAsync()
    {
        // Events can overlap: only the newest load may draw, so an older answer never replaces a newer one.
        var load = ++_load;
        try
        {
            var stretch = _stretch is { } known ? await Trail.RefreshAsync(known, Cancel) : await Trail.SinceLastVisitAsync(Cancel);
            var last = stretch.Runs.Count > 0 ? stretch.Runs[^1] : (await Trail.EarlierAsync(long.MaxValue, 1, Cancel)).FirstOrDefault();
            var open = await Admin.ListTasksAsync(new AgentTaskQuery(OpenOnly: true, Limit: OpenLimit), Cancel);
            await AddFactsAsync(stretch.Runs);
            await NameClientsAsync([.. stretch.Runs.Select(run => run.Task), .. open]);
            if (load != _load)
            {
                return;
            }

            var first = _stretch is null;
            _stretch = stretch;
            _lastEnd = last?.Task.FinishedUtc ?? last?.Task.CreatedUtc;
            _open = [.. open.OrderBy(task => task.Status == AgentTaskStatus.Running ? 0 : 1).ThenByDescending(task => task.Priority).ThenBy(task => task.Id)];
            if (first)
            {
                _moreEarlier = stretch.From > 0 || stretch.Count.Runs > stretch.Runs.Count;
            }

            _arrivals.Read(stretch.Runs, _open);
            _error = null;
            await MarkAsync();
            if (!first && Run is { } open_ && _turn is null && stretch.Runs.Any(run => run.Task.Id == open_))
            {
                // The run the owner watched has ended: its report opens where they are.
                _stay = open_;
                await ReadAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The trail of agent work could not be loaded");
            _error = "The trail could not be loaded. The Live page has the details.";
        }
    }

    // What each run left on the wall. A verdict can come after the run ended, so all that is shown is asked for again.
    private async Task MarkAsync()
    {
        try
        {
            var marks = new Dictionary<long, WallRunMarks>();
            foreach (var some in All.Concat(_found ?? []).Append(_extra).OfType<AgentTrailRun>().Select(run => run.Task.Id).Distinct().Chunk(AgentTrailService.MaxRuns))
            {
                foreach (var (id, left) in await Wall.MarksAsync(some, Cancel))
                {
                    marks[id] = left;
                }
            }

            _marks = marks;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            // The trail reads without them.
            Logger.LogError(ex, "What the runs on the trail left on the wall could not be loaded");
        }
    }

    // A search or "failed today" looks through all kept work, also from before the owner's place.
    private async Task FindAsync()
    {
        var search = ++_search;
        if (!Searching && !Failed)
        {
            _found = null;
            return;
        }

        try
        {
            var tasks = Searching ? await Admin.ListTasksAsync(new AgentTaskQuery(Text: Query, Limit: SearchLimit), Cancel) : FailedToday;
            var runs = await Trail.OfTasksAsync([.. tasks.Select(task => task.Id)], Cancel);
            await AddFactsAsync(runs);
            await NameClientsAsync([.. runs.Select(run => run.Task)]);
            if (search == _search)
            {
                _found = runs;
                _error = null;
                await MarkAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The trail could not be searched");
            _error = "The search did not work. The Live page has the details.";
        }
    }

    /// <summary>Reads the run the address names, and brings it into view unless it was opened where it stands.</summary>
    private async Task ReadAsync()
    {
        var stay = _stay == Run;
        _stay = null;
        _turn = null;
        _extra = null;
        _lines.Clear();
        if (Run is not { } id)
        {
            return;
        }

        try
        {
            var task = await Admin.GetTaskAsync(id, Cancel);
            if (task is null)
            {
                _error = $"Run #{id} is no longer kept: finished work is removed after {AgentWords.Count(Admin.Options.RetentionDays, "day")}.";
                return;
            }

            _arrivals.TakeIn(id);
            var fresh = Fresh;
            var at = fresh.ToList().FindIndex(run => run.Task.Id == id);
            _take = at < 0 ? _take : Math.Max(_take, fresh.Count - at);
            if (task.IsFinished && at < 0 && _earlier.All(run => run.Task.Id != id))
            {
                _extra = (await Trail.OfTasksAsync([id], Cancel)).FirstOrDefault();
                await AddFactsAsync(_extra is null ? [] : [_extra]);
                await NameClientsAsync([task]);
                await MarkAsync();
            }

            _reveal = stay ? null : AgentSections.RunId(id);
            if (!task.IsFinished)
            {
                return;
            }

            var turn = await AgentTurnReader.ReadAsync(Admin, Line, task, _lines, Cancel);
            if (Run == id)
            {
                _turn = turn;
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Run {TaskId} could not be loaded for the trail", id);
            _error = "That run could not be loaded. The Live page has the details.";
        }
    }

    private async Task AddFactsAsync(IReadOnlyList<AgentTrailRun> runs)
    {
        // A run that ended does not change, so each is read once.
        foreach (var (id, facts) in await Trail.FactsAsync([.. runs.Select(run => run.Task.Id).Where(id => !_facts.ContainsKey(id))], Cancel))
        {
            _facts[id] = facts;
        }
    }

    private async Task NameClientsAsync(IReadOnlyList<AgentTask> tasks)
    {
        foreach (var client in tasks.Where(task => task is { Source: AgentTaskSources.Api, RequestedBy.Length: > 0 }).Select(task => task.RequestedBy!).Distinct().Where(client => !_clients.ContainsKey(client)).ToList())
        {
            if (await Names.ClientNameAsync(client, Cancel) is var name && name != HomeFactsService.UnknownClient)
            {
                _clients[client] = name;
            }
        }
    }

    private async Task WalkBackAsync()
    {
        _walking = true;
        try
        {
            var all = All;
            var earlier = await Trail.EarlierAsync(all.Count > 0 ? all[0].No : (_stretch?.From ?? 0) + 1, AgentTrailService.StepBack, Cancel);
            await AddFactsAsync(earlier);
            await NameClientsAsync([.. earlier.Select(run => run.Task)]);
            _earlier = [.. earlier, .. _earlier];
            _moreEarlier = earlier.Count == AgentTrailService.StepBack;
            await MarkAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Earlier runs could not be loaded for the trail");
            _error = "The earlier runs could not be loaded. The Live page has the details.";
        }
        finally
        {
            _walking = false;
        }
    }
}
