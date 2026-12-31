using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>One task on top of the trail that is queued or runs.</summary>
public partial class AgentTrailLive : RunningTaskBase
{
    private bool _busy;
    [Parameter]
    public string? App { get; set; }

    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    [Parameter]
    public IReadOnlyDictionary<string, string> Clients { get; set; } = new Dictionary<string, string>();

    /// <summary>A call of it waits for the owner.</summary>
    [Parameter]
    public bool Waits { get; set; }

    /// <summary>Why it does not start, when something holds its agent back.</summary>
    [Parameter]
    public string? Held { get; set; }

    [Parameter]
    public EventCallback OnStopped { get; set; }

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;
    private async Task StopAsync()
    {
        _busy = true;
        try
        {
            var below = (await Admin.ListChildTasksAsync(Task.Id, Cancel)).Count(child => child.IsOpen);
            if (below > 0 && !await ConfirmDialogs.AskAsync(
                    Dialogs,
                    $"Stop {Task.AgentName}?",
                    below == 1 ? "The task it handed on is stopped with it." : $"The {below} tasks it handed on are stopped with it.",
                    "Stop",
                    destructive: true))
            {
                return;
            }

            var outcome = await Admin.CancelTaskAsync(Task.Id, Cancel);
            Snackbar.Add(AgentsView.CancelText(Task.Id, outcome), outcome.Cancelled ? Severity.Success : Severity.Info);
            await OnStopped.InvokeAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Task {TaskId} could not be stopped from the trail", Task.Id);
            Snackbar.Add("That did not work. The Live page has the details.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task OpenBellAsync()
    {
        try
        {
            await Js.InvokeVoidAsync("wmTrail.openBell", Cancel);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The bell could not be opened from the trail");
        }
    }
}
