using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Shared;

namespace Waymark.Host.Components.Pages;

/// <summary>One task: its facts, prompt, summary or reason it stopped, and the transcript, following a running task live.</summary>
public partial class AgentTaskDetail : LiveComponentBase
{
    private AgentTask? _task;
    private IReadOnlyList<StoredAgentStep> _steps = [];
    private IReadOnlyList<AgentTask> _children = [];
    private bool _loaded;
    private bool _busy;
    private string? _error;

    [Parameter]
    public long Id { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentTaskDetail> Logger { get; set; } = default!;

    protected override async Task OnInitializedAsync()
    {
        RefreshOn<AgentTaskChanged>(async change =>
        {
            if (change.TaskId == Id)
            {
                await LoadAsync();
            }
        });
        await LoadAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_loaded && _task?.Id != Id)
        {
            await LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            _task = await Admin.GetTaskAsync(Id, Cancel);
            _steps = _task is null ? [] : await Admin.ListStepsAsync(Id, Cancel);
            _children = _task is null ? [] : await Admin.ListChildTasksAsync(Id, Cancel);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Agent task {TaskId} could not be loaded", Id);
            _error = "The task could not be loaded.";
        }
        finally
        {
            _loaded = true;
        }
    }

    private async Task CancelAsync()
    {
        _busy = true;
        try
        {
            var cancelled = await Admin.CancelTaskAsync(Id, Cancel);
            Snackbar.Add(cancelled ? "The task is being cancelled." : "The task had already ended.", cancelled ? Severity.Success : Severity.Info);
            await LoadAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        finally
        {
            _busy = false;
        }
    }
}
