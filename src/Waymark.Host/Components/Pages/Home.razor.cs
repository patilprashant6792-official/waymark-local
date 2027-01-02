using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Waymark.Core.Agents;
using Waymark.Core.Commands;
using Waymark.Core.Events;
using Waymark.Core.LiveFeed;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;
using Waymark.Core.Tools;
using TerminalModel = Waymark.Core.Commands.Terminal;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// Home: the live sequence. Claude on the left, the Waymark line in the middle, this machine on the right, one line per call from now (at the top)
/// down to the oldest shown, with a lane per running terminal; below it, the output of the chosen terminal. A small icon switch at the top right swaps the line
/// for that terminal filling the page, and the switch at the top left goes to Base camp, where the agents work. The status of Waymark itself (tunnel, pause,
/// approvals) lives in the title bar, so the page starts with the line.
/// </summary>
public partial class Home : LiveComponentBase
{
    /// <summary>What the Home card shows.</summary>
    public enum HomeView
    {
        Line,
        Terminal,
    }

    // A page of the line is a fixed number of lines; the rows scroll inside the card, so the page does not depend on the window's height.
    private const string LineCardId = "line-card";
    private const int PageSize = 50;
    private static readonly TimeSpan ActivityDebounce = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan WakeMargin = TimeSpan.FromMilliseconds(50);

    private LinePage? _page;
    private LineItem? _lastCall;
    private string _client = HomeFactsService.UnknownClient;
    private string? _clientActor;
    private int _pageIndex;
    private string? _open;
    // The open line as it was last read, to find the line that goes on for it.
    private LineItem? _openItem;
    // Set while the open line can change its place: where it was when it was opened.
    private WatchedLine? _watched;
    private long? _terminalId;
    private bool _terminalChosen;
    private string? _error;
    private int _loading;
    private int _again;
    private int _activityQueued;
    // When the page next reads the line again on its own, for a command that is due to be pinned.
    private DateTimeOffset? _wakeAt;
    private HomeView _view = HomeView.Line;
    // The held lines the page knows, so a new one is told apart from those already waiting. Null until the first read: opening the page jumps nowhere.
    private HashSet<string>? _held;
    private bool _toTop;
    // The tool family the line shows; null for all of them.
    private ToolGroup? _group;

    [SupplyParameterFromQuery(Name = "terminal")]
    public long? TerminalQuery { get; set; }

    /// <summary>"terminal" opens the page on the live terminal instead of the line.</summary>
    [SupplyParameterFromQuery(Name = "view")]
    public string? ViewQuery { get; set; }

    /// <summary>"code", "files" and the other family names show only that family's calls on the line.</summary>
    [SupplyParameterFromQuery(Name = "group")]
    public string? GroupQuery { get; set; }

    [Inject]
    private LineService Lines { get; set; } = default!;

    [Inject]
    private HomeFactsService Facts { get; set; } = default!;

