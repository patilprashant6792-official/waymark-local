using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The jobs of an agent, one of them open. What is half written in a job stays while another is looked at; it is dropped by Cancel, or once it is saved.
/// </summary>
public partial class AgentSettingsSchedule : LiveComponentBase
{
    private readonly Dictionary<long, AgentJobForm> _drafts = [];
    private AgentJobForm? _form;
    private IReadOnlyList<string> _errors = [];
    private long? _selected;
    private long? _prefilledFrom;
    private bool _busy;

    [Parameter, EditorRequired]
    public AgentDefinition Agent { get; set; } = default!;

    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    /// <summary>Everything that starts it, its jobs among them.</summary>
    [Parameter]
    public IReadOnlyList<AgentWake> Wakes { get; set; } = [];

    [Parameter]
    public IReadOnlyList<WmOption<string>> WorkspaceOptions { get; set; } = [];

    /// <summary>A finished task to make a job from.</summary>
    [Parameter]
    public long? FromTask { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentSettingsSchedule> Logger { get; set; } = default!;

    /// <summary>The job beside the list: the one picked, else the first.</summary>
    private AgentJob? Open => _form is not null ? null : Jobs.FirstOrDefault(job => job.Id == _selected) ?? (Jobs.Count > 0 ? Jobs[0] : null);

    protected override Task OnParametersSetAsync() => PrefillAsync();

    /// <summary>"Make it a job": once per task, a new job with that task's text and workspace.</summary>
    private async Task PrefillAsync()
    {
        if (FromTask is not { } taskId)
        {
            // Left behind: the same task opens the editor again when the owner comes back with it.
            _prefilledFrom = null;
            return;
        }

        if (_prefilledFrom == taskId || Agent.IsTemporary)
        {
            return;
        }

        _prefilledFrom = taskId;
        try
        {
            if (await Admin.GetTaskAsync(taskId, Cancel) is { } task && task.AgentId == Agent.Id)
            {
                NewJob();
                _form!.Prompt = task.Prompt;
                _form.Workspace = task.Workspace ?? _form.Workspace;
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Task {TaskId} could not be read to make a job", taskId);
        }
    }

    private AgentJobForm DraftOf(AgentJob job)
    {
        if (!_drafts.TryGetValue(job.Id, out var draft))
        {
            _drafts[job.Id] = draft = AgentJobForm.From(job);
        }

        // Its switch beside the list saves at once, so the draft follows it.
        draft.Enabled = job.Settings.Enabled;
        return draft;
    }

    private void Select(long id)
    {
        _errors = [];
        _form = null;
        _selected = id;
    }

    private void NewJob()
    {
        _errors = [];
        _form = new AgentJobForm { Name = Jobs.Count == 0 ? "daily-pass" : string.Empty };
    }

    private void Close()
    {
        if (_form is null && Open is { } job)
        {
            _drafts.Remove(job.Id);
        }

        _errors = [];
        _form = null;
    }

    private async Task SaveAsync(AgentJobForm form, bool runOnce)
    {
        var (settings, formErrors) = form.ToSettings();
        if (settings is null)
        {
            _errors = formErrors;
            return;
        }

        await ActAsync(async () =>
        {
            var result = await Admin.SaveJobAsync(Agent.Id, form.Id, settings, Cancel);
            if (result.Job is not { } job || !result.Saved)
            {
                _errors = result.Errors;
                return;
            }

            if (runOnce)
            {
                var outcome = await Admin.RunJobNowAsync(job.Id, Cancel);
                Snackbar.Add(outcome.Accepted ? $"Saved the job {job.Settings.Name} and queued it once now." : $"Saved the job {job.Settings.Name}. {outcome.Message}", outcome.Accepted ? Severity.Success : Severity.Warning);
            }
            else
            {
                Snackbar.Add($"Saved the job {job.Settings.Name}.", Severity.Success);
            }

            // What was saved is what the editor shows, also before the page has read the jobs again.
            _drafts[job.Id] = AgentJobForm.From(job);
            _form = null;
            _selected = job.Id;
        });
    }

    private Task SetEnabledAsync(AgentJob job, bool enabled) => ActAsync(() => Admin.SetJobEnabledAsync(job.Id, enabled, Cancel));

    private Task RunNowAsync(AgentJob job) => ActAsync(async () =>
    {
        var outcome = await Admin.RunJobNowAsync(job.Id, Cancel);
        Snackbar.Add(outcome.Message, outcome.Accepted ? Severity.Success : Severity.Warning);
    });

    private async Task DeleteAsync(AgentJob job)
    {
        var confirmed = await ConfirmDialogs.AskAsync(
            Dialogs,
            $"Delete the job {job.Settings.Name}?",
            "It stops queuing work. Tasks it already queued stay, with their transcripts.",
            "Delete",
            destructive: true);
        if (confirmed)
        {
            await ActAsync(async () =>
            {
                if (await Admin.DeleteJobAsync(job.Id, Cancel))
                {
                    _drafts.Remove(job.Id);
                    _selected = null;
                }
            });
        }
    }

    // Every job change is announced, and the page reloads the jobs then; nothing is loaded here.
    private async Task ActAsync(Func<Task> work)
    {
        _busy = true;
        _errors = [];
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A job action failed for agent {AgentId}", Agent.Id);
            _errors = ["That did not work. The Live page has the details."];
        }
        finally
        {
            _busy = false;
        }
    }
}
