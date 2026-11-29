using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Commands;
using Waymark.Host.Auth;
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
    private ICommandRuns Runs { get; set; } = default!;

    [Inject]
    private ApprovalService Pairings { get; set; } = default!;

    [Inject]
    private ApprovalTrayState Tray { get; set; } = default!;

    [Inject]
    private ShellStatus Status { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<ApprovalRow> Logger { get; set; } = default!;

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
            var done = IsCommand
                ? await Runs.DecideAsync(Item.Ref.Id, approve, null, null, CancellationToken.None)
                : await Pairings.DecideAsync(Item.Ref.Id, approve, CancellationToken.None);
            if (done)
            {
                Tray.RecordOutcome(new DecisionOutcome(Item.Ref, Item.Title, approve, Time.GetUtcNow()));
                // A toast leaves at once, so it says what happened; the tray shows the outcome in place of the row.
                if (Toast)
                {
                    Snackbar.Add(
                        IsCommand
                            ? $"{Item.Title} {(approve ? "approved: it runs now" : "denied: Claude was told")}."
                            : $"App connection {(approve ? "approved" : "denied")}.",
                        approve ? Severity.Success : Severity.Normal);
                }
            }
            else
            {
                Snackbar.Add("That request was no longer waiting.", Severity.Warning);
            }

            // The bus refreshes the status too; reading it now makes the row leave at once.
            await Status.RefreshAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogError(ex, "The decision on {Kind} {Id} could not be recorded", Item.Ref.Kind, Item.Ref.Id);
            Snackbar.Add("Your decision could not be recorded. Try again, or open the details.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }
}
