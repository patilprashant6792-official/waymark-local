using Microsoft.AspNetCore.Components;
using Waymark.Core.Audit;
using Waymark.Core.Commands;
using Waymark.Core.Tools;
using Waymark.Host.Ui;
using Waymark.Modules.Commands;

using Waymark.Host.Components.Ui;
namespace Waymark.Host.Components.Shared;

/// <summary>
/// One line of the Home line: when, which tool, what Waymark decided, what happened on the machine, the tokens and the time. A held command gets
/// Approve, Deny and a way to read it; a line opens to show what Claude asked and what it received, with the hidden secrets marked.
/// </summary>
public partial class LineRow : LiveComponentBase
{
    /// <summary>Characters of the output shown in the line; the call's page shows all of it.</summary>
    public const int ShownOutputChars = 20_000;

    private const string Claude = "Claude";

    private string? _input;
    private IReadOnlyList<MarkupPart> _output = [];
    private bool _outputCut;
    private bool _loading;
    private string? _error;
    private long? _loadedCall;
    private bool _busy;
    private bool _approving;
    private CallDetail _view = CallDetail.InputOutput;
    private bool _wasExpanded;
    private bool _hadWork;

    /// <summary>The switch above the details of a call that gave an agent work.</summary>
    private static readonly IReadOnlyList<WmOption<CallDetail>> AgentOptions =
    [
        new(CallDetail.Agent, "Agent", Title: "What the agent does, live while it works"),
        new(CallDetail.InputOutput, "Input & output", Title: "What was sent and what came back"),
    ];

    [Parameter, EditorRequired]
    public LineItem Item { get; set; } = default!;

    [Parameter]
    public bool Expanded { get; set; }

    [Parameter]
    public EventCallback OnToggle { get; set; }

    /// <summary>True when the page shows calls of more than one workspace: the workspace's name is then written beside the tool, not only in the icon's tooltip.</summary>
    [Parameter]
    public bool ShowWorkspace { get; set; }

    /// <summary>Who made the call: Claude on the Home line, an agent's name in its chat.</summary>
    [Parameter]
    public string Caller { get; set; } = Claude;

    /// <summary>False where a held command is only shown: it is decided in the bell and on Home.</summary>
    [Parameter]
    public bool CanDecide { get; set; } = true;

    /// <summary>What to show when the whole input and output are no longer kept: an agent's transcript has a shortened copy for longer.</summary>
    [Parameter]
    public RenderFragment? Shortened { get; set; }

    // On Home a line can be an agent's (what waits for the owner, a connected app's tool): it is named there, not Claude.
    private string Who => Caller == Claude && Item.Agent is { } agent ? agent : Caller;

    // The agent named beside the tool: the one the call gave work, or the one that called. In an agent's own chat every line is its own.
    private string? AgentName => Item.Work is { Agent.Length: > 0 } work ? work.Agent : Caller == Claude ? Item.Agent : null;

    private string InputTitle => Who == Claude ? "Input from Claude" : "It asked";

    private string OutputTitle => Who == Claude ? "Output to Claude" : "This machine answered";

    private static string ReadLabel(PendingDecision decision) =>
        decision.AgentCall is not null ? "Read the call"
        : decision.NeedsReview || decision.Run?.Tier == CommandTier.Shell ? "Read the script"
        : "Read the command";

    // What an open line says while its call has not returned.
    private string OnItsWay(LinePhase phase) => phase switch
    {
        LinePhase.Held when Caller == Claude && Item.Agent is not null => $"Nothing has run. Once you decide, {Who} goes on and this line leaves; the rest shows under its task.",
        LinePhase.Held => $"Nothing has run. {Who}'s call shows its input and output here once it returns.",
        _ => $"{Who}'s call is on the machine now. Its input and output show here once it returns.",
    };
    // The category icons match the side menu: Workspaces, Packages and Console use the same pictures.
    private static string CategoryIcon(LineCategory kind) => kind switch
    {
        LineCategory.Workspace => MudBlazor.Icons.Material.Outlined.Folder,
        LineCategory.System => MudBlazor.Icons.Material.Outlined.Terminal,
        LineCategory.Package => MudBlazor.Icons.Material.Outlined.Inventory2,
        LineCategory.Terminal => MudBlazor.Icons.Material.Outlined.Computer,
        _ => MudBlazor.Icons.Material.Outlined.Hub,
    };

