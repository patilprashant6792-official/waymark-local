namespace Waymark.Host.Ui;

/// <summary>
/// The approvals bell of one browser tab (circuit): whether its tray is open, which request the details dialog shows, which requests
/// arrived since the tab opened (they become toasts) and what the owner decided in the last few seconds. Like <see cref="CallPanelState"/>,
/// it lives beside the pages, so a decision never depends on the page that is open. Plain C#, so it is tested without a browser.
/// </summary>
public sealed class ApprovalTrayState
{
    /// <summary>Toasts shown at once; more are counted on one button.</summary>
    public const int MaxToasts = 2;

    /// <summary>How long a decision made in the tray stays visible there.</summary>
    public static readonly TimeSpan OutcomeShownFor = TimeSpan.FromSeconds(5);

    private readonly HashSet<DecisionRef> _seen = [];
    private readonly List<DecisionRef> _toasts = [];
    private readonly List<DecisionOutcome> _outcomes = [];
    private bool _primed;

    /// <summary>Raised after anything changed. Raised on the caller's thread; subscribers marshal to their own context.</summary>
    public event Action? Changed;

    public bool TrayOpen { get; private set; }

    /// <summary>The request the details dialog shows, or null when it is closed.</summary>
    public DecisionRef? Details { get; private set; }

    /// <summary>
    /// Requests that arrived while this tab was open and the owner has not looked at yet, oldest first; not those the open page already shows.
    /// </summary>
    public IReadOnlyList<DecisionRef> Toasts => _toasts
        .Where(toast => toast != ShownInPage && !(CommandsShownInPage && toast.Kind == DecisionKind.Command))
        .ToList();

    public void OpenTray()
    {
        if (TrayOpen)
        {
            return;
        }

        TrayOpen = true;
        // One layer at a time: the tray replaces the details dialog, and everything a toast shows is in the tray now.
        Details = null;
        _toasts.Clear();
        Raise();
    }

    public void CloseTray()
    {
        if (!TrayOpen)
        {
            return;
        }

        TrayOpen = false;
        Raise();
    }

    public void ToggleTray()
    {
        if (TrayOpen)
        {
            CloseTray();
        }
        else
        {
            OpenTray();
        }
    }

    public void OpenDetails(DecisionRef request)
    {
        Details = request;
        TrayOpen = false;
        _toasts.Remove(request);
        Raise();
    }

    public void CloseDetails()
    {
        if (Details is null)
        {
            return;
        }

        Details = null;
        Raise();
    }

    /// <summary>Hides one toast; the request stays in the bell.</summary>
    public void Dismiss(DecisionRef request)
    {
        if (_toasts.Remove(request))
        {
            Raise();
        }
    }

    /// <summary>
    /// The request the open page already shows in full (the Console's approval card for the run that is open), or null. Its toast is not
    /// drawn, so it never covers the very card it repeats; it stays in the bell.
    /// </summary>
    public DecisionRef? ShownInPage { get; private set; }

    public void SetShownInPage(DecisionRef? request)
    {
        if (ShownInPage == request)
        {
            return;
        }

        ShownInPage = request;
        Raise();
    }

    /// <summary>
    /// True while the open page shows every held command with its own Approve and Deny (the Home line): command toasts are not drawn then, since
    /// they would only repeat the line. They stay in the bell, and app connection requests still pop up.
    /// </summary>
    public bool CommandsShownInPage { get; private set; }

    public void SetCommandsShownInPage(bool shown)
    {
        if (CommandsShownInPage == shown)
        {
            return;
        }

        CommandsShownInPage = shown;
        Raise();
    }

    /// <summary>
    /// Takes what waits now. The first call only remembers it, so opening or reloading a tab never floods it with toasts; later calls turn
    /// each request not seen before into a toast, unless the tray or its own details are open. Toasts of requests that no longer wait go.
    /// Returns true when the toasts changed.
    /// </summary>
    public bool Observe(IReadOnlyCollection<DecisionRef> waiting)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        var now = waiting.ToHashSet();
        var changed = false;
        if (!_primed)
        {
            _primed = true;
            _seen.UnionWith(now);
        }
        else
        {
            foreach (var request in waiting)
            {
                if (_seen.Add(request) && !TrayOpen && Details != request)
                {
                    _toasts.Add(request);
                    changed = true;
                }
            }
        }

        changed |= _toasts.RemoveAll(toast => !now.Contains(toast)) > 0;
        // Ids never come back, so what no longer waits is forgotten and the set stays as small as the list.
        _seen.IntersectWith(now);
        if (changed)
        {
            Raise();
        }

        return changed;
    }

    public void RecordOutcome(DecisionOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        _outcomes.RemoveAll(existing => existing.Ref == outcome.Ref);
        _outcomes.Add(outcome);
        _toasts.Remove(outcome.Ref);
        Raise();
    }

    /// <summary>Decisions of the last few seconds, newest first; older ones are dropped.</summary>
    public IReadOnlyList<DecisionOutcome> Outcomes(DateTimeOffset now)
    {
        _outcomes.RemoveAll(outcome => now - outcome.AtUtc >= OutcomeShownFor);
        return _outcomes.OrderByDescending(outcome => outcome.AtUtc).ToList();
    }

    /// <summary>The request <paramref name="delta"/> places from the open one in <paramref name="order"/>, or null when there is none.</summary>
    public DecisionRef? Neighbour(IReadOnlyList<DecisionRef> order, int delta)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (Details is not { } open)
        {
            return null;
        }

        var index = IndexOf(order, open);
        if (index < 0)
        {
            return null;
        }

        var target = index + delta;
        return target >= 0 && target < order.Count ? order[target] : null;
    }

    public void Move(IReadOnlyList<DecisionRef> order, int delta)
    {
        if (Neighbour(order, delta) is { } next)
        {
            OpenDetails(next);
        }
    }

    /// <summary>
    /// After the open request was decided: shows the one that took its place in <paramref name="order"/> (the list as it was before the
    /// decision), else the one before it, else closes the dialog.
    /// </summary>
    public void AdvanceAfterDecision(IReadOnlyList<DecisionRef> order, DecisionRef decided)
    {
        ArgumentNullException.ThrowIfNull(order);
        var index = IndexOf(order, decided);
        var rest = order.Where(request => request != decided).ToList();
        if (rest.Count == 0)
        {
            Details = null;
            Raise();
            return;
        }

        var next = index < 0 ? rest[0] : rest[Math.Min(index, rest.Count - 1)];
        OpenDetails(next);
    }

    private static int IndexOf(IReadOnlyList<DecisionRef> order, DecisionRef request)
    {
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] == request)
            {
                return i;
            }
        }

        return -1;
    }

    private void Raise() => Changed?.Invoke();
}
