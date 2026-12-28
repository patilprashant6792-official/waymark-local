using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Core.Workspaces;
using Waymark.Host.Agents;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// One piece of an agent's work as a chat: a conversation with all its turns, a single run, or an empty box for something new. It follows a
/// running turn call by call. A turn that ended is read once; only the open one is read again.
/// </summary>
public partial class AgentChat : LiveComponentBase
{
    private const int TurnsAtOnce = 10;
    private const int RunsOffered = 20;
    private const string LogId = "agent-chat-log";
    private const string AnyWorkspace = "";
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private readonly Dictionary<long, AgentChatTurn> _ended = [];
    private readonly Dictionary<long, LineItem> _lines = [];
    private IReadOnlyList<AgentChatTurn> _turns = [];
    private IReadOnlyList<AgentTask> _runs = [];
    private IReadOnlyList<Workspace> _workspaces = [];
    private IReadOnlyList<string> _allowed = [];
    private IReadOnlyList<string> _recent = [];
    private IReadOnlyList<PendingAgentApproval> _approvals = [];
    private AgentConversationView? _talk;
    private (long Agent, long? Thread, long? Task)? _shown;
    private readonly AgentDrafts _drafts = new();
    private string? _error;
    private int _take = TurnsAtOnce;
    private int _earlier;
    private int _load;
    private bool _loaded;
    private bool _busy;
    private bool _follow;
    private bool _toEnd;
    private long? _toTurn;

    [Parameter, EditorRequired]
    public AgentDefinition Agent { get; set; } = default!;

    /// <summary>The conversation to show; null for a single run or something new.</summary>
    [Parameter]
    public long? ThreadId { get; set; }

    /// <summary>A single run or, with a conversation, the turn to bring into view.</summary>
    [Parameter]
    public long? TaskId { get; set; }

    [Parameter]
    public IReadOnlyDictionary<string, string> Clients { get; set; } = new Dictionary<string, string>();

    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    /// <summary>Why the agent does not start queued work now, or null.</summary>
    [Parameter]
    public string? Held { get; set; }

    /// <summary>What the owner can do about that.</summary>
    [Parameter]
    public AgentHoldFix HeldFix { get; set; }

    [Parameter]
    public EventCallback OnDuplicate { get; set; }

