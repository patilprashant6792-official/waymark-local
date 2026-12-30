using System.Collections.Concurrent;
using System.Threading.Channels;
using Waymark.Core.Agents;

namespace Waymark.Host.Agents;

/// <summary>Why a run's token was cancelled, so the executor records the right ending.</summary>
public enum AgentStopReason
{
    None,
    Owner,
    TimeLimit,
    Shutdown,
    Paused,

    /// <summary>The task that handed this one on was cancelled.</summary>
    ParentCancelled,

    /// <summary>The client or agent that asked for it took it back.</summary>
    Caller
}

/// <summary>
/// The running tasks of this process and their cancellation, so the owner can stop one and deleting an agent stops its run. It also knows which
/// running tasks wait for another agent's task, to keep a wait from deadlocking and to free the waiting run's place in the worker.
/// </summary>
public sealed class AgentRuns
{
    private readonly ConcurrentDictionary<long, Run> _runs = new();
    private readonly ConcurrentDictionary<long, long> _waits = new();
    private readonly Lock _waitLock = new();

    // Stops for tasks the worker has claimed but whose run has not begun yet; the run takes its own when it begins.
    private readonly Dictionary<long, AgentStopReason> _early = [];
    private readonly Lock _beginLock = new();

    public int Count => _runs.Count;

    public bool IsRunning(long taskId) => _runs.ContainsKey(taskId);

    /// <summary>
    /// Starts tracking a run, before anything is prepared for it, so a stop always finds it. Its token ends on shutdown, when the owner cancels, or at
    /// the time limit once <see cref="Run.StartTimer"/> set one; dispose the run when it ends.
    /// </summary>
    public Run Begin(long taskId, long agentId, CancellationToken shutdown)
    {
        var run = new Run(this, taskId, agentId, shutdown);
        lock (_beginLock)
        {
            if (_runs.TryAdd(taskId, run))
            {
                if (_early.Remove(taskId, out var reason))
                {
                    run.Stop(reason);
                }

                return run;
            }
        }

        run.Dispose();
        throw new InvalidOperationException($"Task {taskId} is already running.");
    }

    /// <summary>The same with its time limit running from now on.</summary>
    public Run Begin(long taskId, long agentId, TimeSpan timeLimit, CancellationToken shutdown)
    {
        var run = Begin(taskId, agentId, shutdown);
        run.StartTimer(timeLimit);
        return run;
    }

    /// <summary>Stops a task that is marked as running but may not have begun here yet: its run stops as soon as it begins.</summary>
    public void StopWhenItBegins(long taskId, AgentStopReason reason)
    {
        lock (_beginLock)
        {
            if (_runs.TryGetValue(taskId, out var run))
            {
                run.Stop(reason);
            }
            else
            {
                _early.TryAdd(taskId, reason);
            }
        }
    }

    /// <summary>Takes back a stop no run took: its task had ended meanwhile. False when there is none.</summary>
    public bool ForgetStop(long taskId)
    {
        lock (_beginLock)
        {
            return _early.Remove(taskId);
        }
    }

    /// <summary>Asks a running task to stop, for the given reason (the owner, unless said otherwise). False when it is not running here.</summary>
    public bool Cancel(long taskId, AgentStopReason reason = AgentStopReason.Owner)
    {
        if (!_runs.TryGetValue(taskId, out var run))
        {
            return false;
        }

        run.Stop(reason);
        return true;
    }

    /// <summary>Stops every run of one agent; returns how many.</summary>
    public int CancelAgent(long agentId)
    {
        var count = 0;
        foreach (var run in _runs.Values.Where(run => run.AgentId == agentId))
        {
            run.Stop(AgentStopReason.Owner);
            count++;
        }

        return count;
    }

    /// <summary>Stops every run for the given reason (Waymark was paused); returns how many.</summary>
    public int StopAll(AgentStopReason reason)
    {
        var count = 0;
        foreach (var run in _runs.Values)
        {
            run.Stop(reason);
            count++;
        }

        return count;
    }

