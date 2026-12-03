using Microsoft.AspNetCore.Components;
using Waymark.Core.Commands;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

public partial class ApprovalRow
{
    private bool _busy;
    private bool _approving;

    [Parameter, EditorRequired]
    public PendingDecision Item { get; set; } = default!;

    /// <summary>The clock of the view that shows the row, so every countdown on screen agrees.</summary>
    [Parameter, EditorRequired]
    public DateTimeOffset Now { get; set; }

    /// <summary>Drawn as a toast: a heading that says it is new, and a button that hides it.</summary>
    [Parameter]
    public bool Toast { get; set; }

    [Parameter]
    public EventCallback OnDismiss { get; set; }

    [Inject]
    private ApprovalTrayState Tray { get; set; } = default!;

    [Inject]
    private DecisionActions Decisions { get; set; } = default!;

    private bool IsCommand => Item.Ref.Kind == DecisionKind.Command;

    private string ReviewLabel => Item.Run?.Tier == CommandTier.Shell ? "Review script" : "Review";

    private string AriaLabel => IsCommand ? $"Claude wants to run {Item.Title}" : "An app wants to connect";

    private void OpenDetails() => Tray.OpenDetails(Item.Ref);

    private async Task DecideAsync(bool approve)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _approving = approve;
        try
        {
            // A toast leaves at once, so it says what happened; the tray shows the outcome in place of the row.
            await Decisions.DecideAsync(Item.Ref, Item.Title, approve, announce: Toast);
        }
        finally
        {
            _busy = false;
        }
    }
}
