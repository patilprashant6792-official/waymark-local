using System.Globalization;
using Waymark.Core.Commands;
using Waymark.Modules.Commands.Policy;

namespace Waymark.Host.Ui;

/// <summary>The short lines on the approval card of a command: what stands there for every request, and what only when it tells the owner something. Pure, so it is tested alone.</summary>
public static class CommandApprovalText
{
    /// <summary>Under this many lines a script is shown whole; a longer one may shrink to what the window leaves and scrolls by itself.</summary>
    public const int ShortScriptLines = 8;

    /// <summary>Beside the risk chip of everything that starts code.</summary>
    public const string CodeCaution = "Runs with your user rights: it can read your keys and reach the internet. Read it first.";

    public const string ShellInputLine = "Claude wants to type this into the shell that runs in a terminal. It runs like a shell command, so read it as one.";

    public const string NoPurpose = "Claude gave no reason.";

    /// <summary>Why it asks, when that says more than that every script asks. Changed project files and a gate set to Ask are always named.</summary>
    public static string? AskLine(CommandRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return string.IsNullOrWhiteSpace(run.AskReason) || string.Equals(run.AskReason.Trim(), CommandPolicy.ShellAlwaysAsks, StringComparison.Ordinal)
            ? null
            : run.AskReason.Trim();
    }

    public static string Purpose(CommandRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return string.IsNullOrWhiteSpace(run.Purpose) ? NoPurpose : run.Purpose;
    }

    public static string Kind(CommandRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.Tier == CommandTier.Shell ? $"Shell script ({run.Shell})" : "Checked command, started without a shell";
    }

    /// <summary>What approving a program in a terminal allows beyond this start.</summary>
    public static string TerminalLine(CommandRun run, TimeSpan approvalAge)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.Tier == CommandTier.Shell
            ? "until you or Claude stop it. A shell script asks every time it starts."
            : $"until you or Claude stop it. Unchanged, Claude may start it again there for {approvalAge.TotalDays.ToString("0", CultureInfo.InvariantCulture)} days without asking.";
    }

    /// <summary>The lines of a script that hold something, counted as on its row in the tray.</summary>
    public static string Lines(string script)
    {
        var lines = PendingDecisionList.CountLines(script);
        return lines == 1 ? "1 line" : $"{lines.ToString(CultureInfo.InvariantCulture)} lines";
    }

    public static bool IsLong(string script)
    {
        ArgumentNullException.ThrowIfNull(script);
        return script.ReplaceLineEndings("\n").Count(c => c == '\n') >= ShortScriptLines;
    }
}
