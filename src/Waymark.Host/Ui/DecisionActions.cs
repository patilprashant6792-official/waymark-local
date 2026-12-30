using MudBlazor;
using Waymark.Core.Commands;
using Waymark.Host.Agents;
using Waymark.Host.Auth;

namespace Waymark.Host.Ui;

/// <summary>
/// Approving or denying from anywhere in the admin UI (the bell's rows and toasts, the Home line): records the decision, tells the tray, refreshes
/// the header. One browser tab's instance, beside <see cref="ApprovalTrayState"/>. Returns false when the request no longer waited or the decision
/// could not be recorded; the owner has been told either way.
/// </summary>
public sealed class DecisionActions(
    ICommandRuns runs,
    ApprovalService pairings,
    AgentApprovals agentCalls,
    AgentRequests agentRequests,
    ApprovalTrayState tray,
    ShellStatus status,
    ISnackbar snackbar,
    TimeProvider time,
    ILogger<DecisionActions> logger)
{
    /// <param name="request">What is decided.</param>
    /// <param name="title">How the request is named in the message ("Run tests").</param>
    /// <param name="approve">True to approve, false to deny.</param>
    /// <param name="announce">True to say what happened in a snackbar; the bell's tray shows the outcome in place instead.</param>
    public async Task<bool> DecideAsync(DecisionRef request, string title, bool approve, bool announce)
    {
        try
        {
            // The decision is the owner's and must not be lost because the page that made it was closed: no page token here.
            var done = request.Kind switch
            {
                DecisionKind.Command => await runs.DecideAsync(request.Id, approve, null, null, CancellationToken.None),
                DecisionKind.Agent => await agentCalls.DecideAsync(request.Id, approve, CancellationToken.None),

                // Only the details, which show everything, approve one; a row can deny it.
                DecisionKind.AgentRequest => !approve && await agentRequests.DenyAsync(request.Id, CancellationToken.None),
                _ => await pairings.DecideAsync(request.Id, approve, CancellationToken.None),
            };
            if (done)
            {
                tray.RecordOutcome(new DecisionOutcome(request, title, approve, time.GetUtcNow()));
                if (announce)
                {
                    snackbar.Add(OutcomeMessage(request.Kind, title, approve), approve ? Severity.Success : Severity.Normal);
                }
            }
            else
            {
                snackbar.Add("That request was no longer waiting.", Severity.Warning);
            }

            // The bus refreshes the status too; reading it now makes the request leave every list at once.
            await status.RefreshAsync(CancellationToken.None);
            return done;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The decision on {Kind} {Id} could not be recorded", request.Kind, request.Id);
            snackbar.Add("Your decision could not be recorded. Try again, or open the details.", Severity.Error);
            return false;
        }
    }

    /// <summary>What a decision did, in a sentence.</summary>
    public static string OutcomeMessage(DecisionKind kind, string title, bool approved) => kind switch
    {
        DecisionKind.Command => $"{title} {(approved ? "approved: it runs now" : "denied: Claude was told")}.",
        DecisionKind.Agent => $"{title} {(approved ? "approved: the agent goes on" : "denied: the agent was told")}.",
        DecisionKind.AgentRequest => $"{title} {(approved ? "approved: it is done" : "denied: Claude was told")}.",
        _ => $"App connection {(approved ? "approved" : "denied")}.",
    };
}
