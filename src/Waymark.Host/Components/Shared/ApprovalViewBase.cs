using Microsoft.AspNetCore.Components;
using Waymark.Core.Agents;
using Waymark.Core.Events;
using Waymark.Host.Agents;
using Waymark.Host.Ui;
using Waymark.Modules.Commands;
namespace Waymark.Host.Components.Shared;

/// <summary>
/// Base of the approvals bell and of its overlays (toasts and the details dialog). Both read the waiting requests from
/// <see cref="ShellStatus"/>, share the tab's <see cref="ApprovalTrayState"/>, redraw when either changes and tick once a second while a
/// countdown is on screen. They live in the layout, so they work the same on every page.
/// </summary>
public abstract class ApprovalViewBase : ComponentBase, IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    // The names of the clients that asked for agents, each looked up once: a client's name does not change while it is connected.
    private readonly Dictionary<string, string> _clients = new(StringComparer.Ordinal);
    private readonly HashSet<string> _lookedUp = new(StringComparer.Ordinal);
    private IDisposable? _agentCallsSubscription;

    [Inject]
    protected ShellStatus Status { get; set; } = default!;

    [Inject]
    protected ApprovalTrayState Tray { get; set; } = default!;

    [Inject]
    protected CommandsOptions CommandOptions { get; set; } = default!;

    [Inject]
    protected TimeProvider Time { get; set; } = default!;

    /// <summary>Background agents' calls that wait for the owner; they live in memory, so their changes come from the bus, not the status.</summary>
    [Inject]
    protected AgentApprovals AgentCalls { get; set; } = default!;

    /// <summary>Requests to create or change agents; a change of these comes from the bus as well.</summary>
    [Inject]
    protected AgentRequests AgentRequests { get; set; } = default!;

    [Inject]
    protected IEventBus Events { get; set; } = default!;

    [Inject]
    protected HomeFactsService Facts { get; set; } = default!;

    [Inject]
    protected ILogger<ApprovalViewBase> ViewLogger { get; set; } = default!;

    /// <summary>Cancelled when the component goes away.</summary>
    protected CancellationToken Cancel => _cancel.Token;

    /// <summary>The moment the last snapshot was taken; every countdown on screen reads it, so they agree.</summary>
    protected DateTimeOffset Now { get; private set; }

    /// <summary>What waits now, commands first, expired requests left out.</summary>
    protected IReadOnlyList<PendingDecision> Items { get; private set; } = [];

    /// <summary>True while this view shows a countdown, so it redraws every second.</summary>
    protected abstract bool Ticking { get; }

    protected override void OnInitialized()
    {
        Snapshot();
        Status.Changed += OnChanged;
        Tray.Changed += OnChanged;
        _agentCallsSubscription = Events.Subscribe<AgentApprovalsChanged>(_ =>
        {
            OnChanged();
            return ValueTask.CompletedTask;
        });
        _ = TickAsync();
    }

    /// <summary>Called after each snapshot, on the circuit's thread.</summary>
    protected virtual void OnSnapshot()
    {
    }

    /// <summary>Re-reads the waiting requests and the clock.</summary>
    protected void Snapshot()
    {
        Now = Time.GetUtcNow();
        Items = PendingDecisionList.Build(
            Status.WaitingCommands, Status.WaitingPairings, CommandOptions.ApprovalTimeout, Now, AgentCalls.List(),
            [.. AgentRequests.Waiting.Select(request => PendingDecisionList.FromAgentRequest(request, AgentRequests.ExpiresAt(request), _clients))]);
        OnSnapshot();
        var unnamed = AgentRequests.Waiting.Where(request => request.MakerAgentId is null && _lookedUp.Add(request.RequestedBy)).Select(request => request.RequestedBy).ToList();
        if (unnamed.Count > 0)
        {
            _ = NameAsync(unnamed);
        }
    }

    private async Task NameAsync(IReadOnlyList<string> clients)
    {
        try
        {
            foreach (var client in clients)
            {
                if (await Facts.ClientNameAsync(client, _cancel.Token) is var name && name != HomeFactsService.UnknownClient)
                {
                    await InvokeAsync(() => _clients[client] = name);
                }
            }

            OnChanged();
        }
        catch (OperationCanceledException)
        {
            // The component went away.
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
        catch (Exception ex)
        {
            // Without its name the client shows as an AI app, which is true too.
            ViewLogger.LogWarning(ex, "The names of clients that asked for agents could not be read");
        }
    }

    private void OnChanged()
    {
        try
        {
            _ = InvokeAsync(() =>
            {
                Snapshot();
                StateHasChanged();
            });
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended while the change was in flight.
        }
    }

    private async Task TickAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_cancel.Token))
            {
                if (!Ticking)
                {
                    continue;
                }

                await InvokeAsync(() =>
                {
                    Snapshot();
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // The component went away.
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
    }

    public virtual void Dispose()
    {
        Status.Changed -= OnChanged;
        Tray.Changed -= OnChanged;
        _agentCallsSubscription?.Dispose();
        _cancel.Cancel();
        _cancel.Dispose();
        GC.SuppressFinalize(this);
    }
}
