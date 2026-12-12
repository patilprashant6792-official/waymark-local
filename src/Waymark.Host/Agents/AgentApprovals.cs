using System.Collections.Concurrent;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Auth;
using Waymark.Core.Events;

namespace Waymark.Host.Agents;

public sealed record PendingAgentApproval(long Id, AgentApprovalRequest Request, DateTimeOffset RequestedUtc, DateTimeOffset ExpiresUtc);

/// <summary>
/// Agent calls that wait for the owner (agents set to Ask, Confirm tools only), kept in memory: a waiting call belongs to a running task, and a
/// task does not survive a restart. Undecided calls are refused after the timeout, as command approvals are. Every decision is audited.
/// </summary>
public sealed class AgentApprovals(IEventBus events, IAuditStore audit, TimeProvider time, AgentOptions options, ILogger<AgentApprovals> logger) : IAgentApprovalGate
{
    private readonly ConcurrentDictionary<long, Waiting> _waiting = new();
    private long _nextId;

    public int Count => _waiting.Count;

    public IReadOnlyList<PendingAgentApproval> List() =>
        [.. _waiting.Values.Select(waiting => waiting.Pending).OrderBy(pending => pending.Id)];

    public async Task<AgentApprovalDecision> RequestAsync(AgentApprovalRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        var pending = new PendingAgentApproval(Interlocked.Increment(ref _nextId), request, now, now + options.ApprovalTimeout);
        var waiting = new Waiting(pending, new TaskCompletionSource<AgentApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously));
        _waiting[pending.Id] = waiting;
        await events.PublishAsync(new AgentApprovalsChanged()).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.ApprovalTimeout);
            try
            {
                return await waiting.Decision.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await AuditAsync(pending, "agent.call.expired", AuditOutcome.Denied, "system").ConfigureAwait(false);
                return AgentApprovalDecision.TimedOut;
            }
        }
        finally
        {
            _waiting.TryRemove(pending.Id, out _);
            await events.PublishAsync(new AgentApprovalsChanged()).ConfigureAwait(false);
        }
    }

    /// <summary>False when the call no longer waits (decided, expired, or its task ended).</summary>
    public async Task<bool> DecideAsync(long id, bool approve, CancellationToken ct)
    {
        if (!_waiting.TryGetValue(id, out var waiting))
        {
            return false;
        }

        if (!waiting.Decision.TrySetResult(approve ? AgentApprovalDecision.Approved : AgentApprovalDecision.Denied))
        {
            return false;
        }

        await AuditAsync(waiting.Pending, approve ? "agent.call.approved" : "agent.call.denied", approve ? AuditOutcome.Ok : AuditOutcome.Denied, AuthDefaults.AdminActor).ConfigureAwait(false);
        return true;
    }

    private async Task AuditAsync(PendingAgentApproval pending, string action, AuditOutcome outcome, string actor)
    {
        try
        {
            await audit.AppendAsync(
                AuditEntries.Create(time, AuditCategory.Approval, action, actor, AgentRules.ClientIdOf(pending.Request.AgentName), outcome, pending.Request.Tool),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not write the audit row for an agent approval");
        }
    }

    private sealed record Waiting(PendingAgentApproval Pending, TaskCompletionSource<AgentApprovalDecision> Decision);
}