    [Inject]
    private ShellStatus Status { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<Home> Logger { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    /// <summary>Calls on their way: a call shows on the line the moment it arrives, not when it returns.</summary>
    [Inject]
    private LiveActivity Running { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    /// <summary>The approvals bell of this tab: told while the line is on screen, so it does not pop up toasts the line already shows.</summary>
    [Inject]
    private ApprovalTrayState Tray { get; set; } = default!;

    /// <summary>The page's lines newest first, under the "now" line, so the latest call is always in view without scrolling.</summary>
    private IEnumerable<LineItem> Shown => _page is null ? [] : _page.Items;

    /// <summary>What is still going, pinned above the calls on the newest page.</summary>
    private WorkNow AtWork => _page is not null && _pageIndex == 0 ? _page.AtWork : WorkNow.None;

    /// <summary>The open line when it can change its place, as it was when it was opened: it keeps that place until it is closed.</summary>
    private WatchedLine? Watched => _watched is { } watched && watched.Key == _open ? watched : null;

    /// <summary>True when the page holds calls of more than one workspace: only then is the workspace written on each line, not just in its icon.</summary>
    private bool ManyWorkspaces => _page is not null && _page.Items
        .Select(LineView.Category)
        .Where(category => category.Kind == LineCategory.Workspace)
        .Select(category => category.Name)
        .Distinct(StringComparer.Ordinal)
        .Skip(1)
        .Any();

    /// <summary>Running terminals, shown as a dot on the terminal icon of the view switch.</summary>
    private int LiveTerminalCount => Status.LiveTerminals.Count;

    private string TerminalToggleTitle => LiveTerminalCount switch
    {
        0 => "Live log and terminals: no app terminal is running",
        1 => "Live log and terminals: 1 app terminal running",
        var live => $"Live log and terminals: {live} app terminals running",
    };
    /// <summary>The terminals with a lane on the line.</summary>
    private IReadOnlyList<TerminalModel> Lanes => HomeFactsService.LanesOf(Status.LiveTerminals, Status.CrashedTerminals);

    /// <summary>Every terminal the card below can show: those with a lane, and the one the owner chose by link.</summary>
    private IReadOnlyList<TerminalInfo> Tabs
    {
        get
        {
            var tabs = Status.LiveTerminals.Concat(Status.CrashedTerminals).DistinctBy(info => info.Terminal.Id).ToList();
            if (_terminalId is { } chosen && tabs.All(info => info.Terminal.Id != chosen) && Status.Terminals.FirstOrDefault(info => info.Terminal.Id == chosen) is { } extra)
            {
                tabs.Add(extra);
            }

            return tabs;
        }
    }

    private bool CanGoOlder => _page is { HasOlder: true } && (_pageIndex + 2) * PageSize <= LineService.MaxLimit;

    private string PageText => _page is not { Items.Count: > 0 } page
        ? string.Empty
        : _pageIndex == 0
            ? $"The newest {page.Items.Count} lines"
            : $"Lines {(_pageIndex * PageSize) + 1}–{(_pageIndex * PageSize) + page.Items.Count} back";

    /// <summary>True while the line shows commands: every family, or the commands family.</summary>
    private bool ShowsCommands => _group is null or ToolGroup.Commands;

    private string EmptyText => _group is { } group
        ? $"No {ToolGroups.Title(group).ToLowerInvariant()} calls among the newest lines. Choose All to see every call."
        : "No calls yet. When Claude uses Waymark, each call shows here as it happens.";

    /// <summary>The colour of a lane's dot: green while it runs, red when it crashed, grey otherwise.</summary>
    public static string LaneTone(TerminalModel lane)
    {
        ArgumentNullException.ThrowIfNull(lane);
        return lane.State switch
        {
            TerminalState.Crashed => "er",
            TerminalState.AppDown => "wa",
            _ when lane.State.IsLive() => "ok",
            _ => "off",
        };
    }

    protected override async Task OnInitializedAsync()
    {
        RefreshOn<ToolCallRecorded>(LiveReloadAsync);
        RefreshOn<CommandRunChanged>(ReloadAsync);
        RefreshOn<CommandRunsDeleted>(ReloadAsync);
        RefreshOn<TerminalNotice>(LiveReloadAsync);
        // An agent's work goes on after the call that asked for it returned; each of its own calls already redraws the line.
        RefreshOn<AgentTaskChanged>(() => _group is null or ToolGroup.Agents ? LiveReloadAsync() : Task.CompletedTask);
        // An agent's call that asks first, and its decision: the held line comes and goes with it.
        RefreshOn<AgentApprovalsChanged>(ReloadAsync);
        Status.Changed += OnStatusChanged;
        Running.Changed += OnActivityChanged;
        _group = ToolGroupView.Parse(GroupQuery);
        SyncTray();
        await ReloadAsync();
    }

    protected override void OnParametersSet()
    {
        // A link (the header's apps, a notice) names the terminal to show.
        if (TerminalQuery is { } chosen && chosen > 0)
        {
            _terminalId = chosen;
            _terminalChosen = true;
        }

        _view = string.Equals(ViewQuery, "terminal", StringComparison.OrdinalIgnoreCase) ? HomeView.Terminal : HomeView.Line;

        // The line shows every held command with Approve and Deny, so their floating toasts would only repeat it; the terminal view does not.
        SyncTray();
        PickTerminal();
    }

    private void SelectTerminal(long id)
    {
        _terminalId = id;
        _terminalChosen = true;
    }

    // The icon switch at the top right: the line, or the chosen terminal filling the page. The query keeps the choice across a reload and makes it linkable.
    private void SwitchView(HomeView view)
    {
        if (view == _view)
        {
            return;
        }

        _view = view;
        SyncTray();
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameter("view", view == HomeView.Terminal ? "terminal" : null), replace: true);
    }

    // The line shows held commands with Approve and Deny only when it shows commands at all; otherwise their toasts must still pop up.
    private void SyncTray() => Tray.SetCommandsShownInPage(_view == HomeView.Line && ShowsCommands);

    // The family switch above the line: one family, or all of them again. The query keeps the choice across a reload and makes it linkable.
    private async Task PickGroupAsync(ToolGroup? group)
    {
        if (group == _group)
        {
            return;
        }

        ApplyGroup(group);
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameter("group", group is { } chosen ? ToolGroups.Title(chosen).ToLowerInvariant() : null), replace: true);
        await ReloadAsync();
    }

    // Back and forward change the query without a click: follow it.
    protected override async Task OnParametersSetAsync()
    {
        var group = ToolGroupView.Parse(GroupQuery);
        if (group == _group)
        {
            return;
        }

        ApplyGroup(group);
        if (_page is not null)
        {
            await ReloadAsync();
        }
    }

    // A new family starts on the newest page with nothing open; the held lines are learned again, so switching back is no reason to jump.
    private void ApplyGroup(ToolGroup? group)
    {
        _group = group;
        _pageIndex = 0;
        _open = null;
        _held = null;
        SyncTray();
    }

    // Until the owner chooses, the card follows the first lane; a terminal that loses its lane keeps the card while it is chosen.
    private void PickTerminal()
    {
        if (_terminalChosen)
        {
            return;
        }

        _terminalId = Lanes.FirstOrDefault()?.Id;
    }

    private Task ToggleAsync(string key)
    {
        var held = Watched is not null;
        _open = _open == key ? null : key;
        _openItem = _page is null ? null : AtWork.Items.Concat(_page.Items).FirstOrDefault(item => item.Key == _open);
        _watched = _openItem is { } item && LinePins.Moves(item.Key)
            ? new WatchedLine(item.Key, AtWork.Items.Any(work => work.Key == item.Key), item.AtUtc)
            : null;

        // The line was held in its place while it was open: now it goes where it belongs.
        return held ? ReloadAsync() : Task.CompletedTask;
    }

    // The line of a call on its way becomes another one when the call returns: an open agent call goes on in the new line.
    private void FollowOpenLine(IReadOnlyList<LineItem> items)
    {
        if (_open is null)
        {
            _openItem = null;
            return;
        }

        if (_openItem?.Key == _open)
        {
            _open = AgentLineView.Successor(_openItem, items);
        }

        _openItem = items.FirstOrDefault(item => item.Key == _open) ?? (_openItem?.Key == _open ? _openItem : null);
    }

    private async Task GoToNewestAsync()
    {
        _pageIndex = 0;
        _open = null;
        await ReloadAsync();
    }

    private async Task NewerAsync()
    {
        if (_pageIndex == 0)
        {
            return;
        }

        _pageIndex--;
        _open = null;
        await ReloadAsync();
    }

    private async Task OlderAsync()
    {
        if (!CanGoOlder)
        {
            return;
        }

        _pageIndex++;
        _open = null;
        await ReloadAsync();
    }

    // Live events refresh the newest page only: an earlier page holds still while the owner reads it.
    private Task LiveReloadAsync() => _pageIndex == 0 ? ReloadAsync() : Task.CompletedTask;

    // A call that newly waits for the owner was drawn: bring the line back to its top so it is seen. A new held command also arrives as a
    // CommandRunChanged, which reloads whatever page is open, so this works from an earlier page too.
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_toTop)
        {
            return;
        }

