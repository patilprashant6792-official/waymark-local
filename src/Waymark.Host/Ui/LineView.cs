using System.Globalization;
using Waymark.Core.Commands;
using Waymark.Core.Tools;

namespace Waymark.Host.Ui;

/// <summary>
/// Where a line is on its way across: the machine works on it, it waits at the line for the owner, it came back done or failed, a rule refused
/// it, the owner denied it, or the machine told Claude something. The Home line draws and animates each phase differently.
/// </summary>
public enum LinePhase
{
    Processing,
    Held,
    Done,
    Failed,
    Refused,
    Denied,
    Notice,
}

/// <summary>Where a call worked: a workspace, the computer itself (system shell), a package, a terminal event, or Waymark itself.</summary>
public enum LineCategory
{
    Workspace,
    System,
    Package,
    Terminal,
    Waymark,
}
/// <summary>
/// What one line of the Home line shows, so the row stays markup: the workspace chip on the left, the reason Claude gave on its connector, the word
/// in the Waymark band, and on the machine side what the call acted on and how it ended.
/// </summary>
public static class LineView
{
    /// <summary>The chip of a call outside any workspace: a system shell script, a question about the computer.</summary>
    public const string SystemScope = "system";

    private const string ThisComputer = "this computer";
    private const int CommandChars = 80;

    // The words of the Waymark band, one per state; the band shows each as an icon with the word in its tooltip.
    public const string PassedGate = "Passed";
    public const string ApprovedGate = "Approved";
    public const string RunningGate = "Running";
    public const string HeldGate = "Held for you";
    public const string RefusedGate = "Refused";
    public const string DeniedGate = "Denied";
    public const string NoticeGate = "Notice";
    public const string FailedGate = "Failed";

    /// <summary>The workspace the line belongs to, "system" for the computer itself, "terminal" for a terminal event, or empty when the call names none.</summary>
    public static string Scope(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Notice is not null)
        {
            return "terminal";
        }

        if (item.Run is { } run)
        {
            return run.WorkspaceId is null ? SystemScope : run.WorkspaceName;
        }

        if (string.Equals(item.Target, ThisComputer, StringComparison.Ordinal) || (string.Equals(item.Tool, "cmd_shell", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(item.Target)))
        {
            return SystemScope;
        }

        return item.Target ?? string.Empty;
    }

    /// <summary>
    /// What kind of place the call worked in, for the small icon at the start of its line, with the name its tooltip shows: a workspace (its
    /// name), the computer itself (a system shell script), a package (id and version), a terminal event, or Waymark itself (a call that names no
    /// workspace, such as the overview guide).
    /// </summary>
    public static (LineCategory Kind, string Name) Category(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Notice is { } notice)
        {
            return (LineCategory.Terminal, notice.TerminalName);
        }

        if (item.Tool.StartsWith("pkg_", StringComparison.Ordinal))
        {
            return (LineCategory.Package, string.IsNullOrWhiteSpace(item.Subject) || string.Equals(item.Subject, item.Target, StringComparison.Ordinal) ? string.Empty : item.Subject);
        }

