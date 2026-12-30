using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Calls;
using Waymark.Core.Events;
using Waymark.Host.Connectors;

namespace Waymark.Host.Agents;

/// <summary>What became of a decision of the owner.</summary>
/// <param name="Problem">Why nothing was done, for the owner; the request still waits when <paramref name="StillWaits"/> says so.</param>
public sealed record AgentDecisionResult(bool Done, string? Problem = null, bool StillWaits = false);

/// <summary>
/// Creating and changing agents through the agents tool. A call is checked completely first; then it is carried out at once when the owner allows that,
/// or stored as one request that waits for them, whatever the number of agents. Nothing exists before the owner says yes, and approving makes the agents
/// with their first tasks in one write. A change to an agent always waits.
/// <para>
/// Decisions run one at a time, so two clicks, a cancelled request and its time running out cannot both win. What waits is kept in memory too, for the
/// pages that draw it; the database is what counts.
/// </para>
/// </summary>
public sealed partial class AgentRequests(
    IAgentStore agents,
    IAgentTaskStore tasks,
    IAgentRequestStore store,
    AgentPlanner planner,
    AgentCreationSettings settings,
    AgentAdminService admin,
    AgentDelegationService delegation,
    AgentWorkSignal signal,
    IAuditStore audit,
    IEventBus events,
    TimeProvider time,
    AgentOptions options,
    ILogger<AgentRequests> logger) : IDisposable
{
    // While waiting, the store is read again at least this often, in case an event was missed.
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _deciding = new(1, 1);
    private volatile IReadOnlyList<AgentRequest> _waiting = [];

    /// <summary>What waits for the owner now, the oldest first.</summary>
    public IReadOnlyList<AgentRequest> Waiting => _waiting;

    public DateTimeOffset ExpiresAt(AgentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.CreatedUtc + options.RequestTimeout;
    }

    /// <summary>The agents tool's create: one to five agents, each with a first task if it is given one.</summary>
    public async Task<string> CreateAsync(AgentToolCaller caller, IReadOnlyList<AgentSpec>? specs, int? waitSeconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        CheckAgentsRun();
        if (specs is not { Count: > 0 and <= AgentCreationRules.MaxSpecs } || specs.Any(spec => spec is null))
        {
            throw new ArgumentException($"Pass specs: 1 to {AgentCreationRules.MaxSpecs} agents to create, each with name, description, instructions and workspaces (or connector).");
        }

        var (maker, chain) = await MakerAsync(caller, ct).ConfigureAwait(false);
        var policy = await settings.GetAsync(ct).ConfigureAwait(false);
        var key = AgentCreationRules.KeyOf("create", specs);
        if (await SentAgainAsync(caller, maker, key, ct).ConfigureAwait(false) is { } before)
        {
            return Report(before, policy);
        }

        // Also the names the owner sees on requests that still wait: two cards of one name could not both be true.
        var promised = (await store.ListWaitingAsync(ct).ConfigureAwait(false))
            .Where(request => request.Kind == AgentRequestKind.Create)
            .SelectMany(request => request.Items.Select(item => item.Plan.Settings.Name))
            .ToList();
        var plans = new List<AgentPlan>();
        var errors = new List<string>();
        for (var index = 0; index < specs.Count; index++)
        {
            var spec = specs[index];
            var result = await planner.PlanCreateAsync(spec, policy, maker, caller.Grant, ct, promised).ConfigureAwait(false);
            var title = string.IsNullOrWhiteSpace(spec.Name) ? $"agent {index + 1}" : spec.Name.Trim();
            errors.AddRange(result.Errors.Select(error => specs.Count == 1 ? error : $"{title}: {error}"));
            if (result.Plan is { } plan)
            {
                plans.Add(plan);
                promised.Add(plan.Settings.Name);
            }
        }

        if (errors.Count > 0)
        {
            throw new ArgumentException("Nothing was created. " + string.Join(" ", errors.Distinct(StringComparer.Ordinal)));
        }

        if (plans.Where(plan => !plan.IsTemporary).GroupBy(plan => plan.Settings.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } twice)
        {
            throw new ArgumentException($"Nothing was created. Two of the agents are named '{twice.Key}'.");
        }

        if (plans.FirstOrDefault(plan => AgentCreationRules.ModeOf(policy, plan.IsTemporary) == AgentCreationMode.Off) is { } off)
        {
            throw new AgentRefusedException($"The owner does not let {(off.IsTemporary ? "temporary" : "permanent")} agents be created (Agents, What Claude may do). Use the agents there are: agents(action='list').");
        }

        await CheckLimitsAsync(caller, chain, plans, policy, ct).ConfigureAwait(false);
        var request = new NewAgentRequest(
            AgentRequestKind.Create, caller.ClientId, maker?.Id, chain?.TaskId, chain?.Depth ?? 0, key, plans);
        if (AgentCreationRules.MustAsk(policy, plans))
        {
            return await AskAsync(caller, request, waitSeconds, ct).ConfigureAwait(false);
        }

        await _deciding.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The same call twice at once: the first one made them while this one waited its turn.
            var made = await SentAgainAsync(caller, maker, key, ct).ConfigureAwait(false)
                ?? await MakeAsync(null, request, plans.Select((plan, index) => (index, plan)).ToList(), policy, caller.ClientId, ct).ConfigureAwait(false);
            return Report(made!, policy);
        }
        catch (AgentCreationException ex)
        {
            throw new AgentRefusedException("Nothing was created. " + ex.Message);
        }
        finally
        {
            _deciding.Release();
        }
    }

    /// <summary>The agents tool's update: asks the owner for a change to one agent.</summary>
    public async Task<string> UpdateAsync(AgentToolCaller caller, string? agentName, IReadOnlyList<AgentSpec>? specs, int? waitSeconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        CheckAgentsRun();
        if (string.IsNullOrWhiteSpace(agentName) || specs is not { Count: 1 } || specs[0] is not { } spec)
        {
            throw new ArgumentException("Name the agent (agent='<name>') and pass specs with one entry that holds only the fields to change.");
        }

        var (maker, chain) = await MakerAsync(caller, ct).ConfigureAwait(false);
        var policy = await settings.GetAsync(ct).ConfigureAwait(false);
        if (!policy.Edits)
        {
            throw new AgentRefusedException("The owner does not let agents be changed from here (Agents, What Claude may do). Tell the owner what you would change; they can do it on the agent's page.");
        }

        var target = await agents.GetByNameAsync(agentName.Trim(), ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"There is no agent named '{agentName.Trim()}'. agents(action='list') shows the ones you may use.");
        if (maker is not null && target.MadeByAgentId != maker.Id)
        {
            throw new AgentRefusedException($"You may change only agents you made yourself, and '{target.Name}' is not one of them.");
        }

        var planned = await planner.PlanUpdateAsync(target, spec, policy, maker, caller.Grant, ct).ConfigureAwait(false);
        if (planned.Plan is not { } plan)
        {
            throw new ArgumentException("Nothing was asked for. " + string.Join(" ", planned.Errors));
        }

        var request = new NewAgentRequest(
            AgentRequestKind.Update, caller.ClientId, maker?.Id, chain?.TaskId, chain?.Depth ?? 0, AgentCreationRules.KeyOf("update " + target.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), specs), [plan]);
        return await AskAsync(caller, request, waitSeconds, ct).ConfigureAwait(false);
    }

    public async Task<string> StatusAsync(AgentToolCaller caller, long requestId, int? waitSeconds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var request = await VisibleAsync(caller, requestId, ct).ConfigureAwait(false);
        return await FollowAsync(request, waitSeconds, ct).ConfigureAwait(false);
    }

    /// <summary>Whoever asked takes the request back while it still waits.</summary>
    public async Task<string> WithdrawAsync(AgentToolCaller caller, long requestId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var request = await VisibleAsync(caller, requestId, ct).ConfigureAwait(false);
        if (await EndAsync(request.Id, AgentRequestStatus.Withdrawn, null, caller.ClientId, ct).ConfigureAwait(false))
        {
            return $"Request {request.Id} was taken back; nothing was {(request.Kind == AgentRequestKind.Create ? "created" : "changed")}.";
        }

        var now = await store.GetAsync(request.Id, ct).ConfigureAwait(false) ?? request;
        return "It was already decided, so it could not be taken back. " + Report(now, await settings.GetAsync(ct).ConfigureAwait(false));
    }

    /// <summary>The owner says yes, to all agents of the request or to the ones at these positions.</summary>
    public async Task<AgentDecisionResult> ApproveAsync(long requestId, IReadOnlyCollection<int>? picked, CancellationToken ct)
    {
        await _deciding.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var request = await store.GetAsync(requestId, ct).ConfigureAwait(false);
            if (request is not { IsWaiting: true } || request.Items.Count == 0)
            {
                return new AgentDecisionResult(false, "This request no longer waits: it was decided, taken back or it ran out of time.");
            }

            if (ExpiresAt(request) <= time.GetUtcNow())
            {
                await EndLockedAsync(request.Id, AgentRequestStatus.Expired, null, "system", ct).ConfigureAwait(false);
                return new AgentDecisionResult(false, "This request ran out of time. Claude can ask again.");
            }

            if (await DeadAsync(request, ct).ConfigureAwait(false) is { } dead)
            {
                await EndLockedAsync(request.Id, dead.Status, dead.Reason, "system", ct).ConfigureAwait(false);
                return new AgentDecisionResult(false, dead.Owner);
            }

            var chosen = request.Items.Where(item => picked is null || picked.Contains(item.Position)).ToList();
            if (chosen.Count == 0)
            {
                return new AgentDecisionResult(false, "Pick at least one agent, or deny the request.", StillWaits: true);
            }

            var policy = await settings.GetAsync(ct).ConfigureAwait(false);
            if (SwitchedOff(request.Kind, chosen, policy) is { } off)
            {
                return new AgentDecisionResult(false, $"{off} switched off under What Claude may do. Switch that on first, or deny this request.", StillWaits: true);
            }

            var maker = request.MakerAgentId is { } makerId ? await agents.GetAsync(makerId, ct).ConfigureAwait(false) : null;
            var problems = new List<string>();
            foreach (var item in chosen)
            {
                problems.AddRange(await planner.RecheckAsync(item.Plan, maker, ct).ConfigureAwait(false));
            }

            if (problems.Count > 0)
            {
                return new AgentDecisionResult(false, string.Join(" ", problems), StillWaits: true);
            }

            if (request.Kind == AgentRequestKind.Update)
            {
                return await ChangeAsync(request, chosen[0].Plan, ct).ConfigureAwait(false);
            }

            try
            {
                return await MakeAsync(request.Id, null, [.. chosen.Select(item => (item.Position, item.Plan))], policy, AuthDefaults.AdminActor, ct).ConfigureAwait(false) is not null
                    ? new AgentDecisionResult(true)
                    : new AgentDecisionResult(false, "This request no longer waits.");
            }
            catch (AgentCreationException ex)
            {
                return new AgentDecisionResult(false, ex.Message, StillWaits: true);
            }
        }
        finally
        {
            _deciding.Release();
        }
    }

    public async Task<bool> DenyAsync(long requestId, CancellationToken ct) =>
        await EndAsync(requestId, AgentRequestStatus.Denied, null, AuthDefaults.AdminActor, ct).ConfigureAwait(false);

    /// <summary>
    /// Ends the requests whose time is over and those that could no longer be carried out, forgets old ones and brings the list the pages show up to
    /// date.
    /// </summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var id in await store.EndUnreadableAsync(now, ct).ConfigureAwait(false))
        {
            logger.LogWarning("Agent request {RequestId} cannot be read, so nobody could decide it; it is ended", id);
            await AuditAsync(AuditCategory.Approval, "agent.request.outdated", "system", $"request {id}: it cannot be read", AuditOutcome.Denied, "system").ConfigureAwait(false);
            await events.PublishAsync(new AgentRequestChanged(id, AgentRequestStatus.Outdated)).ConfigureAwait(false);
        }

        foreach (var request in await store.ListWaitingAsync(ct).ConfigureAwait(false))
        {
            if (ExpiresAt(request) <= now)
            {
                await EndAsync(request.Id, AgentRequestStatus.Expired, null, "system", ct).ConfigureAwait(false);
            }
            else if (await DeadAsync(request, ct).ConfigureAwait(false) is { } dead)
            {
                await EndAsync(request.Id, dead.Status, dead.Reason, "system", ct).ConfigureAwait(false);
            }
        }

        await store.PruneAsync(now - AgentCreationRules.KeepDecided, AgentWorker.StartOfDay(now), ct).ConfigureAwait(false);
        await ReloadAsync(ct).ConfigureAwait(false);
    }

    public void Dispose() => _deciding.Dispose();

    private async Task<string> AskAsync(AgentToolCaller caller, NewAgentRequest request, int? waitSeconds, CancellationToken ct)
    {
        AgentRequest waiting;
        await _deciding.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var open = await store.ListWaitingAsync(ct).ConfigureAwait(false);

            // A client that lost the answer sends the same call again: that is the same request, not a second one.
            var same = open.FirstOrDefault(other =>
                string.Equals(other.Key, request.Key, StringComparison.Ordinal) && string.Equals(other.RequestedBy, request.RequestedBy, StringComparison.Ordinal) && other.MakerAgentId == request.MakerAgentId);
            if (same is null && open.Count >= AgentCreationRules.MaxWaiting)
            {
                throw new AgentRefusedException($"{open.Count} requests already wait for the owner, the most there may be. Wait until some are decided.");
            }

            waiting = same ?? await store.AddAsync(request, time.GetUtcNow(), ct).ConfigureAwait(false);
            if (same is null)
            {
                await AuditAsync("agent.request.made", waiting, AuditOutcome.Ok, caller.ClientId).ConfigureAwait(false);
                await ChangedAsync(waiting.Id, AgentRequestStatus.Waiting, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _deciding.Release();
        }

        return await FollowAsync(waiting, waitSeconds, ct).ConfigureAwait(false);
    }

    private async Task<AgentRequest?> MakeAsync(
        long? requestId, NewAgentRequest? direct, IReadOnlyList<(int Position, AgentPlan Plan)> plans, AgentCreationPolicy policy, string actor, CancellationToken ct)
    {
        var creations = new List<AgentCreation>();
        foreach (var (position, plan) in plans)
        {
            creations.Add(new AgentCreation(position, plan, await planner.ConnectorToolsAsync(plan, ct).ConfigureAwait(false)));
        }

        var made = await store.CreateAgentsAsync(requestId, direct, creations, policy.MaxAlive, ConnectorAdminService.MaxAgents, time.GetUtcNow(), ct).ConfigureAwait(false);
        if (made is null)
        {
            await ReloadAsync(ct).ConfigureAwait(false);
            return null;
        }

        await AuditAsync(requestId is null ? "agent.request.auto" : "agent.request.approved", made, AuditOutcome.Ok, actor).ConfigureAwait(false);
        foreach (var item in made.Items.Where(item => item is { Picked: true, AgentId: not null }))
        {
            await AuditAsync(
                AuditCategory.Config, "agent.created", AgentRules.ClientIdOf(item.Plan.Settings.Name),
                $"{(item.Plan.IsTemporary ? "temporary" : "permanent")}, {item.Plan.Settings.Model}, request {made.Id}", AuditOutcome.Ok, made.RequestedBy).ConfigureAwait(false);
            await events.PublishAsync(new AgentsChanged(item.AgentId)).ConfigureAwait(false);
            if (item.TaskId is { } taskId)
            {
                await events.PublishAsync(new AgentTaskChanged(taskId, item.AgentId!.Value, AgentTaskStatus.Queued)).ConfigureAwait(false);
            }
        }

        await ChangedAsync(made.Id, made.Status, ct).ConfigureAwait(false);
        signal.Notify();
        return made;
    }

    // The change was checked against the agent as it is now (DeadAsync): it is never laid over something the owner did not see.
    private async Task<AgentDecisionResult> ChangeAsync(AgentRequest request, AgentPlan plan, CancellationToken ct)
    {
        if (plan.TargetId is not { } id || await agents.GetAsync(id, ct).ConfigureAwait(false) is not { } target)
        {
            return new AgentDecisionResult(false, "That agent no longer exists.");
        }

        var after = plan.Settings with { Name = target.Name, Enabled = target.Settings.Enabled, Limits = target.Settings.Limits, ApprovalMode = target.Settings.ApprovalMode };
        var saved = await admin.SaveAsync(target.Id, after, ct, target.UpdatedUtc, request.RequestedBy).ConfigureAwait(false);
        if (!saved.Saved)
        {
            return new AgentDecisionResult(false, string.Join(" ", saved.Errors), StillWaits: true);
        }

        await EndLockedAsync(request.Id, AgentRequestStatus.Approved, null, AuthDefaults.AdminActor, ct).ConfigureAwait(false);

        // Others asked for a change to the agent as it was: they go at once, not when the owner opens them.
        foreach (var other in await store.ListWaitingAsync(ct).ConfigureAwait(false))
        {
            if (await DeadAsync(other, ct).ConfigureAwait(false) is { } dead)
            {
                await EndLockedAsync(other.Id, dead.Status, dead.Reason, "system", ct).ConfigureAwait(false);
            }
        }

        return new AgentDecisionResult(true);
    }


    private async Task<bool> EndAsync(long id, AgentRequestStatus status, string? outcome, string actor, CancellationToken ct)
    {
        await _deciding.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await EndLockedAsync(id, status, outcome, actor, ct).ConfigureAwait(false);
        }
        finally
        {
            _deciding.Release();
        }
    }

    private async Task<bool> EndLockedAsync(long id, AgentRequestStatus status, string? outcome, string actor, CancellationToken ct)
    {
        if (!await store.EndAsync(id, status, outcome, time.GetUtcNow(), ct).ConfigureAwait(false))
        {
            await ReloadAsync(ct).ConfigureAwait(false);
            return false;
        }

        if (await store.GetAsync(id, ct).ConfigureAwait(false) is { } ended)
        {
            await AuditAsync("agent.request." + status.ToString().ToLowerInvariant(), ended, status == AgentRequestStatus.Approved ? AuditOutcome.Ok : AuditOutcome.Denied, actor).ConfigureAwait(false);
        }

        await ChangedAsync(id, status, ct).ConfigureAwait(false);
        return true;
    }

    private async Task ChangedAsync(long id, AgentRequestStatus status, CancellationToken ct)
    {
        _waiting = await store.ListWaitingAsync(ct).ConfigureAwait(false);
        await events.PublishAsync(new AgentRequestChanged(id, status)).ConfigureAwait(false);
        await events.PublishAsync(new AgentApprovalsChanged()).ConfigureAwait(false);
    }

    // Deleting an agent also takes away a request to change it, and a restart starts with an empty list.
    private async Task ReloadAsync(CancellationToken ct)
    {
        var before = _waiting;
        var now = await store.ListWaitingAsync(ct).ConfigureAwait(false);
        _waiting = now;
        if (!before.Select(request => request.Id).SequenceEqual(now.Select(request => request.Id)))
        {
            await events.PublishAsync(new AgentApprovalsChanged()).ConfigureAwait(false);
        }
    }

    private void CheckAgentsRun()
    {
        if (!options.CanRun)
        {
            throw new AgentRefusedException(options.McpAvailable
                ? "Agents are switched off in this Waymark (Waymark:Agents:Enabled), so a new one could not work."
                : "Agents do not run while Waymark serves over --stdio, so a new one could not work.");
        }
    }

    private async Task<(AgentDefinition? Maker, AgentCallChain? Chain)> MakerAsync(AgentToolCaller caller, CancellationToken ct)
    {
        var (maker, chain) = await delegation.ResolveAsync(caller, ct).ConfigureAwait(false);
        return maker is null || AgentCreationRules.MayMake(maker)
            ? (maker, chain)
            : throw new AgentRefusedException($"The owner does not let the agent '{maker.Name}' create or change agents. Do the work yourself, or say in your answer which agent would help.");
    }

    // Said before the owner is asked: an approval that then fails would waste their time.
    private async Task CheckLimitsAsync(AgentToolCaller caller, AgentCallChain? chain, List<AgentPlan> plans, AgentCreationPolicy policy, CancellationToken ct)
    {
        var adding = plans.Count(plan => plan.IsTemporary);
        var alive = (await agents.ListAsync(ct).ConfigureAwait(false)).Where(agent => agent.IsTemporary).ToList();
        if (adding > 0 && alive.Count + adding > policy.MaxAlive)
        {
            var there = alive.Count == 0 ? "none exists" : $"there are {string.Join(", ", alive.Select(agent => agent.Name))}";
            throw new AgentRefusedException($"The owner allows {policy.MaxAlive} temporary agents at once; {there}, and this would add {adding}. Give one of them the work, wait until one ends, or ask for fewer.");
        }

        var starting = plans.Count(plan => plan.Prompt is not null);
        if (starting == 0)
        {
            return;
        }

        if (chain is not null && chain.Depth + 1 > options.MaxDepth)
        {
            throw new AgentRefusedException($"Work is passed on at most {options.MaxDepth} levels deep, and this task is already at level {chain.Depth}. Do the work yourself.");
        }

        var (most, open) = chain is null
            ? (AgentDelegation.MaxOpenPerClient, await tasks.CountOpenAsync(caller.ClientId, null, ct).ConfigureAwait(false))
            : (AgentDelegation.MaxOpenPerTask, await tasks.CountOpenAsync(null, chain.TaskId, ct).ConfigureAwait(false));
        if (open + starting > most)
        {
            throw new AgentRefusedException($"You have {open} agent tasks queued or running, and {starting} more would pass the limit of {most}. Wait for some to finish first.");
        }
    }

    private async Task<AgentRequest> VisibleAsync(AgentToolCaller caller, long requestId, CancellationToken ct)
    {
        var request = requestId < 1 ? null : await store.GetAsync(requestId, ct).ConfigureAwait(false);

        // As with tasks: a client sees every client's request, an agent only its own, and it is not told whether another exists.
        return request is null || (caller.Grant is { } grant && request.MakerAgentId != grant.AgentId)
            ? throw new KeyNotFoundException($"There is no request {requestId} that you made. A decided one is kept for an hour, and one that made temporary agents goes with them. agents(action='list') shows the agents there are.")
            : request;
    }

    private async Task<string> FollowAsync(AgentRequest request, int? waitSeconds, CancellationToken ct)
    {
        var seconds = AgentDelegation.WaitSecondsOf(waitSeconds);
        if (request.IsWaiting && seconds > 0)
        {
            request = await WaitAsync(request, TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
        }

        return Report(request, await settings.GetAsync(ct).ConfigureAwait(false));
    }

    private async Task<AgentRequest> WaitAsync(AgentRequest request, TimeSpan wait, CancellationToken ct)
    {
        var changed = NewSignal();
        using var subscription = events.Subscribe<AgentRequestChanged>(change =>
        {
            if (change.RequestId == request.Id)
            {
                Volatile.Read(ref changed).TrySetResult();
            }

            return ValueTask.CompletedTask;
        });

        var started = time.GetTimestamp();
        while (true)
        {
            // Renewed before each read, so a change after the read always wakes the wait.
            var next = NewSignal();
            Volatile.Write(ref changed, next);
            if (await store.GetAsync(request.Id, ct).ConfigureAwait(false) is not { } latest)
            {
                // The agent to change was deleted, and the request with it.
                return request with { Status = AgentRequestStatus.Outdated };
            }

            var left = wait - time.GetElapsedTime(started);
            if (!latest.IsWaiting || left <= TimeSpan.Zero)
            {
                return latest;
            }

            await Task.WhenAny(next.Task, Task.Delay(left < PollInterval ? left : PollInterval, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    private string Report(AgentRequest request, AgentCreationPolicy policy)
    {
        // Home shows the work of the call: the first tasks of the agents it made.
        foreach (var taskId in request.Items.Select(item => item.TaskId).OfType<long>())
        {
            CallFacts.AddAgentTask(taskId);
        }

        return AgentRequestText.Report(request, ExpiresAt(request) - time.GetUtcNow(), policy);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task AuditAsync(string action, AgentRequest request, AuditOutcome outcome, string actor) =>
        AuditAsync(AuditCategory.Approval, action, request.RequestedBy, $"request {request.Id}: {AgentRequestText.Short(request)}", outcome, actor);

    private async Task AuditAsync(AuditCategory category, string action, string target, string args, AuditOutcome outcome, string actor)
    {
        try
        {
            await audit.AppendAsync(AuditEntries.Create(time, category, action, actor, target, outcome, args), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not write the audit row for {Action}", action);
        }
    }
}