        _toTop = false;
        try
        {
            await Js.InvokeVoidAsync("waymark.toTop", Cancel, LineCardId);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The line could not be brought back to its top for a held call");
        }
    }

    // Calls can end many times a second; one read runs at a time, and a change during a read makes it read once more.
    private async Task ReloadAsync()
    {
        if (Interlocked.Exchange(ref _loading, 1) == 1)
        {
            Volatile.Write(ref _again, 1);
            return;
        }

        try
        {
            do
            {
                Volatile.Write(ref _again, 0);
                var index = _pageIndex;
                var size = PageSize;

                // A page is a slice of the newest lines, so calls, waiting commands and terminal events stay in one order across pages.
                var loaded = await Lines.LoadAsync(_group is { } group ? ToolGroupView.FilterOf(group) : LineFilter.All, Math.Min((index + 1) * size, LineService.MaxLimit), Cancel, Watched);
                if (index != _pageIndex)
                {
                    continue;
                }

                var items = loaded.Items.Skip(index * size).Take(size).ToList();

                // A call that newly waits for the owner pulls the line back to now and to its top, wherever they were reading. The read holds every
                // line from now down to this page, so a held line is seen even from an earlier page.
                var held = loaded.AtWork.Items.Concat(loaded.Items).Where(item => item.Verdict == LineVerdict.Held).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
                var newlyHeld = _held is not null && held.Any(key => !_held.Contains(key));
                _held = held;
                if (newlyHeld && _view == HomeView.Line)
                {
                    _toTop = true;
                    if (index > 0)
                    {
                        _pageIndex = 0;
                        _open = null;
                        Volatile.Write(ref _again, 1);
                        continue;
                    }
                }

                if (items.Count == 0 && index > 0)
                {
                    // The lines this page held aged out: step back to the last page that has some.
                    _pageIndex = Math.Max(0, (loaded.Items.Count - 1) / size);
                    Volatile.Write(ref _again, 1);
                    continue;
                }

                _page = loaded with { Items = items };
                FollowOpenLine([.. AtWork.Items, .. items]);
                if (index == 0)
                {
                    _lastCall = items.Concat(AtWork.Items).Where(item => item.CallId is not null && item.Agent is null).MaxBy(item => item.AtUtc) ?? _lastCall;
                    WakeFor(loaded.NextPinUtc);
                }

                if (_lastCall?.Actor is { } actor && actor != _clientActor)
                {
                    _client = await Facts.ClientNameAsync(actor, Cancel);
                    _clientActor = actor;
                }

                _error = null;
            }
            while (Volatile.Read(ref _again) == 1);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The Home line could not be loaded");
            _error = "The line could not be loaded. It tries again when the next call arrives.";
        }
        finally
        {
            Volatile.Write(ref _loading, 0);
        }
    }

    private void OnStatusChanged()
    {
        try
        {
            _ = InvokeAsync(() =>
            {
                PickTerminal();
                StateHasChanged();
            });
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended while the change was in flight.
        }
    }

    // A call arrived, learned its command or ended: redraw the newest page soon. Calls start and end many times a second, so changes within a short
    // moment share one read; the reload itself already reads once more when a change lands during a read.
    private void OnActivityChanged()
    {
        if (Interlocked.Exchange(ref _activityQueued, 1) == 1)
        {
            return;
        }

        RedrawAfter(ActivityDebounce, () => Volatile.Write(ref _activityQueued, 0));
    }

    // A command that has just begun is pinned once it takes long, and nothing happens at that moment: come back for it.
    private void WakeFor(DateTimeOffset? due)
    {
        if (due is not { } at || (_wakeAt is { } set && set <= at))
        {
            return;
        }

        _wakeAt = at;
        var wait = at - Time.GetUtcNow() + WakeMargin;
        RedrawAfter(wait > WakeMargin ? wait : WakeMargin, () => _wakeAt = null);
    }

    // Reads the newest page again after a while, unless the page was closed meanwhile. What waited for it is cleared first, so the next one can queue.
    private void RedrawAfter(TimeSpan delay, Action clear) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(delay, Cancel);
            await InvokeAsync(async () =>
            {
                clear();
                await LiveReloadAsync();
                StateHasChanged();
            });
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The page was closed while the redraw waited.
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "The Home line could not follow what is going on");
        }
    });

    public override void Dispose()
    {
        Status.Changed -= OnStatusChanged;
        Running.Changed -= OnActivityChanged;
        // Leaving Home: command toasts pop up again on every other page.
        Tray.SetCommandsShownInPage(false);
        base.Dispose();
    }
}
