using Waymark.Host.Agents;

namespace Waymark.Tests.Agents;

public sealed class AgentRunsTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public void ARunIsTrackedUntilDisposed()
    {
        var runs = new AgentRuns();

        using (runs.Begin(7, 1, TimeSpan.FromMinutes(1), _ct))
        {
            Assert.True(runs.IsRunning(7));
            Assert.Equal(1, runs.Count);
            Assert.Throws<InvalidOperationException>(() => runs.Begin(7, 1, TimeSpan.FromMinutes(1), _ct));

            // The refused second start must not drop the run that is going.
            Assert.True(runs.IsRunning(7));
            Assert.True(runs.Cancel(7));
        }

        Assert.False(runs.IsRunning(7));
        Assert.False(runs.Cancel(7));
    }

    [Fact]
    public void StopAllStopsEveryRunWithTheReason()
    {
        var runs = new AgentRuns();
        using var first = runs.Begin(7, 1, TimeSpan.FromMinutes(1), _ct);
        using var second = runs.Begin(8, 2, TimeSpan.FromMinutes(1), _ct);

        Assert.Equal(2, runs.StopAll(AgentStopReason.Paused));

        Assert.Equal((AgentStopReason.Paused, AgentStopReason.Paused), (first.Reason, second.Reason));
    }

    [Fact]
    public void TheOwnerStopsARun()
    {
        var runs = new AgentRuns();
        using var run = runs.Begin(7, 1, TimeSpan.FromMinutes(1), _ct);

        Assert.True(runs.Cancel(7));

        Assert.True(run.Token.IsCancellationRequested);
        Assert.Equal(AgentStopReason.Owner, run.Reason);
    }

    [Fact]
    public async Task TheTimeLimitStopsARun()
    {
        var runs = new AgentRuns();
        using var run = runs.Begin(7, 1, TimeSpan.FromMilliseconds(30), _ct);

        await Task.Delay(Timeout.Infinite, run.Token).ContinueWith(_ => { }, TaskScheduler.Default);

        Assert.Equal(AgentStopReason.TimeLimit, run.Reason);
    }

    [Fact]
    public void ShutdownStopsARunAndTheFirstReasonWins()
    {
        var runs = new AgentRuns();
        using var shutdown = new CancellationTokenSource();
        using var run = runs.Begin(7, 1, TimeSpan.FromMinutes(1), shutdown.Token);

        shutdown.Cancel();
        runs.Cancel(7);

        Assert.Equal(AgentStopReason.Shutdown, run.Reason);
    }

    [Fact]
    public void CancelAgentStopsOnlyThatAgentsRuns()
    {
        var runs = new AgentRuns();
        using var mine = runs.Begin(7, 1, TimeSpan.FromMinutes(1), _ct);
        using var other = runs.Begin(8, 2, TimeSpan.FromMinutes(1), _ct);

        Assert.Equal(1, runs.CancelAgent(1));

        Assert.True(mine.Token.IsCancellationRequested);
        Assert.False(other.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task TheSignalWakesTheWaiterEarly()
    {
        var signal = new AgentWorkSignal();
        signal.Notify();
        signal.Notify();

        var started = DateTime.UtcNow;
        await signal.WaitAsync(TimeSpan.FromSeconds(30), _ct);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WithoutASignalTheWaitEndsAtTheTimeout()
    {
        var signal = new AgentWorkSignal();

        await signal.WaitAsync(TimeSpan.FromMilliseconds(20), _ct);
    }

    [Fact]
    public void AWaitIsCountedUntilItEnds()
    {
        var runs = new AgentRuns();
        using var planner = runs.Begin(10, 1, TimeSpan.FromMinutes(1), _ct);

        var wait = runs.TryBeginWait(10, 1, 2);

        Assert.NotNull(wait);
        Assert.Equal(1, runs.WaitingCount);
        Assert.Equal(2, runs.AgentAwaitedBy(10));
        Assert.Equal(10, runs.RunningTaskOf(1));
        Assert.Null(runs.RunningTaskOf(2));

        wait.Dispose();
        wait.Dispose();
        Assert.Equal(0, runs.WaitingCount);
        Assert.Null(runs.AgentAwaitedBy(10));
    }

    [Fact]
    public void TwoAgentsCannotWaitForEachOther()
    {
        var runs = new AgentRuns();
        using var planner = runs.Begin(10, 1, TimeSpan.FromMinutes(1), _ct);
        using var reviewer = runs.Begin(20, 2, TimeSpan.FromMinutes(1), _ct);

        using var first = runs.TryBeginWait(10, 1, 2);
        var second = runs.TryBeginWait(20, 2, 1);

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.Equal(1, runs.WaitingCount);
    }

    [Fact]
    public void OnceTheFirstWaitEndsTheOtherMayWait()
    {
        var runs = new AgentRuns();
        using var planner = runs.Begin(10, 1, TimeSpan.FromMinutes(1), _ct);
        using var reviewer = runs.Begin(20, 2, TimeSpan.FromMinutes(1), _ct);

        runs.TryBeginWait(10, 1, 2)!.Dispose();

        using var second = runs.TryBeginWait(20, 2, 1);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task WaitsBegunAtTheSameMomentNeverBothPass()
    {
        for (var round = 0; round < 50; round++)
        {
            var runs = new AgentRuns();
            using var planner = runs.Begin(10, 1, TimeSpan.FromMinutes(1), _ct);
            using var reviewer = runs.Begin(20, 2, TimeSpan.FromMinutes(1), _ct);
            using var start = new ManualResetEventSlim();

            var a = Task.Run(() => { start.Wait(_ct); return runs.TryBeginWait(10, 1, 2); }, _ct);
            var b = Task.Run(() => { start.Wait(_ct); return runs.TryBeginWait(20, 2, 1); }, _ct);
            start.Set();
            var waits = await Task.WhenAll(a, b);

            Assert.Single(waits, wait => wait is not null);
            foreach (var wait in waits)
            {
                wait?.Dispose();
            }
        }
    }
}