    private static string CategoryCss(LineCategory kind) => kind switch
    {
        LineCategory.Workspace => "ws",
        LineCategory.System => "sys",
        LineCategory.Package => "pkg",
        LineCategory.Terminal => "term",
        _ => "wm",
    };

    // The mark at the start of a line: the tool family's icon, except that a system shell script and a terminal event keep the picture that says
    // they happened outside every workspace.
    private static string MarkIcon(ToolGroup group, LineCategory kind) =>
        kind is LineCategory.System or LineCategory.Terminal || group == ToolGroup.Other ? CategoryIcon(kind) : ToolGroupView.Icon(group);

    private static string MarkTitle(ToolGroup group, LineCategory kind, string name) =>
        group == ToolGroup.Other ? LineView.CategoryTitle(kind, name) : $"{ToolGroups.Title(group)} · {LineView.CategoryTitle(kind, name)}";

    // The Waymark band shows what Waymark did with the call as one small icon; the word and what it means are in its tooltip.
    private static string GateIcon(string gate) => gate switch
    {
        LineView.HeldGate => MudBlazor.Icons.Material.Outlined.PanTool,
        LineView.RefusedGate => MudBlazor.Icons.Material.Outlined.Block,
        LineView.FailedGate => MudBlazor.Icons.Material.Outlined.ErrorOutline,
        LineView.DeniedGate => MudBlazor.Icons.Material.Outlined.DoNotDisturbOn,
        LineView.NoticeGate => MudBlazor.Icons.Material.Outlined.Info,
        LineView.RunningGate => MudBlazor.Icons.Material.Outlined.Autorenew,
        LineView.ApprovedGate => MudBlazor.Icons.Material.Outlined.HowToReg,
        _ => MudBlazor.Icons.Material.Outlined.Check,
    };

    private static string GateTitle(string gate) => gate switch
    {
        LineView.HeldGate => "Held for you: it waits for your decision",
        LineView.RefusedGate => "Refused: a rule stopped it before it reached your files or programs",
        LineView.FailedGate => "Failed: it passed Waymark, but the call or its command failed",
        LineView.DeniedGate => "Denied: you said no, so nothing ran",
        LineView.NoticeGate => "Notice: a terminal reported something on its own",
        LineView.RunningGate => "Running: on the machine now",
        LineView.ApprovedGate => "Approved: you approved this command",
        _ => "Passed: your rules let it through without asking",
    };

    [Inject]
    private IAuditStore Audit { get; set; } = default!;

    [Inject]
    private DecisionActions Decisions { get; set; } = default!;

    [Inject]
    private ApprovalTrayState Tray { get; set; } = default!;

    [Inject]
    private CommandsOptions CommandOptions { get; set; } = default!;

    [Inject]
    private ILogger<LineRow> Logger { get; set; } = default!;

    [Inject]
    private TimeProvider Time { get; set; } = default!;

    [Inject]
    private ICommandRuns Runs { get; set; } = default!;

    /// <summary>How long a line counts as new: it draws its connectors once in that time, then stays still.</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(6);

    // An agent's own calls can be open inside the line of the call that asked it: theirs must not share an id with a line of Home.
    private string BodyId => (Caller == Claude ? "line-" : "own-line-") + Item.Key;

    // The agent's tasks this line is about, when they are still kept.
    private IReadOnlyList<long> AgentTasks => Item.Work?.TaskIds ?? [];

    private string RowLabel => $"{LineService.ToolLabel(Item.Tool, Item.Operation)}{(AgentName is { } agent ? " " + agent : null)}, {(Item is { Verdict: not LineVerdict.Held, Work.Doing: { } doing } ? doing : LineView.Gate(Item, LineView.Phase(Item)))}, {LineView.Reason(Item) ?? LineView.Intent(Item)}. {(AgentTasks.Count > 0 ? "Open to see what the agent does." : "Open to see the input and output.")}".Trim();

    // The motion of a line, by its age: a call still on its way draws its line to the band once when it arrives (enter); a call that just returned
    // draws its line onto the machine (fresh), and its line to the band too when it was never seen on its way (first).
    private string? MotionCss
    {
        get
        {
            var age = Time.GetUtcNow() - Item.AtUtc;
            if (age < TimeSpan.Zero || age > FreshFor)
            {
                return null;
            }

            if (Item.CallId is null)
            {
                return Item.Notice is null ? "enter" : null;
            }

            return Item.Key.StartsWith('c') ? "fresh first" : "fresh";
        }
    }

