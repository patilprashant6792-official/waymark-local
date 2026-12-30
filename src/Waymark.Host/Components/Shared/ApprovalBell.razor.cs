using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The header's approvals bell and its tray. It is also the one place that tells <see cref="ApprovalTrayState"/> what waits, so new
/// requests become toasts no matter which page is open. A link with <c>approvals=open</c> in its query (the desktop notice uses one) opens
/// the tray. Esc closes the tray from waymark.js, wherever focus is, so two handlers never race to toggle it.
/// </summary>
public partial class ApprovalBell
{
    private const string OpenQuery = Waymark.Host.Notifications.ApprovalNoticeText.OpenTrayQuery;

    private ElementReference _trayElement;
    private IReadOnlyList<DecisionOutcome> _outcomes = [];
    private bool _wasOpen;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ILogger<ApprovalBell> Logger { get; set; } = default!;

    protected override bool Ticking => Items.Count > 0 || Tray.TrayOpen;

    // A request decided here stays out of the list until the status catches up, so it cannot be decided twice.
    private IReadOnlyList<PendingDecision> Shown =>
        _outcomes.Count == 0 ? Items : Items.Where(item => _outcomes.All(outcome => outcome.Ref != item.Ref)).ToList();

    private bool Urgent => Items.Any(item => item.IsUrgent(Now));

    private string BellClass => Items.Count == 0 ? string.Empty : Urgent ? "urgent" : "waiting";

    private string BellLabel => Items.Count switch
    {
        0 => "Approvals: nothing is waiting",
        1 => "Approvals: 1 request is waiting for your decision",
        var n => $"Approvals: {n} requests are waiting for your decision"
    };

    protected override void OnInitialized()
    {
        base.OnInitialized();
        Navigation.LocationChanged += OnLocationChanged;
        if (AsksToOpen(Navigation.Uri))
        {
            Tray.OpenTray();
        }

        _wasOpen = Tray.TrayOpen;
    }

    protected override void OnSnapshot()
    {
        _outcomes = Tray.Outcomes(Now);
        // Until the first read there is nothing to compare with, and an empty list would make every request a "new" one.
        if (Status.Loaded)
        {
            Tray.Observe(Items.Select(item => item.Ref).ToList());
        }
    }

    // Keyboard users land in the tray when it opens.
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var open = Tray.TrayOpen;
        var opened = open && !_wasOpen;
        _wasOpen = open;
        if (!opened)
        {
            return;
        }

        try
        {
            await _trayElement.FocusAsync();
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The approvals tray could not take focus");
        }
    }

    // Going to another page closes the tray, unless the link asks for it.
    private void OnLocationChanged(object? sender, LocationChangedEventArgs e)
    {
        var open = AsksToOpen(e.Location);
        try
        {
            _ = InvokeAsync(() =>
            {
                if (open)
                {
                    Tray.OpenTray();
                }
                else
                {
                    Tray.CloseTray();
                }
            });
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
    }

    private static bool AsksToOpen(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && parsed.Query.TrimStart('?').Split('&').Contains(OpenQuery, StringComparer.OrdinalIgnoreCase);

    private static string OutcomeText(DecisionOutcome outcome) => (outcome.Ref.Kind, outcome.Approved) switch
    {
        (DecisionKind.Command, true) => $"✓ {outcome.Title} approved · it runs now",
        (DecisionKind.Command, false) => $"{outcome.Title} denied · Claude was told",
        (DecisionKind.Agent, true) => $"✓ {outcome.Title} approved · the agent goes on",
        (DecisionKind.Agent, false) => $"{outcome.Title} denied · the agent was told",
        (DecisionKind.AgentRequest, true) => $"✓ {outcome.Title} approved · it is done",
        (DecisionKind.AgentRequest, false) => $"{outcome.Title} denied · Claude was told",
        (DecisionKind.Pairing, true) => "✓ App connection approved",
        _ => "App connection denied"
    };

    public override void Dispose()
    {
        Navigation.LocationChanged -= OnLocationChanged;
        base.Dispose();
    }
}
