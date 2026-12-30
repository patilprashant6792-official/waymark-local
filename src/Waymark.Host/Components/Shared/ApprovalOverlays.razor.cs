using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

public partial class ApprovalOverlays
{
    private ElementReference _dialog;
    private DecisionRef? _shownDetails;
    private bool _deciding;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private ILogger<ApprovalOverlays> Logger { get; set; } = default!;

    protected override bool Ticking => Tray.Details is not null || Tray.Toasts.Count > 0;

    private IReadOnlyList<DecisionRef> Order => Items.Select(item => item.Ref).ToList();

    // Newest first, and only those that still wait.
    private IReadOnlyList<PendingDecision> ToastItems
    {
        get
        {
            var toasts = Tray.Toasts;
            return toasts.Count == 0
                ? []
                : toasts.Reverse().Select(request => Items.FirstOrDefault(item => item.Ref == request)).OfType<PendingDecision>().ToList();
        }
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        Navigation.LocationChanged += OnLocationChanged;
    }

    // Keyboard users land in the dialog when it opens or shows another request.
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var details = Tray.Details;
        var changed = details is not null && details != _shownDetails;
        _shownDetails = details;
        if (!changed)
        {
            return;
        }

        try
        {
            await _dialog.FocusAsync();
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The approval details could not take focus");
        }
    }

    private void OnKey(KeyboardEventArgs e)
    {
        if (e.Key == "Escape")
        {
            Tray.CloseDetails();
        }
    }

    private async Task OnDecidedAsync(PendingDecision decided, bool approved)
    {
        // The order as it was before the decision, so the next request takes the decided one's place.
        var order = Order;
        Tray.RecordOutcome(new DecisionOutcome(decided.Ref, decided.Title, approved, Time.GetUtcNow()));
        Snackbar.Add(DecisionActions.OutcomeMessage(decided.Ref.Kind, decided.Title, approved), approved ? Severity.Success : Severity.Normal);
        Tray.AdvanceAfterDecision(order, decided.Ref);
        await Status.RefreshAsync(CancellationToken.None);
    }

    // An agent's call has no card of its own: it is decided here, in the agent approvals, and reported like the others.
    private async Task DecideAgentCallAsync(PendingDecision decided, bool approved)
    {
        if (_deciding)
        {
            return;
        }

        _deciding = true;
        try
        {
            if (await AgentCalls.DecideAsync(decided.Ref.Id, approved, CancellationToken.None))
            {
                await OnDecidedAsync(decided, approved);
            }
            else
            {
                Snackbar.Add("That call no longer waits: it was decided, timed out, or its task ended.", Severity.Info);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(ex, "The decision on agent call {Id} could not be recorded", decided.Ref.Id);
            Snackbar.Add("Your decision could not be recorded. Try again.", Severity.Error);
        }
        finally
        {
            _deciding = false;
        }
    }

    private string PositionText(DecisionRef open)
    {
        var order = Order;
        var index = order.ToList().IndexOf(open);
        return index < 0
            ? "No longer waiting"
            : string.Create(CultureInfo.InvariantCulture, $"{index + 1} of {order.Count} waiting");
    }

    private static string DialogLabel(PendingDecision? current) => current switch
    {
        null => "Request details",
        { Ref.Kind: DecisionKind.Command } => $"Claude wants to run {current.Title}",
        { Ref.Kind: DecisionKind.Agent } => $"An agent wants to call {current.Title}",
        { Ref.Kind: DecisionKind.AgentRequest } => $"{current.Where} asks: {current.Title}",
        _ => "An app wants to connect"
    };

    // The details belong to the page they were opened over; going elsewhere closes them.
    private void OnLocationChanged(object? sender, LocationChangedEventArgs e)
    {
        try
        {
            _ = InvokeAsync(Tray.CloseDetails);
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
    }

    public override void Dispose()
    {
        Navigation.LocationChanged -= OnLocationChanged;
        base.Dispose();
    }
}
