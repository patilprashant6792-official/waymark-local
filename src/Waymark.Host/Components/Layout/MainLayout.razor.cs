using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Commands;
using Waymark.Core.Edge;
using Waymark.Host.Components.Shared;
using Waymark.Host.Components.Theme;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Layout;

public partial class MainLayout : LayoutComponentBase, IDisposable
{
    private const string ThemeKey = "wm-theme";
    private const string NavKey = "wm-nav";
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(10);

    private readonly MudTheme _theme = WaymarkTheme.Create();
    private readonly CancellationTokenSource _cancel = new();
    private MudThemeProvider? _themeProvider;
    // Dark is the product default; a saved choice of "light" is the only thing that changes it.
    private bool _dark = true;
    private bool _busy;
    private bool _navCollapsed = true;
    private bool _navAnimate;
    private PageErrorBoundary? _boundary;
    private int _lastAlert = -1;
    private bool _appsOpen;
    private IDisposable? _agentApprovalsSubscription;
    private IDisposable? _agentTasksSubscription;
    private IDisposable? _wallSubscription;
    private int _questions;

    [Inject]
    private ShellStatus Status { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ILogger<MainLayout> Logger { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    [Inject]
    private IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private ITerminals Terminals { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private Waymark.Host.Agents.AgentApprovals AgentApprovals { get; set; } = default!;

    [Inject]
    private Waymark.Host.Agents.AgentRequests AgentRequests { get; set; } = default!;

    [Inject]
    private Waymark.Core.Events.IEventBus Events { get; set; } = default!;

    [Inject]
    private Waymark.Host.Agents.AgentRuns AgentRuns { get; set; } = default!;

    [Inject]
    private Waymark.Core.Agents.IWallStore Wall { get; set; } = default!;

    private string AppsText => Status.RunningTerminals == 1 ? "1 app live" : $"{Status.RunningTerminals} apps live";

    private string StartingText => $"{Status.StartingTerminals} starting";

    private string CrashedText => Status.CrashedTerminals.Count == 1 ? "1 app crashed" : $"{Status.CrashedTerminals.Count} apps crashed";

    private (StatusState State, string Text) ServerChip =>
        Status.Paused ? (StatusState.Attention, "Paused") : (StatusState.Healthy, "Server running");

    private (StatusState State, string Text) TunnelChip => Status.Tunnel.Phase switch
    {
        TunnelPhase.Online => (StatusState.Healthy, "Tunnel online"),
        TunnelPhase.Installing or TunnelPhase.Starting => (StatusState.Working, "Tunnel starting"),
        TunnelPhase.Failed => (StatusState.Failed, "Tunnel failed"),
        _ => Status.PublicUrl is null ? (StatusState.Off, "No public address") : (StatusState.Off, "Tunnel off")
    };

    // Everything that waits for the owner on the Approvals page (commands, app connections, requests for agents): its badge and the tab title count it.
    private int WaitingTotal => Status.PendingApprovals + Status.PendingCommands + AgentRequests.Waiting.Count;

    private string ApprovalText => WaitingTotal == 1 ? "1 request waiting for your decision" : $"{WaitingTotal} requests waiting for your decision";

    private string CommandText => Status.PendingCommands == 1 ? "1 command waiting" : $"{Status.PendingCommands} commands waiting";

    // Tool calls and commands in flight right now (the live log), and background agents at work; not the apps in terminals, which have their own chip.
    private string ActiveText => Waymark.Host.Ui.AgentsView.ActiveText(Status.ActiveNow, AgentRuns.Count);

    private StatusState ActiveState => Status.ActiveNow == 0 && AgentRuns.Count == 0 ? StatusState.Off : StatusState.Working;

    private string ShellClass => (_navCollapsed ? " nav-collapsed" : string.Empty) + (_navAnimate ? " nav-anim" : string.Empty);

    private (int Count, string Text)? BadgeFor(NavEntry entry) => entry.Badge switch
    {
        NavBadge.Approvals when WaitingTotal > 0 => (WaitingTotal, ApprovalText),
        NavBadge.Commands when Status.PendingCommands > 0 => (Status.PendingCommands, CommandText),
        NavBadge.Agents when AgentApprovals.Count > 0 => (AgentApprovals.Count, AgentApprovals.Count == 1 ? "1 agent call waiting for your decision" : $"{AgentApprovals.Count} agent calls waiting for your decision"),
        NavBadge.Agents when _questions > 0 => (_questions, _questions == 1 ? "1 question from your agents waits for you" : $"{_questions} questions from your agents wait for you"),
        _ => null
    };

    protected override async Task OnInitializedAsync()
    {
        await Status.RefreshAsync(_cancel.Token);
        Status.Changed += OnStatusChanged;
        Navigation.LocationChanged += OnLocationChanged;
        // An agent call that asks first waits in memory, not in the stores the status reads, so its count comes from its own event.
        _agentApprovalsSubscription = Events.Subscribe<Waymark.Core.Agents.AgentApprovalsChanged>(_ =>
        {
            OnStatusChanged();
            return ValueTask.CompletedTask;
        });
        // A task that starts or ends changes how many agents are at work.
        _agentTasksSubscription = Events.Subscribe<Waymark.Core.Agents.AgentTaskChanged>(_ =>
        {
            OnStatusChanged();
            return ValueTask.CompletedTask;
        });
        _wallSubscription = Events.Subscribe<Waymark.Core.Agents.WallChanged>(async _ =>
        {
            await CountQuestionsAsync();
            OnStatusChanged();
        });
        await CountQuestionsAsync();
        _ = PollAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }

        try
        {
            _navCollapsed = await Js.InvokeAsync<string?>("localStorage.getItem", NavKey) != "expanded";
            var saved = await Js.InvokeAsync<string?>("localStorage.getItem", ThemeKey);
            _dark = saved != "light";
            StateHasChanged();
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException)
        {
            Logger.LogDebug(ex, "The saved theme and menu width could not be read; the defaults are used");
        }

        await SyncAlertAsync();
    }

    private async Task ToggleThemeAsync()
    {
        _dark = !_dark;
        var theme = _dark ? "dark" : "light";
        try
        {
            // The palette follows _dark; the root's data-theme makes the scrollbars and native controls follow too.
            await Js.InvokeVoidAsync("waymark.setTheme", theme);
            await Js.InvokeVoidAsync("localStorage.setItem", ThemeKey, theme);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException)
        {
            Logger.LogDebug(ex, "The theme choice could not be applied to the page or saved");
        }
    }

    // The menu keeps its width choice per browser, like the theme. The slide animation starts only after the first click, so restoring the saved choice never animates.
    private async Task ToggleNavAsync()
    {
        _navAnimate = true;
        _navCollapsed = !_navCollapsed;
        try
        {
            await Js.InvokeVoidAsync("localStorage.setItem", NavKey, _navCollapsed ? "collapsed" : "expanded");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException)
        {
            Logger.LogDebug(ex, "The menu width choice could not be saved");
        }
    }

    private async Task TogglePauseAsync()
    {
        _busy = true;
        try
        {
            await Status.SetPausedAsync(!Status.Paused, _cancel.Token);
        }
        finally
        {
            _busy = false;
        }
    }

    private void ToggleApps() => _appsOpen = !_appsOpen;

    private void CloseApps() => _appsOpen = false;

    // The owner may stop what Claude left running; starting, restarting and typing stay Claude's.
    private async Task StopAppAsync(long terminalId)
    {
        _busy = true;
        try
        {
            await Terminals.StopAsync(terminalId, TerminalActors.Owner, _cancel.Token);
            await Status.RefreshAsync(_cancel.Token);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task StopAllAppsAsync()
    {
        _busy = true;
        try
        {
            await Terminals.StopAllAsync(TerminalActors.Owner, _cancel.Token);
            await Status.RefreshAsync(_cancel.Token);
        }
        finally
        {
            _busy = false;
        }
    }

    // The tab title and icon say when something waits for a decision, so it is noticed while this tab is in the background.
    private async Task SyncAlertAsync()
    {
        var waiting = WaitingTotal;
        if (waiting == _lastAlert)
        {
            return;
        }

        try
        {
            await Js.InvokeVoidAsync("wmAlert.set", waiting);
            _lastAlert = waiting;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or ObjectDisposedException)
        {
            Logger.LogDebug(ex, "The tab title could not be updated");
        }
    }

    private async Task ToggleShortcutsAsync()
    {
        try
        {
            await Js.InvokeVoidAsync("waymark.toggleShortcuts");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException)
        {
            Logger.LogDebug(ex, "The shortcuts list could not be shown");
        }
    }

    private async Task OpenFeedbackAsync()
    {
        var options = new DialogOptions { CloseOnEscapeKey = true, MaxWidth = MaxWidth.Small, FullWidth = true };
        await Dialogs.ShowAsync<FeedbackDialog>("Send feedback", options);
    }

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(RefreshEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(_cancel.Token))
            {
                await Status.RefreshAsync(_cancel.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // The circuit ended.
        }
    }

    private async Task CountQuestionsAsync()
    {
        try
        {
            _questions = (await Wall.CountsAsync(Time.GetUtcNow(), _cancel.Token)).OpenQuestions;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The circuit ended.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The questions on the wall could not be counted for the menu");
        }
    }

    private void OnStatusChanged()
    {
        try
        {
            _ = InvokeAsync(async () =>
            {
                StateHasChanged();
                await SyncAlertAsync();
            });
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended while the change was in flight.
        }
    }

    // A page that failed to draw is replaced by a notice; going to another page starts clean.
    private void OnLocationChanged(object? sender, Microsoft.AspNetCore.Components.Routing.LocationChangedEventArgs e) =>
        _ = InvokeAsync(RecoverPage);
    private void RecoverPage() => _boundary?.Recover();

    public void Dispose()
    {
        Navigation.LocationChanged -= OnLocationChanged;
        Status.Changed -= OnStatusChanged;
        _agentApprovalsSubscription?.Dispose();
        _agentTasksSubscription?.Dispose();
        _wallSubscription?.Dispose();
        _cancel.Cancel();
        _cancel.Dispose();
        GC.SuppressFinalize(this);
    }
}
