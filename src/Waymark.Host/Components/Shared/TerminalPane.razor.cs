using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Commands;
using Waymark.Host.Terminal;
using Waymark.Host.Ui;

namespace Waymark.Host.Components.Shared;

/// <summary>
/// The output of one terminal under the Home line, live: the end of its earlier runs and the program that runs now, followed as it prints. The owner
/// can stop it and copy its output; everything else (starting, typing) is Claude's, as in the Console.
/// </summary>
public partial class TerminalPane : LiveComponentBase
{
    private const string ElementId = "wm-pane-out";

    private readonly List<CommandOutputChunk> _early = [];
    private TerminalInfo? _info;
    private AnsiBuffer _buffer = new();
    private long _shownTerminal;
    private long? _runId;
    private long _lastSeq;
    private long _loadingRun;
    private long _selection;
    private bool _scroll;
    private bool _forceScroll;
    private bool _busy;
    private string? _error;

    [Parameter, EditorRequired]
    public long TerminalId { get; set; }

    /// <summary>The terminals shown as tabs above the output; the shown one is added when it is not among them.</summary>
    [Parameter]
    public IReadOnlyList<TerminalInfo> Tabs { get; set; } = [];

    [Parameter]
    public EventCallback<long> SelectedChanged { get; set; }

    /// <summary>True when the terminal fills the Home page (its view switch) instead of sitting under the line.</summary>
    [Parameter]
    public bool Tall { get; set; }

    private IReadOnlyList<TerminalInfo> TabsShown => _info is { } shown && Tabs.All(tab => tab.Terminal.Id != shown.Terminal.Id)
        ? [.. Tabs, shown]
        : Tabs;

