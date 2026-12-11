using Waymark.Core.Text;

namespace Waymark.Modules.Commands.Reporting;

/// <summary>
/// How much of a command's output Claude gets without asking. A result is read again on every later turn of the conversation, so the default is
/// the least that answers the usual question (did it work, what failed), and cmd_output gives more on request. One place, so the run report,
/// the terminal report and cmd_output cannot drift apart.
/// </summary>
public static class ReportLimits
{
    /// <summary>Last lines of a successful run that has no parsed summary (no test totals, no findings): enough for a tool's own closing summary.</summary>
    public const int TailOnSuccess = 5;

    /// <summary>
    /// Last lines of a successful run whose output is what was asked for: a shell script and the operations that change nothing (git status, diff
    /// and log, info, list, ports). Five lines would force a second call for nearly every one of them.
    /// </summary>
    public const int TailWhenOutputIsTheAnswer = 20;

    /// <summary>Last lines of a failed run, after the parsed errors and failed tests: where an unparsed failure says why.</summary>
    public const int TailOnFailure = 15;

    /// <summary>Last lines of a run that is still going, or of a terminal program that is up: the state is in the first line.</summary>
    public const int TailWhileRunning = 5;

    /// <summary>Last lines of a terminal program with no sign yet that it is up: its output is the only clue to what it waits for.</summary>
    public const int TailWhileStarting = 15;

    /// <summary>Lines cmd_output returns when no number is asked for.</summary>
    public const int OutputLines = 40;

    /// <summary>Matching lines cmd_output returns for a grep when no number is asked for.</summary>
    public const int OutputGrepLines = 30;

    /// <summary>New lines a terminal read returns when no number is asked for.</summary>
    public const int TerminalReadLines = 40;

    /// <summary>Most lines one cmd_output or terminal read call returns.</summary>
    public const int MaxOutputLines = 500;

    /// <summary>Characters of one output line shown by default: the width code_grep uses.</summary>
    public const int LineChars = LineCut.DefaultChars;

    public const int MinLineChars = 40;

    /// <summary>Widest line cmd_output shows when asked: a whole stack trace or JSON document printed on one line.</summary>
    public const int MaxLineChars = 4_000;
}