    private static string ScopeTitle(string scope) => scope switch
    {
        LineView.SystemScope => "On the computer itself, outside every workspace",
        "terminal" => "Something a terminal did on its own",
        _ => $"Workspace {scope}",
    };

    // The full words behind a cut line: where the call went, what it acted on, and how it ended.
    private string WhatTitle(string subject, string outcome) =>
        string.Join(" · ", new[] { LineView.Scope(Item), subject, outcome }.Where(part => !string.IsNullOrWhiteSpace(part)).Distinct());

    // The facts the compact line leaves out, shown when it is open: when, how long, how much Claude received, where.
    private IEnumerable<string> Facts(LinePhase phase)
    {
        var when = Item switch
        {
            { CallId: not null } => "at ",
            { Work.Waits: true } => "asked ",
            { Work.Live: true } => "started ",
            _ when AgentLineView.IsWork(Item.Key) => "ended ",
            _ => "started ",
        };
        yield return when + DisplayFormat.Clock(Item.WhenUtc ?? Item.AtUtc);
        if (Item is { WhenUtc: { } returned, CallId: not null, Run.EndedUtc: { } ended } && ended > returned)
        {
            // The command went on after its call came back.
            yield return "ended " + DisplayFormat.Clock(ended);
        }

        if (LineView.Took(Item, phase) is { } took)
        {
            yield return "took " + took;
        }
        else if (Item.DurationMs is { } ms && phase != LinePhase.Processing)
        {
            yield return "took " + DisplayFormat.Duration(ms);
        }

        if (Item.Tokens is { } tokens)
        {
            yield return $"{DisplayFormat.Count(tokens)} tokens to {Who}";
        }

        var scope = LineView.Scope(Item);
        if (!string.IsNullOrEmpty(scope))
        {
            yield return ScopeTitle(scope);
        }

        if (Item.Run is { } run)
        {
            yield return $"run {run.Id}: {run.Status}" + (run.DecidedBy is { } by ? $", decided by {by}" : string.Empty);
        }

        if (phase == LinePhase.Processing && Item.Work is null)
        {
            yield return "on the machine now";
        }
    }

    // The whole line opens and closes it; the buttons on it (the disclosure, Approve, Deny) stop the click themselves.
    private Task RowClickAsync() => Item.Notice is null ? OnToggle.InvokeAsync() : Task.CompletedTask;

    private string HiddenTitle => Item.Hidden == 1
        ? $"1 secret was replaced before this result left your computer ({Item.HiddenKinds})"
        : $"{Item.Hidden} secrets were replaced before this result left your computer ({Item.HiddenKinds})";

    // One line under the input and output: what Waymark did to this call that the texts alone do not say.
    private string Note => Item switch
    {
        { Hidden: > 0 } => $"{(Item.Hidden == 1 ? "1 secret was" : $"{Item.Hidden} secrets were")} hidden before the result left this computer ({Item.HiddenKinds})." + (_outputCut ? " Only the start is shown here." : string.Empty),
        { Verdict: LineVerdict.Refused } => $"Refused by a rule: what {Who} asked never reached your files or programs.",
        { Verdict: LineVerdict.Denied } => $"You denied it: nothing ran, and {Who} was told.",
        _ when _outputCut => "Only the start of the output is shown here.",
        _ => string.Empty,
    };

    // The waiting command or agent's call of a held line, as the bell shows it (its title, where, and whether it must be read before approving).
    private PendingDecision? Decision => !CanDecide || Item.Verdict != LineVerdict.Held ? null : Item switch
    {
        { AgentCall: { } call } => PendingDecisionList.FromAgentCall(call),
        { HeldRun: { Status: CommandRunStatus.WaitingApproval } asked } => PendingDecisionList.FromRun(asked, CommandOptions.ApprovalTimeout),
        { Run: { Status: CommandRunStatus.WaitingApproval } run } => PendingDecisionList.FromRun(run, CommandOptions.ApprovalTimeout),
        _ => null,
    };

    /// <summary>The terminals with a lane, in the order of the lane heads.</summary>
    [Parameter]
    public IReadOnlyList<Waymark.Core.Commands.Terminal> Lanes { get; set; } = [];

