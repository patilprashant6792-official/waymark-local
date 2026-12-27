using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Waymark.Core.Agents;
using Waymark.Core.Connectors;
using Waymark.Core.Events;
using Waymark.Host.Agents;
using Waymark.Host.Connectors;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// One agent's task inside an open line of Home, followed call by call until it ends: what it was asked, each call as it makes it, and its answer.
/// With a conversation it shows the newest turn that way and the earlier ones folded above it, and goes on with the next turn when it is asked more.
/// Read-only; asking more and stopping are in the agent's chat, one link away.
/// </summary>
public partial class AgentTaskLive : LiveComponentBase
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private readonly Dictionary<long, LineItem> _lines = [];
    private readonly Dictionary<string, string> _clients = new(StringComparer.Ordinal);
    // The earlier turns of the conversation, those the reader unfolded, and what was read of them: a turn that ended does not change.
    private IReadOnlyList<AgentTask> _earlier = [];
    private readonly HashSet<long> _unfolded = [];
    private readonly Dictionary<long, AgentChatTurn> _past = [];
    private readonly HashSet<long> _unread = [];
    private long? _shownThread;
    private long _earlierOf;
    private AgentChatTurn? _turn;
    private AgentOverviewRow? _agent;
    private string? _app;
    private string? _error;
    private long _shown;
    private int _load;
    private bool _loaded;
    private bool _follow;
    private bool _toEnd;

    [Parameter, EditorRequired]
    public long TaskId { get; set; }

    /// <summary>The conversation to show around the task, its newest turn; null for the task alone.</summary>
    [Parameter]
    public long? ThreadId { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private ConnectorAdminService Connect { get; set; } = default!;

    [Inject]
    private LineService Line { get; set; } = default!;

    [Inject]
    private HomeFactsService Facts { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentTaskLive> Logger { get; set; } = default!;

    private string LogId => ThreadId is { } thread
        ? string.Create(CultureInfo.InvariantCulture, $"agent-live-talk-{thread}")
        : string.Create(CultureInfo.InvariantCulture, $"agent-live-{TaskId}");

    private bool Waits => Admin.PendingApprovals.Any(pending => pending.Request.TaskId == TaskId);

    protected override void OnInitialized()
    {
        RefreshOn<AgentStepAdded>(step => step.TaskId == TaskId ? LoadAsync() : Task.CompletedTask);
        RefreshOn<AgentTaskChanged>(change => IsShown(change.TaskId) ? LoadAsync() : Task.CompletedTask);
        RefreshOn<AgentApprovalsChanged>(() => Task.CompletedTask);
        // What a waiting task waits for: a key that was saved, an app that came back, the agent switched on.
        RefreshOn<AgentProviderChanged>(LoadAsync);
        RefreshOn<ConnectorsChanged>(LoadAsync);
        RefreshOn<AgentsChanged>(LoadAsync);
        _ = CountAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_shown == TaskId && _shownThread == ThreadId)
        {
            return;
        }

        // The next turn of the conversation on screen: what is shown stays until the new turn is read, and what was unfolded stays unfolded.
        var goesOn = ThreadId is not null && _shownThread == ThreadId;
        _shown = TaskId;
        _shownThread = ThreadId;
        if (!goesOn)
        {
            _turn = null;
            _agent = null;
            _loaded = false;
            _lines.Clear();
            _earlier = [];
            _earlierOf = 0;
            _unfolded.Clear();
            _past.Clear();
            _unread.Clear();
        }

        _toEnd = true;
        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_follow)
        {
            return;
        }

        var toEnd = _toEnd;
        _follow = false;
        _toEnd = false;
        try
        {
            await Js.InvokeVoidAsync("wmChat.follow", Cancel, LogId, toEnd);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The work of task {TaskId} could not be scrolled", TaskId);
        }
    }

    private bool IsShown(long taskId) => taskId == TaskId || _turn?.Chain?.Below.Any(task => task.Id == taskId) == true;

    // Unfolds an earlier turn, reading it the first time, or folds it again.
    private async Task FoldAsync(AgentTask turn)
    {
        if (!_unfolded.Add(turn.Id))
        {
            _unfolded.Remove(turn.Id);
            return;
        }

        if (_past.ContainsKey(turn.Id))
        {
            return;
        }

        _unread.Remove(turn.Id);
        try
        {
            _past[turn.Id] = await AgentTurnReader.ReadAsync(Admin, Line, turn, _lines, Cancel);
        }
        catch (OperationCanceledException)
        {
            // The line was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An earlier turn, task {TaskId}, could not be loaded", turn.Id);
            _unread.Add(turn.Id);
        }
    }

    private async Task LoadAsync()
    {
        // Events can overlap: only the newest load may draw, so an older answer never replaces a newer one.
        var load = ++_load;
        var id = TaskId;
        try
        {
            var task = await Admin.GetTaskAsync(id, Cancel);
            var agent = task is null ? null : await Admin.OverviewOfAsync(task.AgentId, Cancel);
            var turn = task is null ? null : await AgentTurnReader.ReadAsync(Admin, Line, task, _lines, Cancel);
            var app = agent?.Agent.ConnectorId is { } connector ? (await Connect.SlugsAsync(Cancel)).GetValueOrDefault(connector) : null;
            // The earlier turns change only when a new one begins, not with every step of this one.
            var earlier = ThreadId is { } thread && _earlierOf != id
                ? (await Admin.ConversationAsync(thread, Cancel)).Turns.Where(past => past.Id < id).ToList()
                : _earlier;
            if (task is { Source: AgentTaskSources.Api, RequestedBy: { Length: > 0 } client } && !_clients.ContainsKey(client)
                && await Facts.ClientNameAsync(client, Cancel) is var name && name != HomeFactsService.UnknownClient)
            {
                _clients[client] = name;
            }

            if (load != _load || id != TaskId)
            {
                return;
            }

            (_turn, _agent, _app, _earlier, _earlierOf) = (turn, agent, app, earlier, id);
            _error = null;
            _loaded = true;
            _follow = turn is not null;
        }
        catch (OperationCanceledException)
        {
            // The line was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The work of task {TaskId} could not be loaded", id);
            _error = "Its work could not be loaded. The Live page has the details.";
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
                if (_turn?.Task.Status == AgentTaskStatus.Running)
                {
                    await InvokeAsync(StateHasChanged);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The line was closed.
        }
    }
}
