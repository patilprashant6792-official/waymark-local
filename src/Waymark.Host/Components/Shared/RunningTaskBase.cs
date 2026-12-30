using Microsoft.AspNetCore.Components;
using Waymark.Core.Agents;
using Waymark.Host.Agents;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// A task that may be under way. It listens to its own steps and draws only itself, and once a second while it runs: a model that thinks sends no event,
/// and the running time says that the agent is at it.
/// </summary>
public abstract class RunningTaskBase : LiveComponentBase
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private AgentTask? _now;
    private int _load;

    [Parameter, EditorRequired]
    public AgentTask Task { get; set; } = default!;

    [Inject]
    protected AgentAdminService Admin { get; set; } = default!;

    [Inject]
    protected TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILoggerFactory Loggers { get; set; } = default!;

    protected ILogger Logger => field ??= Loggers.CreateLogger(GetType());

    protected bool Running => Task.Status == AgentTaskStatus.Running;

    /// <summary>What it does now, in its own words, or the tool it calls.</summary>
    protected string Doing { get; private set; } = Beginning;

    /// <summary>The task with the calls it made so far.</summary>
    protected AgentTask SoFar => _now?.Id == Task.Id ? _now : Task;

    private const string Beginning = "Reading its task";

    protected override void OnInitialized()
    {
        RefreshOn<AgentStepAdded>(step => step.TaskId == Task.Id ? LoadAsync() : System.Threading.Tasks.Task.CompletedTask);
        _ = CountAsync();
    }

    protected override System.Threading.Tasks.Task OnParametersSetAsync() => LoadAsync();

    private async System.Threading.Tasks.Task LoadAsync()
    {
        if (!Running)
        {
            return;
        }

        var load = ++_load;
        var id = Task.Id;
        try
        {
            var doing = (await Admin.ListNowAsync(Cancel)).FirstOrDefault(now => now.TaskId == id);
            var task = await Admin.GetTaskAsync(id, Cancel);
            if (load == _load)
            {
                Doing = doing?.Intent ?? doing?.Tool ?? Beginning;
                _now = task;
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "What the running task {TaskId} does could not be read", id);
        }
    }

    private async System.Threading.Tasks.Task CountAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(Tick, Time);
            while (await timer.WaitForNextTickAsync(Cancel))
            {
                if (Running)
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
}
