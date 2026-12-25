using Microsoft.AspNetCore.Components;
using Waymark.Core.Events;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// Base for pages that update live. Event subscriptions are released and in-flight work is cancelled when the
/// circuit goes away, so a closed browser tab never leaves handlers behind.
/// </summary>
public abstract class LiveComponentBase : ComponentBase, IDisposable
{
    private readonly List<IDisposable> _subscriptions = [];
    private readonly CancellationTokenSource _cancellation = new();
    private readonly CancellationToken _cancel;

    protected LiveComponentBase() => _cancel = _cancellation.Token;

    [Inject]
    protected IEventBus Events { get; set; } = default!;

    /// <summary>
    /// Cancelled when the component is disposed; pass it to every awaited call. Kept from the start, because a load still under way may ask for it
    /// after the component is gone, when its source would throw.
    /// </summary>
    protected CancellationToken Cancel => _cancel;

    /// <summary>Runs the reload and re-renders whenever the event is published.</summary>
    protected void RefreshOn<TEvent>(Func<Task> reload)
    {
        ArgumentNullException.ThrowIfNull(reload);
        RefreshOn<TEvent>(_ => reload());
    }

    /// <summary>Like <see cref="RefreshOn{TEvent}(Func{Task})"/>, but the handler receives the event.</summary>
    protected void RefreshOn<TEvent>(Func<TEvent, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _subscriptions.Add(Events.Subscribe<TEvent>(async message =>
        {
            try
            {
                await InvokeAsync(async () =>
                {
                    await handler(message);
                    StateHasChanged();
                });
            }
            catch (ObjectDisposedException)
            {
                // The circuit ended while the event was in flight.
            }
        }));
    }

    public virtual void Dispose()
    {
        _cancellation.Cancel();
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _cancellation.Dispose();
        GC.SuppressFinalize(this);
    }
}
