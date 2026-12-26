using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Waymark.Core.Commands;
using Waymark.Host.Terminal;
using Waymark.Host.Components.Ui;
using Waymark.Host.Ui;
using Waymark.Modules.Commands.Execution;

namespace Waymark.Host.Components.Shared;

/// <summary>What a call's details show: what Claude sent and received, the console of the command it ran, or the work of the agent it asked.</summary>
public enum CallDetail
{
    InputOutput,
    Terminal,
    Agent,
}

/// <summary>
/// The console of one command run, for a call's details (the open Home line and the call view): its stored output, then what it prints live,
/// followed while the reader stays at the bottom. Read-only; the Console page is where a run is stopped or deleted.
/// </summary>
public partial class RunConsole : LiveComponentBase
{
    private const int CommandChars = 160;

    private readonly OutputFeed _feed = new();
    private CommandRun? _run;
    private long? _terminalId;
    private long _shown;
    private long _selection;
    private bool _loading = true;
    private bool _scroll;
    private bool _forceScroll;
    private string? _error;

    /// <summary>The run to show.</summary>
    [Parameter, EditorRequired]
    public long RunId { get; set; }


    /// <summary>The switch above a call's details, for a call that ran a command.</summary>
    public static IReadOnlyList<WmOption<CallDetail>> DetailOptions { get; } =
    [
        new(CallDetail.InputOutput, "Input & output", Title: "What Claude sent and what came back to it"),
        new(CallDetail.Terminal, "Terminal", Title: "What the command printed on this machine, live while it runs"),
    ];
    [Inject]
    private ICommandRuns Runs { get; set; } = default!;

    [Inject]
    private ITerminals Terminals { get; set; } = default!;

    [Inject]
    private IJSRuntime Js { get; set; } = default!;

    [Inject]
    private ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ILogger<RunConsole> Logger { get; set; } = default!;

    // Unique per view: the same run can be open on the Home line and in the call panel at once.
    private string ElementId { get; } = "wm-runcon-" + Guid.NewGuid().ToString("N")[..8];

    private string AriaLabel => _run is { } run ? $"Console of run {run.Id}: {RunView.Label(run)}" : "Console of the run";

    // Said inside an empty console, so it is never a blank box; a running command shows the blinking cursor instead.
    private static string? EmptyText(CommandRun run) => run.Status switch
    {
        CommandRunStatus.WaitingApproval => "Waiting for your decision. Nothing has run.",
        CommandRunStatus.Denied => "Denied: nothing ran.",
        CommandRunStatus.Queued => "Queued: it starts when the command before it in this workspace ends.",
        CommandRunStatus.Running => null,
        _ => "It printed nothing.",
    };

    protected override void OnInitialized()
    {
        RefreshOn<CommandOutputChunk>(OnChunkAsync);
        RefreshOn<CommandRunChanged>(OnRunChangedAsync);
        RefreshOn<CommandRunsDeleted>(OnRunsDeletedAsync);
        _ = TickAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (RunId != _shown)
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
            Logger.LogDebug(ex, "The run console could not be scrolled");
        }
    }

    // Reads the run and its stored output. Output that arrives while it is read is kept and added after, so no line is lost or drawn twice.
    private async Task LoadAsync()
    {
        var id = RunId;
        var selection = ++_selection;
        _shown = id;
        _loading = true;
        _error = null;
        _feed.Begin(id);
        try
        {
            var run = await Runs.GetAsync(id, Cancel);
            if (selection != _selection)
            {
                return;
            }

            if (run?.TerminalId is { } terminalId && await Terminals.GetAsync(terminalId, Cancel) is not null)
            {
                if (selection == _selection)
                {
                    _run = run;
                    _terminalId = terminalId;
                }

                return;
            }

            var snapshot = run is null ? null : await Runs.GetOutputAsync(id, Cancel);
            if (selection != _selection)
            {
                return;
            }

            _feed.Show(run?.Id, snapshot?.Text, snapshot?.Seq ?? 0, followsClears: false);
            _run = run;
            _terminalId = null;
            _scroll = true;
            _forceScroll = true;
        }
        catch (OperationCanceledException)
        {
            // The view was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The console of run {RunId} could not be loaded", id);
            if (selection == _selection)
            {
                _error = "The output of this run could not be loaded. Open it in the Console.";
            }
        }
        finally
        {
            if (selection == _selection)
            {
                _feed.End();
                _loading = false;
            }
        }
    }

    private Task OnChunkAsync(CommandOutputChunk chunk)
    {
        if (_feed.Accept(chunk))
        {
            _scroll = true;
        }

        return Task.CompletedTask;
    }

    // The run started, ended or was stopped: its chip, time and exit code follow.
    private async Task OnRunChangedAsync(CommandRunChanged change)
    {
        if (change.RunId != _shown || _terminalId is not null)
        {
            return;
        }

        try
        {
            _run = await Runs.GetAsync(change.RunId, Cancel) ?? _run;
        }
        catch (OperationCanceledException)
        {
            // The view was closed.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The run console could not refresh run {RunId}", change.RunId);
        }
    }

    private Task OnRunsDeletedAsync(CommandRunsDeleted deleted)
    {
        if (deleted.RunIds.Contains(_shown) && _terminalId is null)
        {
            _run = null;
            _feed.Clear();
        }

        return Task.CompletedTask;
    }

    private async Task CopyAsync()
    {
        if (_run is not { } run)
        {
            return;
        }

        try
        {
            var snapshot = await Runs.GetOutputAsync(run.Id, Cancel);
            await Js.InvokeVoidAsync("navigator.clipboard.writeText", Cancel, AnsiText.Plain(snapshot?.Text ?? string.Empty));
            Snackbar.Add("Output copied.", Severity.Success);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException)
        {
            Snackbar.Add("Copying is blocked by the browser. Select the text and copy it by hand.", Severity.Warning);
        }
        catch (OperationCanceledException)
        {
            // The view was closed.
        }
    }

    // Redraws once a second while the run can still change, so its time moves.
    private async Task TickAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(Cancel))
            {
                if (_terminalId is null && _run?.Status.IsActive() == true)
                {
                    await InvokeAsync(StateHasChanged);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The view was closed.
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
    }
}
