using System.Collections.Concurrent;
using System.Globalization;
using Waymark.Core.Agents;
using Waymark.Core.Events;

namespace Waymark.Host.Agents.Wall;

/// <summary>
/// Keeps the wall moving: wakes the agent that sorts it when something waits, shows questions as they were asked when no verdict comes in time, tells the
/// pages when the end of a run changed the wall, and posts Waymark's own word when an agent keeps failing. It looks at the database only after something
/// happened, or every half minute.
/// </summary>
public sealed class WallKeeper(
    IWallStore wall,
    IAgentStore agents,
    IAgentTaskStore tasks,
    IAgentQueue queue,
    IEventBus events,
    AgentOptions options,
    TimeProvider time,
    ILogger<WallKeeper> logger) : BackgroundService
{
    /// <summary>A run often says several things: they are sorted together.</summary>
    internal static readonly TimeSpan Gather = TimeSpan.FromSeconds(10);

    /// <summary>After a review that sorted nothing the next one waits for something new, or this long.</summary>
    internal static readonly TimeSpan TryAgain = TimeSpan.FromMinutes(15);

    internal const int FailuresBeforeAWord = 2;

    internal const string ReviewPrompt = "Something waits on the wall. Start with wall_review, decide everything it shows with wall_decide, and repeat until nothing waits.";

    private const string ReviewKey = "wall:review";
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LookAnyway = TimeSpan.FromSeconds(30);

    private readonly List<IDisposable> _subscriptions = [];
    private readonly ConcurrentDictionary<(long Agent, string Day), int> _failures = new();
    private long _submittedTicks;
    private int _dirty = 1;
    private DateTimeOffset _lastLook = DateTimeOffset.MinValue;
    private DateTimeOffset _lastWake = DateTimeOffset.MinValue;
    private int _waitingAtWake = int.MaxValue;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Subscribed before the worker starts its first task, so no end is missed.
        _subscriptions.Add(events.Subscribe<WallChanged>(OnWallChanged));
        _subscriptions.Add(events.Subscribe<AgentTaskChanged>(OnTaskChangedAsync));
        return base.StartAsync(cancellationToken);
    }

    public override void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Beat, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await TickAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "The wall could not be looked after; it is tried again shortly");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Waymark is stopping.
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (Interlocked.Exchange(ref _dirty, 0) == 0 && now - _lastLook < LookAnyway)
        {
            return;
        }

        _lastLook = now;
        var waiting = await wall.CountWaitingAsync(ct).ConfigureAwait(false);
        if (waiting == 0)
        {
            _waitingAtWake = int.MaxValue;
            return;
        }

        var inReview = await WakeAsync(waiting, now, ct).ConfigureAwait(false);
        var shown = await wall.FallBackAsync(now - (inReview ? WallRules.VerdictWaitInReview : WallRules.VerdictWait), imported: false, now, ct).ConfigureAwait(false);
        if (shown > 0)
        {
            logger.LogInformation("{Count} report(s) of agents were not sorted in time; questions among them are shown as they were asked", shown);
            await events.PublishAsync(new WallChanged(WallChangeKind.Decided)).ConfigureAwait(false);
        }
    }

    /// <summary>Gives the agent that sorts the wall its work when it can take it; true while a review waits or runs.</summary>
    private async Task<bool> WakeAsync(int waiting, DateTimeOffset now, CancellationToken ct)
    {
        if (!options.CanRun || await agents.GetByNameAsync(WallRules.HeraldName, ct).ConfigureAwait(false) is not { BuiltIn.Retired: false, Settings.Enabled: true } herald)
        {
            return false;
        }

        if ((await tasks.ListAsync(new AgentTaskQuery(AgentId: herald.Id, OpenOnly: true, Limit: 1), ct).ConfigureAwait(false)).Count > 0)
        {
            return true;
        }

        // Look again soon: what is gathered now is not lost when nothing else happens.
        var submitted = new DateTimeOffset(Interlocked.Read(ref _submittedTicks), TimeSpan.Zero);
        if (now - submitted < Gather)
        {
            Interlocked.Exchange(ref _dirty, 1);
            return false;
        }

        // The last review left as much as it found: another one now would only spend tokens on the same.
        if (waiting >= _waitingAtWake && submitted <= _lastWake && now - _lastWake < TryAgain)
        {
            return false;
        }

        var outcome = await queue.EnqueueAsync(new NewAgentTask(herald.Id, ReviewPrompt, null, AgentTaskSources.Event, ReviewKey, AgentPriorities.Normal), ct).ConfigureAwait(false);
        if (!outcome.Accepted && outcome.Result != EnqueueResult.Duplicate)
        {
            logger.LogWarning("The wall could not be given to {Agent} to sort: {Message}", herald.Name, outcome.Message);
            return false;
        }

        _lastWake = now;
        _waitingAtWake = waiting;
        return true;
    }

    private ValueTask OnWallChanged(WallChanged change)
    {
        if (change.Kind == WallChangeKind.Submitted)
        {
            Interlocked.Exchange(ref _submittedTicks, time.GetUtcNow().UtcTicks);
            Interlocked.Exchange(ref _dirty, 1);
        }

        return ValueTask.CompletedTask;
    }

    internal async ValueTask OnTaskChangedAsync(AgentTaskChanged change)
    {
        if (change.Status is AgentTaskStatus.Queued or AgentTaskStatus.Running)
        {
            return;
        }

        try
        {
            Interlocked.Exchange(ref _dirty, 1);
            if (change.Status == AgentTaskStatus.Failed)
            {
                await FailedAsync(change).ConfigureAwait(false);
            }

            if (await wall.TouchesAsync(change.TaskId, CancellationToken.None).ConfigureAwait(false))
            {
                // Its reports can be sorted from now on, so they count as new now.
                Interlocked.Exchange(ref _submittedTicks, time.GetUtcNow().UtcTicks);
                await events.PublishAsync(new WallChanged(WallChangeKind.Decided)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "What the end of agent task {TaskId} means for the wall could not be worked out", change.TaskId);
        }
    }

    // Once is on the trail; again on the same day is worth the owner's time, and then it is one post that counts.
    private async Task FailedAsync(AgentTaskChanged change)
    {
        var now = time.GetUtcNow();
        var day = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var old in _failures.Keys.Where(key => key.Day != day))
        {
            _failures.TryRemove(old, out _);
        }

        if (_failures.AddOrUpdate((change.AgentId, day), 1, (_, times) => times + 1) < FailuresBeforeAWord
            || await tasks.GetAsync(change.TaskId, CancellationToken.None).ConfigureAwait(false) is not { } task
            || await agents.GetAsync(change.AgentId, CancellationToken.None).ConfigureAwait(false) is not { IsTemporary: false })
        {
            return;
        }

        await wall.SystemPostAsync(
            new NewWallPost(task.Workspace, null, WallRules.SystemName, task.Id, WallPostKind.System, $"{task.AgentName} keeps failing today", task.Error ?? "No reason was recorded."),
            $"failing:{task.AgentId}:{day}",
            count: true,
            now,
            CancellationToken.None).ConfigureAwait(false);
        await events.PublishAsync(new WallChanged(WallChangeKind.Decided)).ConfigureAwait(false);
    }
}