    /// <summary>The id of the connector the agent works in, from its page; null for an agent of no app.</summary>
    [CascadingParameter(Name = "App")]
    public string? App { get; set; }
    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private LineService Line { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentChat> Logger { get; set; } = default!;

    private bool IsNew => ThreadId is null && TaskId is null;

    private bool IsConversation => Agent.Settings.Kind == AgentKind.Conversation;

    /// <summary>The box starts over with each conversation, so half a question never ends up in another one.</summary>
    private string BoxKey => string.Create(CultureInfo.InvariantCulture, $"{Agent.Id}-{ThreadId ?? 0}");

    private AgentDraft Draft => _drafts.Of(Agent.Id, ThreadId);

    private AgentTask? OpenTask => _turns.Select(turn => turn.Task).FirstOrDefault(task => task.IsOpen);

    private bool CanAskAgain => Closed is null && _talk is not null;

    private string? Closed => _talk is { } talk ? AgentsView.ConversationClosed(talk, Agent, Admin.Options, Held, HeldFix) : null;

    private string Title => _turns.Count == 0 ? string.Empty
        : _turns[0].Task is { ThreadId: null, Source: AgentTaskSources.Schedule or AgentTaskSources.Event } own ? AgentChatView.RoutineTitle(own.Source, own.JobId, Jobs)
        : AgentChatView.Title((_talk?.Turns.FirstOrDefault() ?? _turns[0].Task).Prompt);

    private string Meta
    {
        get
        {
            if (_turns.Count == 0)
            {
                return string.Empty;
            }

            if (_talk is not { } talk)
            {
                var task = _turns[0].Task;
                return $"{AgentChatView.AskerName(task.Source, task.RequestedBy, Clients)} · {task.Workspace ?? (Agent.IsConnector ? "in its app" : "any workspace")} · #{task.Id}";
            }

            var people = AgentChatView.People([.. talk.Turns.Select(turn => new AgentAsker(turn.Source, turn.RequestedBy))], Clients);
            return talk.Thread is { } thread
                ? $"{people} · kept until {thread.LastUsedUtc.AddDays(Admin.Options.ThreadRetentionDays).ToLocalTime().ToString("d MMMM", CultureInfo.InvariantCulture)}"
                : people;
        }
    }

    private IReadOnlyList<WmOption<long>> RunOptions =>
        [.. _runs.Select(run => new WmOption<long>(run.Id, $"{DisplayFormat.DayAndClock(run.CreatedUtc)} · {AgentsView.TaskState(run).Text}"))];

    private IReadOnlyList<WmOption<string>> NewWorkspaces
    {
        get
        {
            if (Agent.IsConnector)
            {
                return [new WmOption<string>(AnyWorkspace, "In its app")];
            }

            var named = _allowed.Select(name => new WmOption<string>(name, name));
            return Agent.IsBuiltIn ? [.. named] : [new WmOption<string>(AnyWorkspace, Agent.Settings.Workspaces.Count > 0 ? "Any of its workspaces" : "Any, it picks"), .. named];
        }
    }

    protected override void OnInitialized()
    {
        _approvals = Admin.PendingApprovals;
        RefreshOn<AgentTaskChanged>(async change =>
        {
            if (change.AgentId == Agent.Id || _turns.Any(turn => turn.Chain is { } chain && chain.Below.Any(task => task.Id == change.TaskId)))
            {
                await LoadAsync();
            }
        });
        RefreshOn<AgentStepAdded>(async step =>
        {
            if (_turns.Any(turn => turn.Task.Id == step.TaskId))
            {
                await LoadAsync();
            }
        });
        RefreshOn<AgentApprovalsChanged>(() =>
        {
            _approvals = Admin.PendingApprovals;
            return Task.CompletedTask;
        });
        _ = CountAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        var wanted = (Agent.Id, ThreadId, TaskId);
        if (_shown == wanted)
        {
            return;
        }

        // A turn of the conversation already shown keeps what was read; anything else starts over.
        if (_shown is not { } before || before.Agent != Agent.Id || before.Thread != ThreadId || ThreadId is null)
        {
            _ended.Clear();
            _lines.Clear();
            _turns = [];
            _runs = [];
            _talk = null;
            _loaded = false;
            _take = TurnsAtOnce;
            _earlier = 0;
        }

        _shown = wanted;
        _toEnd = true;
        _toTurn = ThreadId is null ? null : TaskId;
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_follow || !_loaded)
        {
            return;
        }

        var toEnd = _toEnd;
        var turn = _toTurn;
        _follow = false;
        _toEnd = false;
        _toTurn = null;
        try
        {
            if (turn is { } id && _turns.Count > 0 && _turns[^1].Task.Id != id)
            {
                await Js.InvokeVoidAsync("wmChat.show", Cancel, LogId, AgentTurn.ElementId(id));
            }
            else
            {
                await Js.InvokeVoidAsync("wmChat.follow", Cancel, LogId, toEnd);
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The agent chat could not be scrolled");
        }
    }

    private async Task LoadAsync()
    {
        // Events can overlap: only the newest load may draw, so an older answer never replaces a newer one.
        var load = ++_load;
        try
        {
            var workspaces = await Admin.WorkspacesAsync(Cancel);
            var recent = IsNew ? await Admin.RecentPromptsAsync(Agent.Id, Cancel) : [];
            var talk = AgentChatView.OwnTalk(ThreadId is { } threadId ? await Admin.ConversationAsync(threadId, Cancel) : null, Agent.Id);
            IReadOnlyList<AgentTask> all = talk?.Turns ?? (TaskId is { } taskId && await Admin.GetTaskAsync(taskId, Cancel) is { } single ? [single] : []);
            all = [.. all.Where(task => task.AgentId == Agent.Id)];
            var take = _take;
            if (TaskId is { } target && all.ToList().FindIndex(task => task.Id == target) is >= 0 and var at)
            {
                take = Math.Max(take, all.Count - at);
            }

            var skipped = Math.Max(0, all.Count - take);
            var turns = new List<AgentChatTurn>();
            foreach (var task in all.Skip(skipped))
            {
                turns.Add(_ended.TryGetValue(task.Id, out var ended) ? ended : await AgentTurnReader.ReadAsync(Admin, Line, task, _lines, Cancel));
            }

            var runs = all is [{ ThreadId: null, Source: AgentTaskSources.Schedule or AgentTaskSources.Event } own]
                ? await Admin.ListTasksAsync(new AgentTaskQuery(AgentId: Agent.Id, Source: own.Source, JobId: own.JobId, Limit: RunsOffered), Cancel)
                : [];
            if (load != _load)
            {
                return;
            }

            foreach (var turn in turns.Where(turn => turn.Task.IsFinished && turn.Chain?.Below.Any(task => task.IsOpen) != true))
            {
                _ended[turn.Task.Id] = turn;
            }

            _workspaces = workspaces;
            _allowed = AgentsView.GiveWorkspaces(Agent, workspaces);
            _recent = recent;
            _talk = talk;
            _turns = turns;
            _earlier = skipped;
            // An old run is not among the newest: it stays in the list, so the choice always shows what is open.
            _runs = runs.Count == 0 || runs.Any(run => run.Id == all[0].Id) ? runs : [.. runs, all[0]];
            _approvals = Admin.PendingApprovals;
            _error = null;
            _loaded = true;
            _follow = true;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The work of agent {AgentId} could not be loaded (conversation {ThreadId}, task {TaskId})", Agent.Id, ThreadId, TaskId);
            _error = "This could not be loaded. The Live page has the details.";
            _loaded = true;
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
                if (OpenTask is { Status: AgentTaskStatus.Running })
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

    private async Task ShowEarlierAsync()
    {
        _take = _turns.Count + TurnsAtOnce;
        await LoadAsync();
        _follow = false;
    }

    private bool Waits(long taskId) => _approvals.Any(pending => pending.Request.TaskId == taskId);

    private string WorkspaceHref(AgentTask task) =>
        _workspaces.FirstOrDefault(workspace => string.Equals(workspace.Name, task.Workspace, StringComparison.OrdinalIgnoreCase)) is { } found
            ? $"{WorkspaceSections.Overview.Href(found.Id)}#ov-agents"
            : "workspaces";

    private void OpenRun(long taskId) => Navigation.NavigateTo(AgentSections.TaskHref(Agent.Id, taskId));

    private Task AskAgain(AgentTask task) => FillAsync(task.Prompt);

    /// <summary>Puts a question into the message box, over what is there, with the cursor in it.</summary>
    private async Task FillAsync(string prompt)
    {
        Draft.Text = prompt;
        await TypedText.FocusAsync(Js, AgentMessageBox.Field, Logger);
    }

    /// <summary>Something new: a conversation, or one task. Its page opens as soon as it is in the queue.</summary>
    private Task<string?> StartAsync(string prompt, string? workspace) =>
        SendAsync(async () =>
        {
            var outcome = await Admin.RunNowAsync(Agent.Id, prompt, workspace, Cancel);
            if (outcome.Task is { } task && (outcome.Accepted || outcome.Result == EnqueueResult.Duplicate))
            {
                Navigation.NavigateTo(task.ThreadId is { } thread ? AgentSections.ConversationHref(Agent.Id, thread) : AgentSections.TaskHref(Agent.Id, task.Id));
                return null;
            }

            return outcome.Message;
        });

    private Task<string?> AskMoreAsync(string prompt, string? workspace) =>
        SendAsync(async () =>
        {
            var outcome = await Admin.AskAsync(ThreadId!.Value, prompt, Cancel);
            if (!outcome.Accepted)
            {
                return outcome.Message;
            }

            _toEnd = true;
            await LoadAsync();
            StateHasChanged();
            return null;
        });

    private async Task<string?> SendAsync(Func<Task<string?>> send)
    {
        try
        {
            return await send();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "A message could not be sent to agent {AgentId}", Agent.Id);
            return "That could not be sent. The Live page has the details.";
        }
    }

    private Task RunAgainAsync() =>
        ActAsync(async () =>
        {
            var task = _turns[0].Task;
            await GiveWorkDialog.OpenAsync(Dialogs, Admin, Snackbar, Navigation, Cancel, task.AgentId, task.Workspace, task.Prompt);
        });

    private Task StopAsync() =>
        ActAsync(async () =>
        {
            if (OpenTask is not { } task)
            {
                return;
            }

            var below = _turns.First(turn => turn.Task.Id == task.Id).Chain?.Below.Count(child => child.IsOpen) ?? 0;
            if (below > 0 && !await ConfirmDialogs.AskAsync(
                    Dialogs,
                    $"Stop {Agent.Name}?",
                    below == 1 ? "The task it handed on is stopped with it." : $"The {below} tasks it handed on are stopped with it.",
                    "Stop",
                    destructive: true))
            {
                return;
            }

            var outcome = await Admin.CancelTaskAsync(task.Id, Cancel);
            Snackbar.Add(AgentsView.CancelText(task.Id, outcome), outcome.Cancelled ? Severity.Success : Severity.Info);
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
            Logger.LogError(ex, "An action on the work of agent {AgentId} failed", Agent.Id);
            Snackbar.Add("That did not work. The Live page has the details.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }
}