    /// <summary>Runs that are waiting for another agent's task right now. They do not count against the worker's limit, so the task they wait for can start.</summary>
    public int WaitingCount => _waits.Count;

    /// <summary>The task an agent runs here now, or null when it runs none.</summary>
    public long? RunningTaskOf(long agentId) => _runs.Values.FirstOrDefault(run => run.AgentId == agentId)?.TaskId;

    /// <summary>The agent whose task a running task waits for, or null when it waits for none.</summary>
    public long? AgentAwaitedBy(long taskId) => _waits.TryGetValue(taskId, out var agentId) ? agentId : null;

    /// <summary>
    /// Records that a running task waits for a task of <paramref name="awaitedAgentId"/>, unless that would never end (the awaited agent's work
    /// waits, directly or through others, on the waiting agent): then null, and nothing is recorded. Dispose the result when the wait ends. The
    /// check and the record are one step, so two agents that start to wait on each other at the same moment cannot both pass.
    /// </summary>
    public IDisposable? TryBeginWait(long waiterTaskId, long waiterAgentId, long awaitedAgentId)
    {
        lock (_waitLock)
        {
            if (AgentDelegation.WouldDeadlock(waiterAgentId, awaitedAgentId, RunningTaskOf, AgentAwaitedBy))
            {
                return null;
            }

            _waits[waiterTaskId] = awaitedAgentId;
            return new WaitScope(this, waiterTaskId);
        }
    }

    private sealed class WaitScope(AgentRuns owner, long taskId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lock (owner._waitLock)
                {
                    owner._waits.TryRemove(taskId, out _);
                }
            }
        }
    }

    public sealed class Run : IDisposable
    {
        private readonly AgentRuns _owner;
        private readonly CancellationTokenSource _source;
        private readonly CancellationTokenRegistration _onShutdown;
        private CancellationTokenSource? _timer;
        private int _reason;

        internal Run(AgentRuns owner, long taskId, long agentId, CancellationToken shutdown)
        {
            _owner = owner;
            TaskId = taskId;
            AgentId = agentId;
            _source = new CancellationTokenSource();
            _onShutdown = shutdown.Register(() => Stop(AgentStopReason.Shutdown));
        }

        /// <summary>The time limit, once the timer runs.</summary>
        public TimeSpan TimeLimit { get; private set; }

        public long TaskId { get; }

        public long AgentId { get; }

        public CancellationToken Token => _source.Token;

        /// <summary>The first reason the run was stopped for; None while it was not.</summary>
        public AgentStopReason Reason => (AgentStopReason)Volatile.Read(ref _reason);

        /// <summary>Starts the time limit. Called once, by whoever began the run, when the preparations are done.</summary>
        public void StartTimer(TimeSpan timeLimit)
        {
            if (_timer is not null)
            {
                throw new InvalidOperationException($"The time limit of task {TaskId} already runs.");
            }

            TimeLimit = timeLimit;
            _timer = new CancellationTokenSource(timeLimit);
            _timer.Token.Register(() => Stop(AgentStopReason.TimeLimit));
        }

        public void Stop(AgentStopReason reason)
        {
            if (Interlocked.CompareExchange(ref _reason, (int)reason, (int)AgentStopReason.None) == (int)AgentStopReason.None)
            {
                try
                {
                    _source.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The run ended meanwhile.
                }
            }
        }

        public void Dispose()
        {
            // Only this run's own entry: a second Begin for the same task disposes its new run, which must not drop the one that is running.
            _owner._runs.TryRemove(new KeyValuePair<long, Run>(TaskId, this));
            _onShutdown.Dispose();
            _timer?.Dispose();
            _source.Dispose();
        }
    }
}

/// <summary>Wakes the worker early: a task was queued, a run ended, a key was saved. Several signals before it wakes count as one.</summary>
public sealed class AgentWorkSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Notify() => _channel.Writer.TryWrite(true);

    /// <summary>Returns when notified or after the timeout, whichever comes first.</summary>
    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        try
        {
            await _channel.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The timeout: look for work anyway.
        }
    }
}
