using System.Text.Json;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Core.Settings;

namespace Waymark.Host.Agents;

/// <summary>
/// The background loop that turns the queue into runs. At start it recovers tasks left running by a crash and prunes old ones. Then, until
/// Waymark stops: it queues the agents' jobs that are due, and starts queued tasks while fewer than MaxConcurrent work, one per agent at a time,
/// highest priority first, skipping agents whose provider has no key or is blocked and agents over their daily budget (their tasks wait). A run
/// that waits for another agent's task leaves its place free. Each pass also ends the temporary agents whose idle time is over and the requests to
/// create agents nobody decided in time, also while paused. It does nothing else while Waymark is paused, and nothing at all in --stdio mode.
/// </summary>
public sealed class AgentWorker(
    IAgentStore agents,
    IAgentTaskStore tasks,
    IAgentJobStore jobs,
    IAgentQueue queue,
    IAgentProviders providers,
    AgentKeyStore keys,
    AgentProviderHealth health,
    AgentTaskExecutor executor,
    AgentRuns runs,
    AgentWorkSignal signal,
    IConfigStore config,
    IEventBus events,
    TimeProvider time,
    AgentOptions options,
    Waymark.Core.Workspaces.IWorkspaceStore workspaces,
    IWallStore wall,
    ILogger<AgentWorker> logger,
    AgentReadiness? readiness = null,
    AgentLife? life = null,
    AgentRequests? requests = null) : BackgroundService
{
    /// <summary>At most this many times MaxConcurrent runs at once, waiting ones included: waits free a place, but not without bound.</summary>
    public const int MaxRunsFactor = 4;

    private const int MaxJobsPerPass = 100;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.CanRun)
        {
            logger.LogInformation(options.McpAvailable
                ? "Agents are switched off (Waymark:Agents:Enabled); queued tasks wait."
                : "Agents do not run in --stdio mode: there is no MCP listener for them to connect to.");
            await SweepOnlyAsync(stoppingToken).ConfigureAwait(false);
            return;
        }

        await Task.Yield();
        await StartUpAsync(stoppingToken).ConfigureAwait(false);

        // Pausing or resuming takes effect at once, not at the next poll.
        using var onAccess = events.Subscribe<ToolAccessChanged>(_ =>
        {
            signal.Notify();
            return ValueTask.CompletedTask;
        });

        var running = new List<Task>();
        var nextSchedule = DateTimeOffset.MinValue;
        var nextPrune = time.GetUtcNow() + PruneInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                running.RemoveAll(run => run.IsCompleted);
                var now = time.GetUtcNow();
                await SweepAsync(stoppingToken).ConfigureAwait(false);
                if (now >= nextSchedule)
                {
                    await QueueDueJobsAsync(stoppingToken).ConfigureAwait(false);
                    nextSchedule = now + options.ScheduleInterval;
                }

                if (now >= nextPrune)
                {
                    await PruneAsync(stoppingToken).ConfigureAwait(false);
                    nextPrune = now + PruneInterval;
                }

                // Paused: nothing starts, and what runs stops at once rather than spending tokens on calls the pipeline refuses.
                var paused = await IsPausedAsync(stoppingToken).ConfigureAwait(false);
                if (paused && runs.Count > 0)
                {
                    logger.LogInformation("Waymark is paused: stopped {Count} running agent task(s).", runs.StopAll(AgentStopReason.Paused));
                }

                if (HasRoom(running.Count, runs.WaitingCount, options.MaxConcurrent) && !paused)
                {
                    var excluded = await ExcludedAgentsAsync(stoppingToken).ConfigureAwait(false);
                    while (HasRoom(running.Count, runs.WaitingCount, options.MaxConcurrent))
                    {
                        var task = await tasks.ClaimNextAsync(excluded, time.GetUtcNow(), stoppingToken).ConfigureAwait(false);
                        if (task is null)
                        {
                            break;
                        }

                        await events.PublishAsync(new AgentTaskChanged(task.Id, task.AgentId, AgentTaskStatus.Running)).ConfigureAwait(false);
                        running.Add(Task.Run(() => executor.RunAsync(task, stoppingToken), CancellationToken.None));
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The agent worker hit an error; it tries again shortly");
            }

            try
            {
                await signal.WaitAsync(options.PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Every run sees the stop and puts its task back in the queue; wait for them so nothing is left half-written.
        try
        {
            await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Some agent runs did not stop within 10 seconds; the next start recovers them.");
        }
    }

    /// <summary>The agents whose tasks must wait now: no provider, no key, a blocked provider, the day's budget spent, or a connected app signed out.</summary>
    public async Task<IReadOnlyList<long>> ExcludedAgentsAsync(CancellationToken ct)
    {
        var all = await agents.ListAsync(ct).ConfigureAwait(false);
        var usage = (await tasks.SummarizeAsync(StartOfDay(time.GetUtcNow()), ct).ConfigureAwait(false)).ToDictionary(summary => summary.AgentId);
        var ready = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var excluded = new List<long>();
        foreach (var agent in all)
        {
            var providerId = agent.Settings.Provider;
            if (!ready.TryGetValue(providerId, out var ok))
            {
                ok = providers.Find(providerId) is not null
                    && health.BlockReason(providerId) is null
                    && await keys.GetAsync(providerId, ct).ConfigureAwait(false) is not null;
                ready[providerId] = ok;
            }

            var budget = agent.Settings.Limits.DailyTokenBudget;
            var spent = budget > 0 && usage.TryGetValue(agent.Id, out var summary) && summary.TokensToday >= budget;
            var signedOut = readiness is not null && await readiness.ConnectorHoldAsync(agent, ct).ConfigureAwait(false) is not null;
            var sharedSpent = readiness is not null && await readiness.TemporaryHoldAsync(agent, ct).ConfigureAwait(false) is not null;
            if (!ok || spent || signedOut || sharedSpent)
            {
                excluded.Add(agent.Id);
            }
        }

        return excluded;
    }

    /// <summary>
    /// Queues the task of every job that is due, then sets its next run from now: a job that was due while Waymark was off runs once, not once per
    /// missed time. A job whose last task still waits or runs is skipped (its dedupe key) and simply moves on to its next time. A job that cannot
    /// queue (its workspace was switched off, say) is logged and moves on too, so it never blocks the loop.
    /// </summary>
    public async Task<int> QueueDueJobsAsync(CancellationToken ct)
    {
        var queued = 0;
        var now = time.GetUtcNow();
        var due = await jobs.ListDueAsync(now, MaxJobsPerPass, ct).ConfigureAwait(false);
        if (due.Count == 0)
        {
            return 0;
        }

        var byId = (await agents.ListAsync(ct).ConfigureAwait(false)).ToDictionary(agent => agent.Id);
        IReadOnlyList<Waymark.Core.Workspaces.Workspace>? open = null;
        foreach (var job in due)
        {
            var agent = byId.GetValueOrDefault(job.AgentId);
            if (agent is not null && AgentJobRules.IsDue(job, agent.Settings.Enabled, now))
            {
                // A Waymark agent's shipped job runs in every workspace that lets it in: the workspaces are read once per pass, when first needed.
                open ??= agent.IsBuiltIn && job.Settings.Workspace is null ? await workspaces.ListAsync(ct).ConfigureAwait(false) : null;
                foreach (var task in AgentJobRules.TasksOf(job, agent, open ?? []))
                {
                    var outcome = await queue.EnqueueAsync(task, ct).ConfigureAwait(false);
                    if (outcome.Accepted)
                    {
                        queued++;
                    }
                    else if (outcome.Result != EnqueueResult.Duplicate)
                    {
                        logger.LogWarning("The job {Job} of agent {Agent} could not queue its task in {Workspace}: {Message}", job.Settings.Name, agent.Name, task.Workspace ?? "any workspace", outcome.Message);
                    }
                }
            }

            // A switched-off agent's job moves on as well, so switching the agent on later does not fire every missed time at once.
            await jobs.MarkRunAsync(job.Id, now, AgentJobRules.NextRun(job.Settings, now), ct).ConfigureAwait(false);
        }

        if (queued > 0)
        {
            await events.PublishAsync(new AgentsChanged(null)).ConfigureAwait(false);
        }

        return queued;
    }

    /// <summary>
    /// Whether the worker may start another task: fewer than MaxConcurrent runs are working (a run that waits for another agent's task does not
    /// count, or the task it waits for could never start), and never more than <see cref="MaxRunsFactor"/> times MaxConcurrent in all.
    /// </summary>
    public static bool HasRoom(int running, int waiting, int maxConcurrent) =>
        running - Math.Min(waiting, running) < maxConcurrent && running < maxConcurrent * MaxRunsFactor;

    public static DateTimeOffset StartOfDay(DateTimeOffset now) => new(now.UtcDateTime.Date, TimeSpan.Zero);

    /// <summary>
    /// Ends the temporary agents whose time is over and the requests nobody decided. On its own error it says so and lets the rest of the pass go on:
    /// work must not stop because a clean-up failed.
    /// </summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            if (life is not null)
            {
                await life.EndIdleAsync(ct).ConfigureAwait(false);
            }

            if (requests is not null)
            {
                await requests.SweepAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Temporary agents and requests that are over could not be ended; it is tried again shortly");
        }
    }

    // Agents switched off in configuration: nothing runs, but temporary agents still end. In --stdio mode another Waymark may own the database.
    private async Task SweepOnlyAsync(CancellationToken ct)
    {
        while (options.McpAvailable && !ct.IsCancellationRequested)
        {
            await SweepAsync(ct).ConfigureAwait(false);
            await signal.WaitAsync(options.PollInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task StartUpAsync(CancellationToken ct)
    {
        try
        {
            var recovered = await tasks.RecoverInterruptedAsync(options.MaxAttempts, time.GetUtcNow(), ct).ConfigureAwait(false);
            if (recovered > 0)
            {
                logger.LogWarning("{Count} agent task(s) were running when Waymark stopped; they were queued again or, after a second stop, failed.", recovered);
                await events.PublishAsync(new AgentsChanged(null)).ConfigureAwait(false);
            }

            await PruneAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Agent tasks left running could not be recovered");
        }
    }

    // Conversations go first: until one is gone, its turns are kept with it.
    private async Task PruneAsync(CancellationToken ct)
    {
        var threads = await tasks.PruneThreadsAsync(time.GetUtcNow() - TimeSpan.FromDays(options.ThreadRetentionDays), ct).ConfigureAwait(false);
        if (threads > 0)
        {
            logger.LogInformation("Removed {Count} agent conversation(s) not used for {Days} days", threads, options.ThreadRetentionDays);
        }

        var removed = await tasks.PruneAsync(time.GetUtcNow() - TimeSpan.FromDays(options.RetentionDays), ct).ConfigureAwait(false);
        if (removed > 0)
        {
            logger.LogInformation("Removed {Count} agent task(s) older than {Days} days", removed, options.RetentionDays);
        }

        var now = time.GetUtcNow();
        var expired = await wall.ExpireAsync(now - WallRules.UnansweredKept, now, ct).ConfigureAwait(false);
        if (expired > 0)
        {
            logger.LogInformation("Closed {Count} question(s) of agents that waited {Days} days without an answer", expired, WallRules.UnansweredKept.Days);
        }
        var reports = await wall.PruneAsync(now - TimeSpan.FromDays(options.RetentionDays), now - WallRules.HeldKept, ct).ConfigureAwait(false);
        if (reports > 0)
        {
            logger.LogInformation("Removed {Count} settled question(s) and report(s) that were kept off the wall", reports);
        }
    }

    // Fails closed, like the tool pipeline: a value that cannot be read counts as paused.
    private async Task<bool> IsPausedAsync(CancellationToken ct)
    {
        var setting = await config.GetAsync(SettingScope.Global, SettingKeys.Paused, ct).ConfigureAwait(false);
        if (setting is null)
        {
            return false;
        }

        try
        {
            return JsonSerializer.Deserialize<bool>(setting.ValueJson);
        }
        catch (JsonException)
        {
            return true;
        }
    }
}