        var scope = Scope(item);
        return scope switch
        {
            SystemScope => (LineCategory.System, string.Empty),
            "" => (LineCategory.Waymark, string.Empty),
            _ => (LineCategory.Workspace, scope),
        };
    }

    /// <summary>
    /// The tool family of a line, for its colour and icon: a line that started a command is a command even when it is named by its operation
    /// ("dotnet.test" while it waits); a terminal event is no tool call, so it has no family.
    /// </summary>
    public static ToolGroup Group(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Notice is not null)
        {
            return ToolGroup.Other;
        }

        return item.Run is not null ? ToolGroup.Commands : ToolGroups.Of(item.Tool);
    }

    /// <summary>The tooltip of a line's category icon.</summary>
    public static string CategoryTitle(LineCategory kind, string name) => kind switch
    {
        LineCategory.Workspace => $"Workspace {name}",
        LineCategory.System => "System shell: on the computer itself, outside every workspace",
        LineCategory.Package => name.Length == 0 ? "Package lookup" : $"Package {name}",
        LineCategory.Terminal => $"Terminal {name}: something it did on its own",
        _ => "Waymark itself: names no workspace",
    };

    /// <summary>The reason Claude gave, on one line; null when the call gave none. The row cuts it, its tooltip and the open line show all of it.</summary>
    public static string? Reason(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return string.IsNullOrWhiteSpace(item.Purpose) ? null : item.Purpose.ReplaceLineEndings(" ").Trim();
    }

    /// <summary>For a call that gave no reason: what it asked for, read from its own arguments; null when it gave a reason or there is nothing to say.</summary>
    public static string? Intent(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Reason(item) is null && !string.IsNullOrWhiteSpace(item.Intent) ? item.Intent : null;
    }

    public static LinePhase Phase(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Verdict switch
        {
            LineVerdict.Held => LinePhase.Held,
            LineVerdict.Refused => LinePhase.Refused,
            LineVerdict.Failed => LinePhase.Failed,
            LineVerdict.Denied => LinePhase.Denied,
            LineVerdict.Notice => LinePhase.Notice,
            LineVerdict.Running => LinePhase.Processing,
            _ => item.Run?.Status switch
            {
                // The call has not returned yet and its command waits for its turn or runs: still on the machine.
                CommandRunStatus.Queued or CommandRunStatus.Running when item.CallId is null => LinePhase.Processing,
                CommandRunStatus.Failed or CommandRunStatus.TimedOut => LinePhase.Failed,
                _ => LinePhase.Done,
            },
        };
    }

    /// <summary>The row class of a phase.</summary>
    public static string Css(LinePhase phase) => phase switch
    {
        LinePhase.Processing => "processing",
        LinePhase.Held => "held",
        LinePhase.Done => "done",
        LinePhase.Failed => "failed",
        LinePhase.Refused => "refused",
        LinePhase.Denied => "denied",
        _ => "notice",
    };

    /// <summary>
    /// The word in the Waymark band. It follows the whole journey, not only the decision at the line: a call that passed but whose command failed
    /// says Failed in the band too, so the band and the red line never disagree.
    /// </summary>
    public static string Gate(LineItem item, LinePhase phase)
    {
        ArgumentNullException.ThrowIfNull(item);
        return phase switch
        {
            LinePhase.Held => HeldGate,
            LinePhase.Refused => RefusedGate,
            LinePhase.Denied => DeniedGate,
            LinePhase.Notice => NoticeGate,
            LinePhase.Failed => FailedGate,
            LinePhase.Processing => item.Verdict == LineVerdict.Approved ? ApprovedGate : RunningGate,
            _ when item.Verdict == LineVerdict.Approved => ApprovedGate,
            _ => PassedGate,
        };
    }

    /// <summary>
    /// Whether the line offers Stop: its command waits for its turn or runs (a program in a terminal included, which keeps running after its call came
    /// back). A command that waits for the owner is decided with Approve or Deny instead, and an ended one has nothing to stop.
    /// </summary>
    public static bool CanStop(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Notice is null && item.Run is { Status: CommandRunStatus.Queued or CommandRunStatus.Running };
    }
    /// <summary>
    /// How long the call took, shown right-aligned on the machine side: the command's own run time when it started one, otherwise the call's.
    /// Null while it is still on the machine, while it is held, and when nothing ran.
    /// </summary>
    public static string? Took(LineItem item, LinePhase phase)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (phase is LinePhase.Processing or LinePhase.Held or LinePhase.Refused or LinePhase.Denied or LinePhase.Notice)
        {
            return null;
        }

        if (item.Run is { StartedUtc: { } from, EndedUtc: { } to } && to > from)
        {
            return DisplayFormat.Duration((int)Math.Min(int.MaxValue, (to - from).TotalMilliseconds));
        }

        return item.DurationMs is { } ms ? DisplayFormat.Duration(ms) : null;
    }

    /// <summary>
    /// What the call acted on: the command it runs (its gist), the file or package it read, the terminal of an event. Empty when that is only the
    /// workspace.
    /// </summary>
    public static string Subject(LineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Run is { } run && !string.IsNullOrWhiteSpace(run.CommandLine))
        {
            // A script is shown as written; a typed command by its gist, since its options and full paths are Waymark's, not Claude's.
            return run.Tier == CommandTier.Shell ? TerminalView.ShortCommand(run.CommandLine, CommandChars) : CommandGist(run.CommandLine);
        }

        var subject = item.Subject;
        return string.IsNullOrWhiteSpace(subject) || string.Equals(subject, Scope(item), StringComparison.Ordinal) || string.Equals(subject, ThisComputer, StringComparison.Ordinal)
            ? string.Empty
            : subject;
    }

    /// <summary>
    /// The words of a command that say what it does, without its options and with paths by their last part:
    /// "git --no-pager -c core.fsmonitor=false diff --stat -- src/Waymark.Host/Ui" → "git diff Ui",
    /// "dotnet build --no-incremental /Users/me/x/Waymark.Core.csproj -v minimal" → "dotnet build Waymark.Core.csproj".
    /// </summary>
    public static string CommandGist(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var firstLine = commandLine.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        var words = new List<string>();
        var skipNext = false;
        foreach (var raw in firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim('"', '\'');
            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            if (token.StartsWith('-'))
            {
                // "-v minimal", "-c key=value": a one-letter option takes the next word as its value.
                skipNext = token.Length == 2 && char.IsAsciiLetter(token[1]);
                continue;
            }

            if (token.Length == 0 || token.Contains('=', StringComparison.Ordinal))
            {
                continue;
            }

            var trimmed = token.TrimEnd('/', '\\');
            var cut = trimmed.LastIndexOfAny(['/', '\\']);
            words.Add(cut >= 0 && cut < trimmed.Length - 1 ? trimmed[(cut + 1)..] : trimmed);
            if (words.Count == 5)
            {
                break;
            }
        }

        var gist = string.Join(' ', words);
        return gist.Length == 0 ? TerminalView.ShortCommand(commandLine, CommandChars) : gist;
    }

    /// <summary>How the call is doing or how it ended, in a few words, never the reason Claude gave (that rides on the Claude side).</summary>
    public static string Outcome(LineItem item, LinePhase phase)
    {
        ArgumentNullException.ThrowIfNull(item);
        var run = item.Run;
        switch (phase)
        {
            case LinePhase.Processing:
                return run?.Status switch
                {
                    CommandRunStatus.Queued => item.Verdict == LineVerdict.Approved ? "approved, waiting for its turn" : "waiting for its turn",
                    CommandRunStatus.Running => item.Verdict == LineVerdict.Approved ? "approved, running" : "running",
                    _ => "working on it",
                };
            case LinePhase.Held:
                return "held: nothing has run";
            case LinePhase.Notice:
            case LinePhase.Refused:
            case LinePhase.Failed when run is null:
                return item.What;
            case LinePhase.Denied:
                return run?.DecidedBy is null ? "denied while it waited, nothing ran" : "denied by you, nothing ran";
        }

        var took = item.DurationMs is { } ms ? DisplayFormat.Duration(ms) : null;
        if (run is not null)
        {
            var end = run.Status switch
            {
                CommandRunStatus.Queued or CommandRunStatus.Running when run.TerminalId is not null => "running in a terminal",
                CommandRunStatus.Queued or CommandRunStatus.Running => "still running",
                CommandRunStatus.Succeeded => run.ExitCode is { } ok ? string.Create(CultureInfo.InvariantCulture, $"exit {ok}") : "done",
                CommandRunStatus.Failed => run.ExitCode is { } code ? string.Create(CultureInfo.InvariantCulture, $"failed, exit {code}") : "failed",
                CommandRunStatus.TimedOut => "timed out",
                CommandRunStatus.Cancelled => "stopped",
                _ => "done",
            };
            var ran = run.StartedUtc is { } from && run.EndedUtc is { } to && to > from ? DisplayFormat.Duration((int)Math.Min(int.MaxValue, (to - from).TotalMilliseconds)) : null;
            return ran is null ? end : $"{end} · {ran}";
        }

        if (phase == LinePhase.Failed)
        {
            return item.What;
        }

        return took is null ? "done" : $"done · {took}";
    }
}
