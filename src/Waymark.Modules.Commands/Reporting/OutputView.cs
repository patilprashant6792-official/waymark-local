using System.Globalization;
using Waymark.Core.Commands;
using Waymark.Core.Text;
using Waymark.Core.Tools;
using Waymark.Modules.Commands.Execution;

namespace Waymark.Modules.Commands.Reporting;

/// <summary>
/// What cmd_output returns: a window of a run's output or the lines that contain a text, numbered, each line cut to one width so a build log
/// with very long lines cannot fill the reader's context. Every reply says how to get what it left out: the next lines, or more of a cut line.
/// </summary>
internal static class OutputView
{
    public static int Count(int? requested, bool grep) =>
        Math.Clamp(requested ?? (grep ? ReportLimits.OutputGrepLines : ReportLimits.OutputLines), 1, ReportLimits.MaxOutputLines);

    public static int Width(int? requested) => Math.Clamp(requested ?? ReportLimits.LineChars, ReportLimits.MinLineChars, ReportLimits.MaxLineChars);

    /// <summary>The output as lines, without the empty lines at its end.</summary>
    public static List<string> Lines(string plainOutput)
    {
        ArgumentNullException.ThrowIfNull(plainOutput);
        var all = plainOutput.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        while (all.Count > 0 && all[^1].Length == 0)
        {
            all.RemoveAt(all.Count - 1);
        }

        return all;
    }

    /// <summary>The last <paramref name="count"/> lines, or that many from <paramref name="fromLine"/> on.</summary>
    public static string Window(long runId, CommandRunStatus status, bool inTerminal, IReadOnlyList<string> all, int? fromLine, int count, int width, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(all);
        var invariant = CultureInfo.InvariantCulture;
        var output = new OutputBudget(maxChars);
        var first = fromLine is { } requested && requested >= 1 ? requested : Math.Max(1, all.Count - count + 1);
        var window = all.Skip(first - 1).Take(count).ToList();
        output.TryAppendLine(window.Count == 0
            ? string.Create(invariant, $"Run #{runId} ({status}) - there is no line {first}; the output has {all.Count} lines.")
            : string.Create(invariant, $"Run #{runId} ({status}) - lines {first}-{first + window.Count - 1} of {all.Count}:"));
        var anyCut = false;
        for (var i = 0; i < window.Count; i++)
        {
            anyCut |= IsCut(window[i], width);
            output.TryAppendLine(string.Create(invariant, $"{first + i,6} | {LineCut.Head(window[i], width)}"));
        }

        var last = first + window.Count - 1;
        if (window.Count > 0 && last < all.Count)
        {
            output.TryAppendLine(string.Create(invariant, $"(more after: fromLine={last + 1})"));
        }

        AppendClosing(output, status, inTerminal, anyCut, width);
        return output.Build().TrimEnd();
    }

    /// <summary>The first <paramref name="count"/> lines from <paramref name="fromLine"/> on that contain <paramref name="needle"/>, any letter case, each cut around the match.</summary>
    public static string Grep(long runId, CommandRunStatus status, bool inTerminal, IReadOnlyList<string> all, string needle, int? fromLine, int count, int width, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentException.ThrowIfNullOrEmpty(needle);
        var invariant = CultureInfo.InvariantCulture;
        var output = new OutputBudget(maxChars);
        var start = fromLine is { } requested && requested >= 1 ? requested : 1;
        var hits = all.Select((text, index) => (text, number: index + 1))
            .Where(x => x.number >= start && x.text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var shown = hits.Take(count).ToList();
        var from = start > 1 ? string.Create(invariant, $" from line {start}") : string.Empty;
        output.TryAppendLine(string.Create(invariant, $"Run #{runId} ({status}) - {hits.Count} of {all.Count} lines contain '{needle}'{from} (showing {shown.Count}):"));
        var anyCut = false;
        foreach (var (text, number) in shown)
        {
            anyCut |= IsCut(text, width, aroundMatch: true);
            output.TryAppendLine(string.Create(invariant, $"{number,6} | {LineCut.Around(text, needle, width)}"));
        }

        if (shown.Count < hits.Count)
        {
            output.TryAppendLine(string.Create(invariant, $"({hits.Count - shown.Count} more matches after: fromLine={shown[^1].number + 1})"));
        }

        AppendClosing(output, status, inTerminal, anyCut, width);
        return output.Build().TrimEnd();
    }

    /// <summary>Lines read from a terminal's log, which keep the numbers they had while the program ran.</summary>
    public static string Terminal(long runId, CommandRunStatus status, LogRead read, long since, string? needle, int width, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(read);
        var invariant = CultureInfo.InvariantCulture;
        var output = new OutputBudget(maxChars);
        if (needle is not null)
        {
            var more = read.After > 0 ? string.Create(invariant, $", {read.After} more after the last one shown") : string.Empty;
            output.TryAppendLine(string.Create(invariant, $"Run #{runId} ({status}) - {read.Lines.Count} line(s) of {read.Total} after line {since} contain '{needle}'{more}:"));
        }
        else
        {
            output.TryAppendLine(read.Lines.Count == 0
                ? string.Create(invariant, $"Run #{runId} ({status}) - there is no line {since + 1}; the output has {read.Total} lines.")
                : string.Create(invariant, $"Run #{runId} ({status}) - lines {read.Lines[0].Number}-{read.Lines[^1].Number} of {read.Total}:"));
        }

        var anyCut = false;
        foreach (var line in read.Lines)
        {
            anyCut |= IsCut(line.Text, width, aroundMatch: needle is not null);
            output.TryAppendLine(string.Create(invariant, $"{line.Number,6} | {(needle is null ? LineCut.Head(line.Text, width) : LineCut.Around(line.Text, needle, width))}"));
        }

        if (read.Lines.Count > 0 && read.After > 0)
        {
            output.TryAppendLine(string.Create(invariant, $"(more after: fromLine={read.Lines[^1].Number + 1})"));
        }

        if (read.OldestKept > 1)
        {
            output.TryAppendLine(string.Create(invariant, $"(lines before {read.OldestKept} are no longer stored: the log keeps only its newest files)"));
        }

        AppendClosing(output, status, inTerminal: true, anyCut, width);
        return output.Build().TrimEnd();
    }

    private static void AppendClosing(OutputBudget output, CommandRunStatus status, bool inTerminal, bool anyCut, int width)
    {
        if (anyCut)
        {
            output.TryAppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"({LineCut.Ellipsis} marks a line cut to {width} characters; width (up to {ReportLimits.MaxLineChars}) shows more of it)"));
        }

        if (status.IsActive())
        {
            output.TryAppendLine(inTerminal
                ? "(it keeps running in a terminal; cmd_terminal(action='read') gives only the lines that are new since your last read)"
                : "(the command is still running; call again for newer lines)");
        }
    }

    // LineCut.Head keeps the indentation and LineCut.Around drops it, so each is asked the way it cuts.
    private static bool IsCut(string text, int width, bool aroundMatch = false) =>
        (aroundMatch ? text.AsSpan().Trim() : text.AsSpan().TrimEnd()).Length > width;
}
