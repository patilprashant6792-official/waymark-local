using System.Collections.Concurrent;
using Waymark.Core.Agents;
using Waymark.Core.Code;
using Waymark.Core.Events;
using Waymark.Core.Memory;
using Waymark.Core.Workspaces;

namespace Waymark.Host.Agents.BuiltIn;

/// <summary>What the triggers read about a workspace's memory, kept apart so they can be tested without the memory stores.</summary>
public interface IBuiltInTriggerState
{
    /// <summary>The owner approved repairs (automatic mode) and the workspace has open items agents may repair.</summary>
    Task<bool> HasRepairsForAgentsAsync(long workspaceId, CancellationToken ct);

    Task<int> FlowCountAsync(long workspaceId, CancellationToken ct);
}

public sealed class BuiltInTriggerState(IFeatureMapStore flows, IMemoryRepairStore repairs, IMemoryRepairSettings settings, TimeProvider time) : IBuiltInTriggerState
{
    public async Task<bool> HasRepairsForAgentsAsync(long workspaceId, CancellationToken ct) =>
        (await settings.GetAsync(ct)).Mode == MemoryRepairMode.Automatic && (await repairs.CountsAsync(workspaceId, time.GetUtcNow(), ct)).ForAgents > 0;

    public async Task<int> FlowCountAsync(long workspaceId, CancellationToken ct) =>
        (await flows.CountByWorkspaceAsync(ct)).GetValueOrDefault(workspaceId);
}

/// <summary>
/// Wakes built-in agents on what happens in Waymark, as their manifests' triggers say:
/// <list type="bullet">
/// <item><c>memory.repairs</c>: a workspace's repair queue has items agents may fix, and the owner's repair mode is automatic.</item>
/// <item><c>index.completed</c>: a workspace finished indexing and has no flows yet.</item>
/// </list>
/// Each queues a task at job priority, once per agent and workspace within the trigger's cooldown (kept in memory, so a restart may fire one
/// early), and never while the same task still waits or runs. Nothing is queued when agents cannot run.
/// </summary>
public sealed class BuiltInAgentTriggers(
    IEventBus events,
    IAgentStore agents,
    IAgentQueue queue,
    IWorkspaceStore workspaces,
    IBuiltInTriggerState state,
    BuiltInAgentCatalogProvider catalogs,
    AgentOptions options,
    TimeProvider time,
    ILogger<BuiltInAgentTriggers> logger) : IHostedService, IDisposable
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastQueued = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _subscriptions = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _subscriptions.Add(events.Subscribe<MemoryRepairsChanged>(OnRepairsAsync));
        _subscriptions.Add(events.Subscribe<CodeIndexProgress>(OnIndexAsync));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
    }

    /// <summary>
    /// Fires each trigger once for every enabled workspace whose state already calls for it, as if its event had just happened: used when the
    /// owner starts the team, so a workspace indexed before then is mapped and its drift repaired at once. Returns how many tasks were queued.
    /// </summary>
    public async Task<int> FireForCurrentStateAsync(CancellationToken ct)
    {
        var queued = 0;
        foreach (var workspace in (await workspaces.ListAsync(ct)).Where(workspace => workspace.Enabled))
        {
            if (workspace.LastIndexedUtc is not null && await state.FlowCountAsync(workspace.Id, ct) == 0)
            {
                queued += await FireAsync(BuiltInTriggerKinds.IndexCompleted, workspace.Name, ct);
            }

            queued += await FireRepairsAsync(workspace, ct);
        }

        return queued;
    }

    private async ValueTask OnRepairsAsync(MemoryRepairsChanged change)
    {
        if (change.Open <= 0)
        {
            return;
        }

        var workspace = await FindAsync(change.WorkspaceId, CancellationToken.None);
        if (workspace is not null)
        {
            await FireRepairsAsync(workspace, CancellationToken.None);
        }
    }

    private async ValueTask OnIndexAsync(CodeIndexProgress progress)
    {
        if (progress.Phase != CodeIndexPhase.Completed)
        {
            return;
        }

        var workspace = await FindAsync(progress.WorkspaceId, CancellationToken.None);
        if (workspace is null || await state.FlowCountAsync(workspace.Id, CancellationToken.None) > 0)
        {
            return;
        }

        await FireAsync(BuiltInTriggerKinds.IndexCompleted, workspace.Name, CancellationToken.None);
    }

    // Repairs are for agents only when the owner approved them (automatic mode) and some open items are not the owner's own.
    private async Task<int> FireRepairsAsync(Workspace workspace, CancellationToken ct) =>
        await state.HasRepairsForAgentsAsync(workspace.Id, ct) ? await FireAsync(BuiltInTriggerKinds.MemoryRepairs, workspace.Name, ct) : 0;

    private async Task<int> FireAsync(string kind, string workspace, CancellationToken ct)
    {
        if (!options.CanRun)
        {
            return 0;
        }

        try
        {
            var catalog = catalogs.Current;
            if (!catalog.IsValid || catalog.Agents.Count == 0)
            {
                return 0;
            }

            var targets = new List<BuiltInTriggerTarget>();
            foreach (var agent in await agents.ListAsync(ct))
            {
                if (agent.BuiltIn is not { Retired: false } info || catalog.Find(info.Id) is not { } manifest)
                {
                    continue;
                }

                targets.AddRange((manifest.Triggers ?? []).Select(trigger => new BuiltInTriggerTarget(agent.Id, agent.Name, agent.Settings.Enabled, agent.Settings.Workspaces, trigger)));
            }

            var now = time.GetUtcNow();
            var queued = 0;
            foreach (var task in BuiltInTriggerRules.Match(kind, workspace, targets, key => _lastQueued.TryGetValue(key, out var last) ? last : null, now))
            {
                var outcome = await queue.EnqueueAsync(task, ct);
                if (outcome.Accepted || outcome.Result == EnqueueResult.Duplicate)
                {
                    _lastQueued[BuiltInTriggerRules.CooldownKey(task.AgentId, kind, workspace)] = now;
                }

                if (outcome.Accepted)
                {
                    queued++;
                    logger.LogInformation("Trigger {Kind} in {Workspace} queued task #{Task} for a built-in agent", kind, workspace, outcome.Task?.Id);
                }
                else if (outcome.Result != EnqueueResult.Duplicate)
                {
                    logger.LogWarning("Trigger {Kind} in {Workspace} could not queue a task: {Message}", kind, workspace, outcome.Message);
                }
            }

            return queued;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Trigger {Kind} in {Workspace} failed", kind, workspace);
            return 0;
        }
    }

    private async Task<Workspace?> FindAsync(long workspaceId, CancellationToken ct) =>
        (await workspaces.ListAsync(ct)).FirstOrDefault(workspace => workspace.Id == workspaceId && workspace.Enabled);
}