    /// <summary>The colour, word and row class of a verdict, as the Waymark band shows it.</summary>
    public static (StatusState State, string Text, string Css) VerdictView(LineVerdict verdict) => verdict switch
    {
        LineVerdict.Passed => (StatusState.Healthy, "Passed", "passed"),
        LineVerdict.Approved => (StatusState.Healthy, "Approved", "passed"),
        LineVerdict.Held => (StatusState.Attention, "Held for you", "held"),
        LineVerdict.Refused => (StatusState.Failed, "Refused", "refused"),
        LineVerdict.Failed => (StatusState.Failed, "Failed", "failed"),
        LineVerdict.Denied => (StatusState.Off, "Denied", "denied"),
        _ => (StatusState.Working, "Notice", "notice"),
    };

    /// <summary>The class of a lane cell: the running line, its start or end, a crash cross, or an error dot.</summary>
    public static string LaneCss(LaneMark mark) => mark switch
    {
        LaneMark.Running => "running",
        LaneMark.Started => "started",
        LaneMark.Ended => "ended",
        LaneMark.Crashed => "crashed",
        LaneMark.Errors => "errors",
        _ => string.Empty,
    };

    // A run that started can be watched; one that waits for you or was denied printed nothing.
    private CommandRun? Watchable => Item.Run is { Status: not (CommandRunStatus.WaitingApproval or CommandRunStatus.Denied) } run ? run : null;

    private void ShowView(CallDetail view) => _view = view;

    protected override async Task OnParametersSetAsync()
    {
        // Each time the line opens, a call that ran a command starts on its terminal, one that gave an agent work on that agent, any other on what
        // Claude saw. A call on its way learns its agent's task a moment later: an open line then goes on to it.
        var hasWork = AgentTasks.Count > 0;
        if (Expanded && (!_wasExpanded || (hasWork && !_hadWork && _view == CallDetail.InputOutput)))
        {
            _view = Watchable is not null ? CallDetail.Terminal : hasWork ? CallDetail.Agent : CallDetail.InputOutput;
        }

        _hadWork = hasWork;
        _wasExpanded = Expanded;
        if (!Expanded || Item.CallId is not { } id || _loadedCall == id)
        {
            return;
        }

        _loadedCall = id;
        _loading = true;
        _error = null;
        try
        {
            var payload = await Audit.GetPayloadAsync(id, Cancel);
            var output = payload is null ? null : await Audit.GetPayloadOutputAsync(id, Cancel);
            if (Item.CallId != id)
            {
                return;
            }

            _input = payload?.Input;
            var text = output ?? string.Empty;
            _outputCut = text.Length > ShownOutputChars;
            if (_outputCut)
            {
                var cut = char.IsHighSurrogate(text[ShownOutputChars - 1]) ? ShownOutputChars - 1 : ShownOutputChars;
                text = text[..cut];
            }

            _output = RedactionMarkup.Split(text);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "The input and output of call {Id} could not be loaded", id);
            _error = "The input and output could not be loaded.";
            _loadedCall = null;
        }
        finally
        {
            _loading = false;
        }
    }

    private void OpenDetails()
    {
        if (Decision is { } decision)
        {
            Tray.OpenDetails(decision.Ref);
        }
    }

    private async Task DecideAsync(bool approve)
    {
        if (_busy || Decision is not { } decision)
        {
            return;
        }

        _busy = true;
        _approving = approve;
        try
        {
            // No snackbar: the line itself shows the decision (Approved, then running and done; or Denied).
            await Decisions.DecideAsync(decision.Ref, decision.Title, approve, announce: false);
        }
        finally
        {
            _busy = false;
        }
    }

    // What the stop icon says: what it ends, and how a program in a terminal is ended.
    private static string StopLabel(CommandRun run) =>
        run.TerminalId is null
            ? $"Stop this command ({LineView.CommandGist(run.CommandLine)})"
            : $"Stop this program in its terminal ({LineView.CommandGist(run.CommandLine)}): Ctrl+C first, then it is ended";

    // Ends the run as the owner, the same as Stop in the Console (audited, recorded as stopped by the owner). The icon spins, then ticks; the line
    // itself turns to stopped when the run's end reaches the Home line. A run that ended on its own meanwhile needs nothing: the icon just rests.
    private async Task<bool?> StopAsync(long runId)
    {
        try
        {
            return await Runs.StopAsync(runId, Cancel) ? true : null;
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Run {RunId} could not be stopped from the Home line", runId);
            return false;
        }
    }
}

