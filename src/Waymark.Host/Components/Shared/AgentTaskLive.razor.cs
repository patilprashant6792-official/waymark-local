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
/// Read-only; asking more and stopping are in the agent's chat, one link away.
/// </summary>
public partial class AgentTaskLive : LiveComponentBase
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private readonly Dictionary<long, LineItem> _lines = [];
    private readonly Dictionary<string, string> _clients = new(StringComparer.Ordinal);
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

    private string LogId => string.Create(CultureInfo.InvariantCulture, $"agent-live-{TaskId}");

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
        if (_shown == TaskId)
        {
            return;
        }

        _shown = TaskId;
        _turn = null;
        _agent = null;
        _loaded = false;
        _lines.Clear();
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
            if (task is { Source: AgentTaskSources.Api, RequestedBy: { Length: > 0 } client } && !_clients.ContainsKey(client)
                && await Facts.ClientNameAsync(client, Cancel) is var name && name != HomeFactsService.UnknownClient)
            {
                _clients[client] = name;
            }

            if (load != _load || id != TaskId)
            {
                return;
            }

            (_turn, _agent, _app) = (turn, agent, app);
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
