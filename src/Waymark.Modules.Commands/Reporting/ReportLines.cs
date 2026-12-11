using System.Globalization;
using Waymark.Core.Commands;

namespace Waymark.Modules.Commands.Reporting;

/// <summary>
/// What a command report says about the command itself, and the part of the log Claude reads. The run's log starts with the shell script it
/// ran, so the owner's Console shows it; Claude wrote that script, so its report starts after it. The purpose and a shell script's text are
/// Claude's own words and are not echoed back, unless the owner edited the script before approving it.
/// </summary>
internal static class ReportLines
{
    /// <summary>The line the coordinator writes after an echoed shell script, before the program's own output.</summary>
    public const string OutputMarker = "# output";

    private const int MaxLineChars = 300;

    /// <summary>The program's output without the echoed shell script in front of it. Any other log is returned unchanged.</summary>
    public static string WithoutScriptEcho(string plainOutput)
    {
        ArgumentNullException.ThrowIfNull(plainOutput);
        var firstBreak = plainOutput.IndexOf('\n', StringComparison.Ordinal);
        if (firstBreak < 0 || !IsShellHeader(plainOutput[..firstBreak]))
        {
            return plainOutput;
        }

        var position = firstBreak + 1;
        while (position < plainOutput.Length)
        {
            var end = plainOutput.IndexOf('\n', position);
            var line = end < 0 ? plainOutput[position..] : plainOutput[position..end];
            if (string.Equals(line.TrimEnd('\r', ' '), OutputMarker, StringComparison.Ordinal))
            {
                return end < 0 ? string.Empty : plainOutput[(end + 1)..];
            }

            if (end < 0)
            {
                break;
            }

            position = end + 1;
        }

        // No marker: the log was cut before it; show it as it is rather than hide output.
        return plainOutput;
    }

    /// <summary>
    /// The lines that describe the command: a recipe's command line in short form (Waymark built it, so Claude has not seen it), a shell script
    /// only when the owner edited it, and the folder only when it is not the workspace's own.
    /// </summary>
    public static IEnumerable<string> About(CommandRun run, string? workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Tier != CommandTier.Shell)
        {
            yield return $"command: {ShortForm(run.CommandLine)}";
        }
        else if (EditedByOwner(run))
        {
            yield return $"command (edited by the owner before it ran): {FirstLine(run.CommandLine)}";
        }

        if (workspaceRoot is not null && !SameFolder(run.WorkingDirectory, workspaceRoot))
        {
            yield return $"folder: {run.WorkingDirectory}";
        }
    }

    public static bool EditedByOwner(CommandRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.OriginalCommand is not null && !string.Equals(run.OriginalCommand, run.CommandLine, StringComparison.Ordinal);
    }

    public static string FirstLine(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var index = commandLine.IndexOf('\n', StringComparison.Ordinal);
        var line = (index < 0 ? commandLine : commandLine[..index] + " (script continues)").Trim();
        return line.Length <= MaxLineChars ? line : line[..MaxLineChars] + "...";
    }

    /// <summary>A recipe's command line as its gist ("dotnet build Waymark.slnx"): Claude asked for the action, so the options Waymark added are noise.</summary>
    public static string ShortForm(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var gist = CommandWords.Gist(commandLine);
        return gist.Length == 0 ? FirstLine(commandLine) : gist;
    }

    /// <summary>
    /// The output without the "[exit code 0 - 1.2s]" line the coordinator writes at its end for the Console: the first line of a report already
    /// says how the run ended and how long it took. Any other last line is kept.
    /// </summary>
    public static string WithoutFooter(string plainOutput)
    {
        ArgumentNullException.ThrowIfNull(plainOutput);
        var end = plainOutput.AsSpan().TrimEnd().Length;
        if (end == 0)
        {
            return plainOutput;
        }

        var start = plainOutput.LastIndexOf('\n', end - 1) + 1;
        return IsFooter(plainOutput.AsSpan(start, end - start)) ? plainOutput[..start] : plainOutput;
    }

    // "[exit code 1 - 12.3s]", or a status in place of the exit code: "[timedout - 300.0s]".
    private static bool IsFooter(ReadOnlySpan<char> line)
    {
        if (line.Length < 6 || line[0] != '[' || !line.EndsWith("s]", StringComparison.Ordinal))
        {
            return false;
        }

        var dash = line.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dash < 2)
        {
            return false;
        }

        var what = line[1..dash];
        var seconds = line[(dash + 3)..^2];
        if (!double.TryParse(seconds, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }

        const string ExitCode = "exit code ";
        return what.StartsWith(ExitCode, StringComparison.Ordinal)
            ? int.TryParse(what[ExitCode.Length..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
            : what.IndexOfAnyExceptInRange('a', 'z') < 0;
    }

    // The header the coordinator writes before an echoed script: "<folder> $ # <shell>" (also ", keeps running in terminal <name>").
    private static bool IsShellHeader(string line) => line.Contains(" $ # ", StringComparison.Ordinal);

    private static bool SameFolder(string a, string b) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(a),
            Path.TrimEndingDirectorySeparator(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
