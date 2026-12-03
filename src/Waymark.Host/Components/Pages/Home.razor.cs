using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Waymark.Core.Commands;
using Waymark.Core.Events;
using Waymark.Core.LiveFeed;
using Waymark.Host.Components.Shared;
using Waymark.Host.Ui;
using TerminalModel = Waymark.Core.Commands.Terminal;

namespace Waymark.Host.Components.Pages;

/// <summary>
/// Home: the live sequence. Claude on the left, the Waymark line in the middle, this machine on the right, one line per call from now (at the top)
/// down to the oldest shown, with a lane per running terminal; below it, the output of the chosen terminal. A small icon switch at the top right swaps the line
/// for that terminal filling the page. The status of Waymark itself (tunnel, pause, approvals) lives in the title bar, so the page starts with the line.
/// </summary>
public partial class Home : LiveComponentBase
{
    /// <summary>What the Home card shows.</summary>
    public enum HomeView
    {
        Line,
        Terminal,
    }

    // The page of the line fits the window with no page scrollbar: a compact line is about 31 px; below the card's top come the column heads, the
    // "now" line, the pager, the card's border and the page's bottom padding, about 140 px.
    private const string LineCardId = "line-card";
    private const int RowHeight = 31;
    private const int ReservedBelowRows = 160;
    private const int MinPageSize = 8;
    private const int MaxPageSize = 80;
    private const int DefaultPageSize = 20;
    private static readonly TimeSpan ActivityDebounce = TimeSpan.FromMilliseconds(120);

    private LinePage? _page;
    private LineItem? _lastCall;
    private string _client = HomeFactsService.UnknownClient;
    private string? _clientActor;
    private int _pageIndex;
    private int _pageSize = DefaultPageSize;
    private string? _open;
    private long? _terminalId;
    private bool _terminalChosen;
    private string? _error;
    private int _loading;
    private int _again;
    private int _activityQueued;
    private HomeView _view = HomeView.Line;
    private bool _measure;

    [SupplyParameterFromQuery(Name = "terminal")]
    public long? TerminalQuery { get; set; }

    /// <summary>"terminal" opens the page on the live terminal instead of the line.</summary>
    [SupplyParameterFromQuery(Name = "view")]
    public string? ViewQuery { get; set; }

    [Inject]
    private LineService Lines { get; set; } = default!;

    [Inject]
    private HomeFactsService Facts { get; set; } = default!;

    [Inject]
    private ShellStatus Status { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ILogger<Home> Logger { get; set; } = default!;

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

    private bool CanGoOlder => _page is { HasOlder: true } && (_pageIndex + 2) * _pageSize <= LineService.MaxLimit;

    private string PageText => _page is not { Items.Count: > 0 } page
        ? string.Empty
        : _pageIndex == 0
            ? $"The newest {page.Items.Count} lines"
            : $"Lines {(_pageIndex * _pageSize) + 1}–{(_pageIndex * _pageSize) + page.Items.Count} back";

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
        Status.Changed += OnStatusChanged;
        Running.Changed += OnActivityChanged;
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
        Tray.SetCommandsShownInPage(_view == HomeView.Line);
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
        _measure = view == HomeView.Line;
        Tray.SetCommandsShownInPage(view == HomeView.Line);
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameter("view", view == HomeView.Terminal ? "terminal" : null), replace: true);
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

    private void Toggle(string key) => _open = _open == key ? null : key;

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

    // After the first render, and after the line view comes back, the list is sized to the room left in the window, so a page of lines fits without
    // scrolling. In the terminal view there is no line to measure.
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!(firstRender || _measure) || _view != HomeView.Line)
        {
            return;
        }

        _measure = false;

        try
        {
            var room = await Js.InvokeAsync<int>("waymark.roomBelow", Cancel, LineCardId);
            var size = Math.Clamp((room - ReservedBelowRows) / RowHeight, MinPageSize, MaxPageSize);
            if (room > 0 && size != _pageSize)
            {
                _pageSize = size;
                await ReloadAsync();
                StateHasChanged();
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The room for the line could not be measured; the default page size stays");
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
                var size = _pageSize;

                // A page is a slice of the newest lines, so calls, waiting commands and terminal events stay in one order across pages.
                var loaded = await Lines.LoadAsync(LineFilter.All, Math.Min((index + 1) * size, LineService.MaxLimit), Cancel);
                if (index != _pageIndex || size != _pageSize)
                {
                    continue;
                }

                var items = loaded.Items.Skip(index * size).Take(size).ToList();
                if (items.Count == 0 && index > 0)
                {
                    // The lines this page held aged out: step back to the last page that has some.
                    _pageIndex = Math.Max(0, (loaded.Items.Count - 1) / size);
                    Volatile.Write(ref _again, 1);
                    continue;
                }

                _page = loaded with { Items = items };
                if (index == 0)
                {
                    _lastCall = items.FirstOrDefault(item => item.CallId is not null) ?? _lastCall;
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

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ActivityDebounce, Cancel);
                Volatile.Write(ref _activityQueued, 0);
                await InvokeAsync(async () =>
                {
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
                Volatile.Write(ref _activityQueued, 0);
                Logger.LogDebug(ex, "The Home line could not follow a live call");
            }
        });
    }

    public override void Dispose()
    {
        Status.Changed -= OnStatusChanged;
        Running.Changed -= OnActivityChanged;
        // Leaving Home: command toasts pop up again on every other page.
        Tray.SetCommandsShownInPage(false);
        base.Dispose();
    }
}
