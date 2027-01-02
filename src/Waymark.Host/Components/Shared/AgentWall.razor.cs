using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Agents;
using Waymark.Host.Agents;
using Waymark.Host.Agents.Wall;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The wall of the Agents page. What is new is marked against where the owner stood when the page opened, so a mark does not vanish while they read; their
/// place itself moves once the top of the wall was on screen for a moment, in a tab they look at.
/// </summary>
public partial class AgentWall : LiveComponentBase
{
    private const int AtFirst = 3;
    private const int PageSize = 20;
    private const int QuestionLimit = 500;
    private const int EventLimit = 500;
    private const string TopId = "wall-top";
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);

    /// <summary>"3 min ago" stays true.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    private static readonly ILookup<long, WallComment> NoComments = Array.Empty<WallComment>().ToLookup(comment => comment.PostId);

    private readonly Dictionary<long, AgentRunFacts> _facts = [];
    private readonly Dictionary<long, AgentTask> _runs = [];
    private readonly Dictionary<string, string> _clients = [];
    private IReadOnlyList<WallPost> _posts = [];
    private IReadOnlyList<WallQuestion> _questions = [];
    private ILookup<long, WallComment> _comments = NoComments;
    private IReadOnlyDictionary<long, int> _waiting = new Dictionary<long, int>();
    private IReadOnlyDictionary<long, WallPost> _lastPosts = new Dictionary<long, WallPost>();
    private IReadOnlyDictionary<long, long> _postOf = new Dictionary<long, long>();
    private HashSet<long> _newPosts = [];
    private HashSet<long> _newQuestions = [];
    private WallCounts _counts = WallCounts.None;
    private (WallQuestion Question, bool Muted)? _closed;
    private IReadOnlyList<long>? _settling;
    private DotNetObjectReference<AgentWall>? _self;
    private string? _error;
    private string? _filter;
    private string? _revealed;
    private string? _workspace;
    private long? _from;
    private long _watched;
    private int _take = PageSize;
    private int _held;
    private int _load;
    private int _unsorted;
    private bool _all;
    private bool _busy;
    private bool _canRemember;
    private bool _due;
    private bool _loaded;
    private bool _more;

    /// <summary>Every agent with its state, from the page.</summary>
    [Parameter, EditorRequired]
    public IReadOnlyList<AgentOverviewRow> Rows { get; set; } = [];

    /// <summary>The ids of the connectors by their number, for the marks of their agents.</summary>
    [Parameter]
    public IReadOnlyDictionary<long, string> Apps { get; set; } = new Dictionary<long, string>();

    /// <summary>Every job, to name the one a report comes from.</summary>
    [Parameter]
    public IReadOnlyList<AgentJob> Jobs { get; set; } = [];

    /// <summary>The calls that wait for the owner.</summary>
    [Parameter]
    public IReadOnlyList<PendingAgentApproval> Approvals { get; set; } = [];
    /// <summary>Only what this agent asks and reports.</summary>
    [Parameter]
    public long? Who { get; set; }

    [Parameter]
    public string Query { get; set; } = string.Empty;

    /// <summary>The owner wants the whole wall again: the page empties its search field.</summary>
    [Parameter]
    public EventCallback OnClear { get; set; }

    /// <summary>The owner wants to give the team work; without it there is no box for that.</summary>
    [Parameter]
    public EventCallback OnGiveWork { get; set; }

    [Inject]
    private IWallStore Wall { get; set; } = default!;

    [Inject]
    private WallService Work { get; set; } = default!;

    [Inject]
    private AgentTrailService Trail { get; set; } = default!;

    [Inject]
    private AgentAdminService Admin { get; set; } = default!;

    [Inject]
    private HomeFactsService Names { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<AgentWall> Logger { get; set; } = default!;

    private AgentDefinition? Herald => Rows.FirstOrDefault(row => WallRules.IsHerald(row.Agent.Name))?.Agent;

    private bool Narrowed => Who is not null || Words is not null;

    private string? Words => Query.Trim().Length >= AgentChatView.MinQuery ? Query.Trim() : null;

    private string Sentence => WallView.Headline(OpenOnes.Count, _newPosts.Count, _posts.Count == 0 && _questions.Count == 0 && !Narrowed && _workspace is null, _counts.Waiting > 0);

    /// <summary>The questions on the page that wait for the owner; not those an agent acts on.</summary>
    private IReadOnlyList<WallQuestion> OpenOnes => [.. _questions.Where(question => question.Status == WallQuestionStatus.Open)];

    private IReadOnlyList<long> OpenIds => [.. OpenOnes.Select(question => question.Id)];

    private IReadOnlyList<WallMember> Members => WallView.Members(Rows, _waiting, [.. _lastPosts.Keys], Apps, Who, [.. _posts.Where(post => _newPosts.Contains(post.Id)).Select(post => post.AgentId).OfType<long>()]);

    /// <summary>The workspaces the reports can be narrowed to.</summary>
    private IReadOnlyList<string> Workspaces =>
        [.. _posts.Concat(_lastPosts.Values).Select(post => post.Workspace).Append(_workspace).OfType<string>().Distinct().Order(StringComparer.OrdinalIgnoreCase)];

    protected override void OnInitialized()
    {
        RefreshOn<WallChanged>(change => change.Kind == WallChangeKind.Seen ? Task.CompletedTask : SoonAsync());
        _ = TickAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        var filter = $"{Who}|{Words}";
        if (filter == _filter)
        {
            return;
        }

        _filter = filter;
        _take = PageSize;
        await LoadAsync();
        _settling = null;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await RevealAsync();
        // A narrowed wall hides things, so looking at it is not having seen them.
        var last = _loaded && !Narrowed && _workspace is null && _counts.NewEvents > 0 ? _counts.LastEvent : 0;
        if (last == _watched)
        {
            return;
        }

        _watched = last;
        try
        {
            _self ??= DotNetObjectReference.Create(this);
            await Js.InvokeVoidAsync("wmTrail.watchEnd", Cancel, last == 0 ? null : TopId, _self, last);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The wall could not be watched");
        }
    }

    /// <summary>From the browser: the top of the wall has been on screen, with everything up to this event on the page.</summary>
    [JSInvokable]
    public async Task EndSeenAsync(long no)
    {
        try
        {
            await Work.SeenAsync(no, Cancel);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What the owner has seen of the wall could not be saved");
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _self?.Dispose();
    }

    // Verdicts come several at once: one load a moment later shows them all.
    private async Task SoonAsync()
    {
        if (_due)
        {
            return;
        }

        _due = true;
        try
        {
            await Task.Delay(Pause, Cancel);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _due = false;
        }

        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        // Events can overlap: only the newest load may draw, so an older answer never replaces a newer one.
        var load = ++_load;
        try
        {
            var now = Time.GetUtcNow();
            var from = _from ?? await Wall.SeenAsync(Cancel);
            var counts = await Wall.CountsAsync(now, Cancel);
            var fresh = await Wall.EventsAsync(from, EventLimit, Cancel);
            var posts = await Wall.PostsAsync(new WallPostQuery([WallPostStatus.Published], _workspace, Who, Words, _take + 1), Cancel);
            var shown = posts.Take(_take).ToList();
            var comments = await Wall.CommentsAsync([.. shown.Select(post => post.Id)], Cancel);
            var questions = await Wall.QuestionsAsync(new WallQuestionQuery([WallQuestionStatus.Open, WallQuestionStatus.Answered], Who, Words, QuestionLimit), now, Cancel);
            var waiting = await Wall.WaitingByAgentAsync(now, Cancel);
            var lastPosts = await Wall.LastPostsAsync(Cancel);
            var held = await Wall.CountPostsAsync([WallPostStatus.Held, WallPostStatus.Unreviewed], now - WallRules.HeldKept, Cancel);
            var canRemember = await Work.CanRememberAsync(Cancel);
            var unsorted = await Wall.CountUnsortedAsync(Cancel);
            await AddRunsAsync(shown);
            if (load != _load)
            {
                return;
            }

            (_from, _counts, _posts, _questions, _waiting, _lastPosts, _held, _canRemember, _unsorted) = (from, counts, shown, questions, waiting, lastPosts, held, canRemember, unsorted);
            _postOf = shown.Where(post => post.TaskId is not null).DistinctBy(post => post.TaskId).ToDictionary(post => post.TaskId!.Value, post => post.Id);
            _comments = comments.ToLookup(comment => comment.PostId);
            _more = posts.Count > _take;
            _newPosts = [.. fresh.Select(one => one.PostId).OfType<long>()];
            _newQuestions = [.. fresh.Select(one => one.QuestionId).OfType<long>()];
            _error = null;
            _loaded = true;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The wall could not be loaded");
            _error = "The wall could not be loaded. The Live page has the details.";
        }
    }

    private Task OlderAsync() =>
        ActAsync(async () =>
        {
            _take += PageSize;
            await LoadAsync();
        });

    private Task UndoAsync() =>
        ActAsync(async () =>
        {
            if (_closed is { } closed)
            {
                await Work.ReopenAsync(closed.Question.Id, CancellationToken.None);
                _closed = null;
            }
        });

    // Only what stood there when the owner pressed the button: one that comes while they decide is not settled unread.
    private Task SettleAsync(IReadOnlyList<long> ids) =>
        ActAsync(async () =>
        {
            var settled = await Work.DismissAllAsync(ids, CancellationToken.None);
            _settling = null;
            _closed = null;
            Snackbar.Add($"{AgentWords.Count(settled, "question")} settled. You find {(settled == 1 ? "it" : "them")} under Kept off the wall.", Severity.Success);
        });

    private async Task ClearAsync()
    {
        var picked = _workspace is not null;
        _workspace = null;
        await OnClear.InvokeAsync();
        Navigation.NavigateTo(AgentSections.Wall);
        if (picked)
        {
            await LoadAsync();
        }
    }

    private Task PickAsync(string workspace)
    {
        _workspace = _workspace == workspace ? null : workspace;
        _take = PageSize;
        return LoadAsync();
    }

    private string? AppOf(long? agent) => Rows.FirstOrDefault(row => row.Agent.Id == agent)?.Agent.ConnectorId is { } connector ? Apps.GetValueOrDefault(connector) : null;

    private async Task TickAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(Tick, Time);
            while (await timer.WaitForNextTickAsync(Cancel))
            {
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The page was closed.
        }
    }

    private async Task AddRunsAsync(IReadOnlyList<WallPost> posts)
    {
        // A run that ended does not change, so each is read once.
        IReadOnlyList<long> missing = [.. posts.Select(post => post.TaskId).OfType<long>().Distinct().Where(id => !_facts.ContainsKey(id))];
        if (missing.Count == 0)
        {
            return;
        }

        foreach (var run in await Trail.OfTasksAsync(missing, Cancel))
        {
            _runs[run.Task.Id] = run.Task;
            if (run.Task is { Source: AgentTaskSources.Api, RequestedBy: { Length: > 0 } client } && !_clients.ContainsKey(client)
                && await Names.ClientNameAsync(client, Cancel) is var name && name != HomeFactsService.UnknownClient)
            {
                _clients[client] = name;
            }
        }

        foreach (var (id, facts) in await Trail.FactsAsync(missing, Cancel))
        {
            _facts[id] = facts;
        }
    }

    // A link names one report or question. A question behind "Show more" comes out first; one that is not on the page any more is left alone.
    private async Task RevealAsync()
    {
        var part = Navigation.ToAbsoluteUri(Navigation.Uri).Fragment.TrimStart('#');
        if (!_loaded || part == _revealed)
        {
            return;
        }

        if (part.Length > 0 && !_all && _questions.Skip(AtFirst).Any(question => AgentSections.QuestionId(question.Id) == part))
        {
            _all = true;
            StateHasChanged();
            return;
        }

        _revealed = part;
        if (part.Length == 0)
        {
            return;
        }

        try
        {
            await Js.InvokeVoidAsync("waymark.reveal", Cancel, part);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The linked part of the wall could not be shown");
        }
    }

    private async Task ActAsync(Func<Task> work)
    {
        _busy = true;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An action on the wall failed");
            Snackbar.Add("That did not work. The Live page has the details.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }
}
