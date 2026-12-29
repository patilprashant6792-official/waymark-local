using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// An agent's work: on the left its conversations, what was asked of it once and what it does on its own; on the right the one that is open.
/// The address says which one, so a link and the back button work. The list can be hidden to give the chat all the room; this browser remembers it.
/// </summary>
public partial class AgentWork : LiveComponentBase
{
    private const int ConversationStep = 50;

    /// <summary>The store lists no more; the search finds the older ones.</summary>
    private const int MaxConversations = 200;
    private const int AskedStep = 30;
    private const int HitLimit = 30;
    private const int MaxQuery = 100;
    private const string ListId = "agent-work-list";
    private const string HideId = "agent-work-hide";
    private const string ShowId = "agent-work-show";
    private const string ListPref = "agent-list";
    private const string Hidden = "hidden";
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(250);

    private readonly Dictionary<string, string> _clients = new(StringComparer.Ordinal);
    private readonly Dictionary<long, CairnDrawing?> _cairns = [];
    // Those of runs that ended, which do not change any more.
    private readonly HashSet<long> _built = [];
    private IReadOnlyList<AgentWorkRow> _conversations = [];
    private IReadOnlyList<AgentWorkRow> _asked = [];
    private IReadOnlyList<AgentWorkRow> _routines = [];
    private IReadOnlyList<AgentWorkHit>? _hits;
    private (long Agent, long? Chat, long? Task, bool New)? _at;
    private string _query = string.Empty;
    private string? _selected;
    private string? _error;
    private long? _threadId;
    private long? _taskId;
    private int _askedLimit = AskedStep;
    private int _talkLimit = ConversationStep;
    private int _find;
    private bool _loaded;
    private bool _picked;
    private bool _listRead;
    private bool _listHidden;
    private string? _focus;

    [Parameter, EditorRequired]
    public AgentDefinition Agent { get; set; } = default!;

    /// <summary>The conversation the address names.</summary>
    [Parameter]
    public long? Chat { get; set; }

    /// <summary>The task the address names: a single run, or a turn of a conversation.</summary>
    [Parameter]
    public long? TaskId { get; set; }

    /// <summary>True when the address asks for an empty box.</summary>
    [Parameter]
    public bool New { get; set; }

    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    [Parameter]
    public string? Held { get; set; }

    /// <summary>What the owner can do about that.</summary>
    [Parameter]
    public AgentHoldFix HeldFix { get; set; }

    [Parameter]
    public EventCallback OnDuplicate { get; set; }

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private HomeFactsService Facts { get; set; } = default!;

    [Inject]
    private AgentTrailService Trail { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;
    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentWork> Logger { get; set; } = default!;

    private IEnumerable<(string Title, IReadOnlyList<AgentWorkRow> Rows)> Sections =>
        new[] { ("Conversations", _conversations), ("Asked for", _asked), ("On its own", _routines) }.Where(section => section.Item2.Count > 0);

    protected override async Task OnInitializedAsync()
    {
        RefreshOn<AgentTaskChanged>(async change =>
        {
            if (change.AgentId == Agent.Id)
            {
                await LoadAsync();
            }
        });

        // Read before anything is drawn, so a hidden list never shows for a moment first.
        _listHidden = await PrefAsync(null) == Hidden;
        _listRead = true;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_focus is not { } button)
        {
            return;
        }

        _focus = null;
        try
        {
            await Js.InvokeVoidAsync("waymark.focusById", Cancel, button);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The button of the list could not be focused");
        }
    }

    private async Task HideListAsync(bool hide)
    {
        _listHidden = hide;
        // The button that was pressed is gone: the other one takes its place, for whoever uses the keyboard.
        _focus = hide ? ShowId : HideId;
        await PrefAsync(hide ? Hidden : "shown");
    }

