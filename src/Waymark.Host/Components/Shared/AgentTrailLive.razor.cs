using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;
namespace Waymark.Host.Components.Shared;

/// <summary>One task at the end of the trail that is queued or runs. It listens to its own steps and draws only itself.</summary>
public partial class AgentTrailLive : LiveComponentBase
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private AgentTask? _now;
    private string? _doing;
    private int _load;
    private bool _busy;

    [Parameter, EditorRequired]
    public AgentTask Task { get; set; } = default!;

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
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentTrailLive> Logger { get; set; } = default!;

    protected override void OnInitialized()
    {
        RefreshOn<AgentStepAdded>(step => step.TaskId == Task.Id ? LoadAsync() : System.Threading.Tasks.Task.CompletedTask);
        _ = CountAsync();
    }

    protected override Task OnParametersSetAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        if (Task.Status != AgentTaskStatus.Running)
        {
            return;
        }

        var load = ++_load;
        try
        {
            var doing = (await Admin.ListNowAsync(Cancel)).FirstOrDefault(now => now.TaskId == Task.Id);
            var task = await Admin.GetTaskAsync(Task.Id, Cancel);
            if (load == _load)
            {
                _doing = doing?.Intent ?? doing?.Tool;
                _now = task;
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "What the running task {TaskId} does could not be read", Task.Id);
        }
    }

    // While the model thinks no event arrives: the running time still moves, so the owner sees that the agent is at it.
    private async Task CountAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(Tick, Time);
            while (await timer.WaitForNextTickAsync(Cancel))
            {
                if (Task.Status == AgentTaskStatus.Running)
                {
                    await InvokeAsync(StateHasChanged);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The page was closed.
        }
    }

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
