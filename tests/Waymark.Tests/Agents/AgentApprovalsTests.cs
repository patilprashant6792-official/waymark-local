using Microsoft.Extensions.Logging.Abstractions;
using Waymark.Core.Agents;
using Waymark.Core.Audit;
using Waymark.Core.Events;
using Waymark.Host.Agents;
using Waymark.Tests.Support;

namespace Waymark.Tests.Agents;

public sealed class AgentApprovalsTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly FakeAuditStore _audit = new();
    private readonly EventBus _events = new(NullLogger<EventBus>.Instance);

    private static AgentApprovalRequest Request => new(7, 1, "memory-curator", "file_write", "{}", "Shop");

    private AgentApprovals Approvals(TimeSpan? timeout = null) =>
        new(_events, _audit, TimeProvider.System, AgentOptions.Defaults() with { ApprovalTimeout = timeout ?? TimeSpan.FromMinutes(5) }, NullLogger<AgentApprovals>.Instance);

    private static async Task<PendingAgentApproval> WaitForPendingAsync(AgentApprovals approvals, CancellationToken ct)
    {
        while (approvals.List().Count == 0)
        {
            await Task.Delay(5, ct);
        }

        return approvals.List()[0];
    }

    [Fact]
    public async Task AnApprovedCallReturnsApprovedAndIsAudited()
    {
        var approvals = Approvals();
        var changes = 0;
        using var subscription = _events.Subscribe<AgentApprovalsChanged>(_ => { Interlocked.Increment(ref changes); return ValueTask.CompletedTask; });

        var waiting = approvals.RequestAsync(Request, _ct);
        var pending = await WaitForPendingAsync(approvals, _ct);
        Assert.Equal(Request, pending.Request);
        Assert.True(await approvals.DecideAsync(pending.Id, true, _ct));

        Assert.Equal(AgentApprovalDecision.Approved, await waiting);
        Assert.Empty(approvals.List());
        Assert.Equal(2, changes);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("agent.call.approved", "agent:memory-curator", AuditOutcome.Ok), (entry.Action, entry.Target, entry.Outcome));
    }

    [Fact]
    public async Task ADeniedCallReturnsDenied()
    {
        var approvals = Approvals();

        var waiting = approvals.RequestAsync(Request, _ct);
        var pending = await WaitForPendingAsync(approvals, _ct);
        await approvals.DecideAsync(pending.Id, false, _ct);

        Assert.Equal(AgentApprovalDecision.Denied, await waiting);
        Assert.Equal("agent.call.denied", Assert.Single(_audit.Entries).Action);
    }

    [Fact]
    public async Task AnUndecidedCallTimesOut()
    {
        var approvals = Approvals(TimeSpan.FromMilliseconds(50));

        Assert.Equal(AgentApprovalDecision.TimedOut, await approvals.RequestAsync(Request, _ct));
        Assert.Empty(approvals.List());
        Assert.Equal("agent.call.expired", Assert.Single(_audit.Entries).Action);
    }

    [Fact]
    public async Task ATaskThatEndsWithdrawsItsCall()
    {
        var approvals = Approvals();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_ct);

        var waiting = approvals.RequestAsync(Request, cancel.Token);
        var pending = await WaitForPendingAsync(approvals, _ct);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Empty(approvals.List());
        Assert.False(await approvals.DecideAsync(pending.Id, true, _ct));
    }

    [Fact]
    public async Task AnUnknownCallCannotBeDecided() => Assert.False(await Approvals().DecideAsync(42, true, _ct));
}