    // What this browser remembers of the list; saves first when a value is given. Without it the list shows, which is what a first visit wants.
    private async Task<string?> PrefAsync(string? value)
    {
        try
        {
            return await Js.InvokeAsync<string?>("wmConsole.pref", Cancel, ListPref, value);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "Whether the list of work is hidden could not be read or kept");
            return null;
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        var at = (Agent.Id, Chat, TaskId, New);
        if (_at == at)
        {
            return;
        }

        if (_at?.Agent != Agent.Id)
        {
            _query = string.Empty;
            _hits = null;
            _askedLimit = AskedStep;
            _talkLimit = ConversationStep;
            _loaded = false;
        }

        _at = at;
        if (!_loaded)
        {
            await LoadAsync();
        }

        await PickAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var conversations = await Admin.ListConversationsAsync(Agent.Id, _talkLimit, Cancel);
            var asked = await Admin.ListTasksAsync(new AgentTaskQuery(AgentId: Agent.Id, AskedOnly: true, Limit: _askedLimit), Cancel);
            var routines = await Admin.ListRoutinesAsync(Agent.Id, Cancel);
            await NameClientsAsync(conversations.SelectMany(talk => talk.Askers).Concat(asked.Select(task => new AgentAsker(task.Source, task.RequestedBy))));
            _conversations = [.. conversations.Select(talk => AgentChatView.Row(Agent.Id, talk, _clients))];
            _asked = [.. asked.Select(task => AgentChatView.Row(task, _clients))];
            _routines = [.. routines.Select(routine => AgentChatView.Row(Agent.Id, routine, Jobs))];
            _error = null;
            _loaded = true;
            await DrawAsync([.. _conversations.Concat(_asked).Concat(_routines)]);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The work of agent {AgentId} could not be listed", Agent.Id);
            _error = "Its work could not be listed. The Live page has the details.";
            _loaded = true;
        }
    }

    // The cairn of each row's newest run. One that ended is drawn once; one that is still open with every load.
    private async Task DrawAsync(IReadOnlyList<AgentWorkRow> rows)
    {
        var wanted = rows.Where(row => !_built.Contains(row.LastTaskId)).ToList();
        foreach (var (id, facts) in await Trail.FactsAsync([.. wanted.Select(row => row.LastTaskId)], Cancel))
        {
            _cairns[id] = facts.Cairn;
        }

        _built.UnionWith(wanted.Where(row => row.State is StatusState.Healthy or StatusState.Failed).Select(row => row.LastTaskId));
    }

    /// <summary>What to open: what the address names, else the newest work, else the empty box. Work that arrives later never takes its place.</summary>
    private async Task PickAsync()
    {
        try
        {
            var chat = Chat;
            var taskId = TaskId;
            var first = New || chat is not null || taskId is not null ? null : AgentChatView.First(Agent.Settings.Kind, _conversations, _asked, _routines);
            if (first is not null)
            {
                chat = first.ThreadId;
                taskId = first.TaskId;
            }

            var task = taskId is { } id ? await Admin.GetTaskAsync(id, Cancel) : null;
            _threadId = task?.ThreadId ?? chat;
            _taskId = taskId;
            _selected = task is not null ? AgentChatView.KeyOf(task) : _threadId is { } talk ? AgentChatView.ConversationKey(talk) : null;
            _picked = true;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Task {TaskId} of agent {AgentId} could not be read", TaskId, Agent.Id);
            _error = "Its work could not be opened. The Live page has the details.";
        }
    }

    private async Task NameClientsAsync(IEnumerable<AgentAsker> askers)
    {
        var unnamed = askers.Where(asker => asker is { Source: AgentTaskSources.Api, RequestedBy.Length: > 0 }).Select(asker => asker.RequestedBy!).Distinct().Where(client => !_clients.ContainsKey(client)).ToList();
        foreach (var client in unnamed)
        {
            if (await Facts.ClientNameAsync(client, Cancel) is var name && name != HomeFactsService.UnknownClient)
            {
                _clients[client] = name;
            }
        }
    }

    private async Task MoreAsync()
    {
        _askedLimit += AskedStep;
        await LoadAsync();
    }

    private async Task MoreTalksAsync()
    {
        _talkLimit = Math.Min(MaxConversations, _talkLimit + ConversationStep);
        await LoadAsync();
    }

    private async Task FindAsync(ChangeEventArgs change)
    {
        _query = change.Value?.ToString() ?? string.Empty;
        var find = ++_find;
        if (_query.Trim().Length < AgentChatView.MinQuery)
        {
            _hits = null;
            return;
        }

        try
        {
            await Task.Delay(TypingPause, Cancel);
            if (find != _find)
            {
                return;
            }

            var found = await Admin.ListTasksAsync(new AgentTaskQuery(AgentId: Agent.Id, Text: _query, Limit: HitLimit), Cancel);
            if (find == _find)
            {
                _hits = AgentChatView.Hits(found, _query);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The work of agent {AgentId} could not be searched", Agent.Id);
            _error = "The search did not work. The Live page has the details.";
        }
    }
}
