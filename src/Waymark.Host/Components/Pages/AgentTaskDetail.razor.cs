using Microsoft.AspNetCore.Components;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Components.Patterns;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// One task: how it ended and the one thing to do next, the calls it waits on, where it sits in its chain (who started it, the task above, the
/// work it handed on), its facts and prompt, and the transcript with each call and its result on one line. A running task is followed live.
/// </summary>
public partial class AgentTaskDetail : LiveComponentBase
{
    private AgentTask? _task;
    private AgentDefinition? _agent;
    private AgentTaskChain? _chain;
    private IReadOnlyList<TranscriptRow> _rows = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private IReadOnlyList<Waymark.Core.Workspaces.Workspace> _workspaces = [];
    private readonly HashSet<int> _open = [];
    private TranscriptFilter _show = TranscriptFilter.All;
    private bool _loaded;
    private bool _busy;
    private string? _error;

    [Parameter]
    public long Id { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private AgentRuns Runs { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private NavigationManager Nav { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentTaskDetail> Logger { get; set; } = default!;

    private static IReadOnlyList<WmOption<TranscriptFilter>> TranscriptOptions { get; } =
    [
        new(TranscriptFilter.All, "All"),
        new(TranscriptFilter.Said, "What it said"),
        new(TranscriptFilter.Calls, "Calls"),
        new(TranscriptFilter.Errors, "Errors"),
    ];

    private PageFrame.PageBack BackLink => _task is { } task
        ? new PageFrame.PageBack(AgentSections.Runs.Href(task.AgentId), task.AgentName)
        : new PageFrame.PageBack("agents", "Agents");

    private IReadOnlyList<PendingAgentApproval> CallsWaiting => [.. _approvals.Where(pending => pending.Request.TaskId == Id)];

    protected override async Task OnInitializedAsync()
    {
        RefreshOn<AgentTaskChanged>(async change =>
        {
            // This task, a task above or below it: the chain and the outcome may have moved.
            if (change.TaskId == Id || (_chain is { } chain && (chain.Above.Any(task => task.Id == change.TaskId) || chain.Below.Any(task => task.Id == change.TaskId) || change.AgentId == chain.Task.AgentId)))
            {
                await LoadAsync();
            }
        });
        RefreshOn<AgentApprovalsChanged>(() =>
        {
            _approvals = Admin.PendingApprovals;
            return Task.CompletedTask;
        });
        await LoadAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_loaded && _task?.Id != Id)
        {
            _open.Clear();
            await LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            _task = await Admin.GetTaskAsync(Id, Cancel);
            if (_task is { } task)
            {
                _agent = await Admin.GetAsync(task.AgentId, Cancel);
                _workspaces = await Admin.WorkspacesAsync(Cancel);
                _chain = await Admin.ChainAsync(Id, Cancel);
                _rows = AgentsView.Transcript(await Admin.ListStepsAsync(Id, Cancel));
            }
            else
            {
                _agent = null;
                _chain = null;
                _rows = [];
            }

            _approvals = Admin.PendingApprovals;
            _error = null;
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

    /// <summary>The page of the task's workspace, where Waymark agents are allowed in; the workspace list when it is gone or none was named.</summary>
    private string WorkspaceHref(AgentTask task) =>
        task.Workspace is { } name && _workspaces.FirstOrDefault(workspace => string.Equals(workspace.Name, name, StringComparison.OrdinalIgnoreCase)) is { } found
            ? $"{WorkspaceSections.Overview.Href(found.Id)}#ov-agents"
            : "workspaces";

    private void Toggle(int index)
    {
        if (!_open.Remove(index))
        {
            _open.Add(index);
        }
    }

    /// <summary>Another filter numbers the rows again, so what was open closes.</summary>
    private void SetShow(TranscriptFilter show)
    {
        _show = show;
        _open.Clear();
    }

    private async Task CancelAsync()
    {
        var below = _chain?.Below.Count(task => task.IsOpen) ?? 0;
        if (below > 0 && !await ConfirmDialogs.AskAsync(
                Dialogs,
                $"Cancel task #{Id}?",
                below == 1 ? "The task it handed on is cancelled with it." : $"The {below} tasks it handed on are cancelled with it.",
                "Cancel the task",
                destructive: true))
        {
            return;
        }

        await ActAsync(async () =>
        {
            var outcome = await Admin.CancelTaskAsync(Id, Cancel);
            Snackbar.Add(AgentsView.CancelText(Id, outcome), outcome.Cancelled ? Severity.Success : Severity.Info);
        });
    }

    /// <summary>A built-in agent's limits and tools are Waymark's: the fix is the owner's own copy, opened on its Tools tab.</summary>
    private async Task DuplicateAgentAsync()
    {
        if (_task is not { } task)
        {
            return;
        }

        AgentSaveResult? result = null;
        await ActAsync(async () =>
        {
            result = await Admin.DuplicateAsync(task.AgentId, Cancel);
            if (!result.Saved)
            {
                _error = string.Join(" ", result.Errors);
            }
        });

        if (result is { Agent: { } copy })
        {
            Snackbar.Add($"Saved {copy.Name}, switched off: raise what you need, then switch it on.", Severity.Success);
            Nav.NavigateTo(AgentSections.Tools.Href(copy.Id));
        }
    }
    private Task RunAgainAsync()
    {
        if (_task is not { } task)
        {
            return Task.CompletedTask;
        }

        return ActAsync(async () => await GiveWorkDialog.OpenAsync(Dialogs, Admin, Snackbar, Nav, Cancel, task.AgentId, task.Workspace, task.Prompt));
    }

    private Task DecideAsync((PendingAgentApproval Pending, bool Approve) decision) =>
        ActAsync(async () =>
        {
            if (!await Admin.DecideAsync(decision.Pending.Id, decision.Approve, Cancel))
            {
                Snackbar.Add("That call no longer waits: it was decided, timed out, or its task ended.", Severity.Info);
            }
        });

    private async Task ActAsync(Func<Task> work)
    {
        _busy = true;
        try
        {
            await work();
            await LoadAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An action on agent task {TaskId} failed", Id);
            _error = "That did not work. The Live page has the details.";
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>The Automation tab with a new job filled in from this task.</summary>
    private static string MakeJobHref(AgentTask task) => $"{AgentSections.Automation.Href(task.AgentId)}?fromTask={task.Id}";

    private static string OutcomeClass(AgentTask task) => task.Status switch
    {
        AgentTaskStatus.Succeeded => "ok",
        AgentTaskStatus.Failed => "err",
        _ => "off",
    };

    private static string StepClass(TranscriptRow row) => row.Kind switch
    {
        TranscriptKind.Said => "said",
        TranscriptKind.Call => row.IsError ? "call err" : "call",
        TranscriptKind.Error => "err",
        _ => "note",
    };

    private static string StepLabel(TranscriptRow row) => row.Kind switch
    {
        TranscriptKind.Said => "Said",
        TranscriptKind.Call => row.Tool ?? "Call",
        TranscriptKind.Error => "Error",
        _ => "Note",
    };

    private string StartedBy(AgentTaskChain chain)
    {
        var root = chain.Above.Count > 0 ? chain.Above[0] : chain.Task;
        return chain.JobName is { } job ? $"Job {job}" : root.Source == AgentTaskSources.Manual ? "You" : AgentsView.AskedBy(root);
    }

    private static string ChainNote(AgentTaskChain chain)
    {
        var level = chain.Above.Count + (chain.MissingParent is null ? 0 : 1);
        return level == 0
            ? "Nothing handed it on. Cancelling it also cancels the work it handed on."
            : $"Level {level} of at most {AgentDelegation.MaxDepth}. Cancelling it also cancels the work it handed on.";
    }

    /// <summary>"Waits for #22" when this task's run waits on another agent's answer now.</summary>
    private string? WaitNote(AgentTask task) =>
        task.Status == AgentTaskStatus.Running && Runs.AgentAwaitedBy(task.Id) is { } awaited && _chain is { } chain
            ? chain.Below.Concat([chain.Task]).FirstOrDefault(other => other.AgentId == awaited && other.IsOpen && other.Id != task.Id) is { } waitedOn
                ? $"waits for #{waitedOn.Id}"
                : "waits for another agent"
            : null;
}