    // up 11 min · npm run dev · process 99971
    private string Meta(TerminalInfo info)
    {
        var terminal = info.Terminal;
        var parts = new List<string>();
        if (TerminalView.Age(terminal, Time.GetUtcNow()) is { Length: > 0 } age)
        {
            parts.Add(terminal.State.IsLive() ? "up " + age : terminal.State.Word() + " " + age);
        }

        parts.Add(TerminalView.ShortCommand(terminal.CommandLine, 60));
        if (terminal.Pid is { } pid && terminal.State.IsLive())
        {
            parts.Add("process " + pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (info.UnreadErrors > 0)
        {
            parts.Add(info.UnreadErrors == 1 ? "1 error line Claude has not read" : $"{info.UnreadErrors} error lines Claude has not read");
        }

        return string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    /// <summary>The mark under the output: how far Claude has read it. Null before it read anything.</summary>
    public static string? ReadText(TerminalInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.ReadLine <= 0 || info.TotalLines <= 0)
        {
            return null;
        }

        return info.ReadLine >= info.TotalLines
            ? "— Claude has read up to here —"
            : $"— Claude has read {info.ReadLine:N0} of {info.TotalLines:N0} lines —";
    }

    [Inject]
    private ITerminals Terminals { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<TerminalPane> Logger { get; set; } = default!;

    protected override void OnInitialized()
    {
        RefreshOn<CommandOutputChunk>(OnChunkAsync);
        RefreshOn<TerminalChanged>(OnTerminalChangedAsync);
    }

    protected override async Task OnParametersSetAsync()
    {
        if (TerminalId != _shownTerminal)
        {
            await LoadAsync();
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_scroll)
        {
            return;
        }

        var force = _forceScroll;
        _scroll = false;
        _forceScroll = false;
        try
        {
            await Js.InvokeVoidAsync("wmConsole.follow", Cancel, ElementId, force);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            Logger.LogDebug(ex, "The terminal pane could not be scrolled");
        }
    }

    // Reads the terminal and its output. Output that arrives while it is read is kept and added after, so no line is lost or drawn twice.
    private async Task LoadAsync()
    {
        var id = TerminalId;
        var selection = ++_selection;
        _shownTerminal = id;
        try
        {
            var info = await Terminals.GetAsync(id, Cancel);
            if (selection != _selection)
            {
                return;
            }

            if (info is null)
            {
                _info = null;
                _error = "That terminal does not exist any more.";
                return;
            }

            _loadingRun = info.Terminal.CurrentRunId ?? info.Terminal.LastRunId ?? 0;
            _early.Clear();
            var output = await Terminals.GetOutputAsync(id, Cancel);
            if (selection != _selection)
            {
                return;
            }

            var buffer = new AnsiBuffer();
            var text = output?.Text ?? string.Empty;
            buffer.Write(TerminalView.AfterClear(text) ?? text);
            var seq = output?.Seq ?? 0;
            foreach (var chunk in _early.Where(c => c.RunId == output?.RunId && c.Seq > seq).OrderBy(c => c.Seq))
            {
                buffer.Write(chunk.Text);
                seq = chunk.Seq;
            }

            _info = info;
            _runId = output?.RunId;
            _buffer = buffer;
            _lastSeq = seq;
            _error = null;
            _scroll = true;
            _forceScroll = true;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The terminal pane could not load terminal {TerminalId}", id);
            if (selection == _selection)
            {
                _error = "That terminal could not be loaded.";
            }
        }
        finally
        {
            if (selection == _selection)
            {
                _loadingRun = 0;
                _early.Clear();
            }
        }
    }

    private Task OnChunkAsync(CommandOutputChunk chunk)
    {
        if (_loadingRun != 0 && chunk.RunId == _loadingRun)
        {
            _early.Add(chunk);
        }
        else if (chunk.RunId == _runId && chunk.Seq > _lastSeq)
        {
            var text = chunk.Text;
            if (TerminalView.AfterClear(text) is { } rest)
            {
                _buffer = new AnsiBuffer();
                text = rest;
            }

            _buffer.Write(text);
            _lastSeq = chunk.Seq;
            _scroll = true;
        }

        return Task.CompletedTask;
    }

    private async Task OnTerminalChangedAsync(TerminalChanged change)
    {
        if (change.TerminalId != TerminalId)
        {
            return;
        }

        if (change.Closed)
        {
            _info = null;
            _buffer = new AnsiBuffer();
            _error = "This terminal was closed.";
            return;
        }

        try
        {
            var info = await Terminals.GetAsync(change.TerminalId, Cancel);
            if (info is null)
            {
                return;
            }

            // A new program started in the terminal: read it from its start, with the earlier runs above it.
            if ((info.Terminal.CurrentRunId ?? info.Terminal.LastRunId) != _runId)
            {
                await LoadAsync();
                return;
            }

            _info = info;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The terminal pane could not refresh terminal {TerminalId}", change.TerminalId);
        }
    }

    // The owner may stop what Claude left running; starting, restarting and typing stay Claude's.
    private async Task StopAsync()
    {
        if (_info is not { } info)
        {
            return;
        }

        _busy = true;
        try
        {
            if (!await Terminals.StopAsync(info.Terminal.Id, TerminalActors.Owner, Cancel))
            {
                Snackbar.Add("Nothing runs in that terminal now.", Severity.Info);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Terminal {TerminalId} could not be stopped", info.Terminal.Id);
            Snackbar.Add("The terminal could not be stopped. Try again, or stop it in the Console.", Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task CopyAsync()
    {
        if (_info is not { } info)
        {
            return;
        }

        try
        {
            var output = await Terminals.GetOutputAsync(info.Terminal.Id, Cancel);
            await Js.InvokeVoidAsync("navigator.clipboard.writeText", Cancel, Waymark.Modules.Commands.Execution.AnsiText.Plain(output?.Text ?? string.Empty));
            Snackbar.Add("Output copied.", Severity.Success);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException)
        {
            Snackbar.Add("Copying is blocked by the browser. Select the text and copy it by hand.", Severity.Warning);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
    }
}
