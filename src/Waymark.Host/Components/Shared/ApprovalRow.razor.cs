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

    private string ReviewLabel => Item.Run?.Tier == CommandTier.Shell ? "Review script" : "Review";

    private string AriaLabel => Item.Ref.Kind switch
    {
        DecisionKind.Command => $"Claude wants to run {Item.Title}",
        DecisionKind.Agent => $"Agent {Item.AgentCall?.Request.AgentName} wants to call {Item.Title}",
        DecisionKind.AgentRequest => $"{Item.Where} asks: {Item.Title}",
        _ => "An app wants to connect",
    };

    private string ToastHead => Item.Ref.Kind switch
    {
        DecisionKind.Command => "Claude wants to run",
        DecisionKind.Agent => Item.AgentCall?.Request.Label is { } app ? $"An agent wants to change something in {app.App}" : "An agent wants to change files",
        DecisionKind.AgentRequest => $"{Item.Where} asks for agents",
        _ => "An app wants to connect",
    };

    private string KindIcon => Item.Ref.Kind switch
    {
        DecisionKind.Command => MudBlazor.Icons.Material.Outlined.Terminal,
        DecisionKind.Agent or DecisionKind.AgentRequest => MudBlazor.Icons.Material.Outlined.SmartToy,
        _ => MudBlazor.Icons.Material.Outlined.Link,
    };

    private void OpenDetails() => Tray.OpenDetails(Item.Ref);

    private void CloseTray() => Tray.CloseTray();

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
