using Waymark.Core.Commands;
using Waymark.Core.Text;
using Waymark.Modules.Commands.Execution;
using Waymark.Modules.Commands.Reporting;

namespace Waymark.Tests.Commands;

/// <summary>
/// cmd_output returns a small window by default, cuts every line to one width (a grep match to a window around the match) and always says how
/// to read what it left out.
/// </summary>
public sealed class OutputViewTests
{
    private const int MaxChars = 100_000;

    [Fact]
    public void TheDefaultWindowIsSmallAndBounded()
    {
        Assert.Equal(40, OutputView.Count(null, grep: false));
        Assert.Equal(30, OutputView.Count(null, grep: true));
        Assert.Equal(1, OutputView.Count(0, grep: false));
        Assert.Equal(500, OutputView.Count(9_999, grep: true));
        Assert.Equal(120, OutputView.Count(120, grep: false));
    }

    [Fact]
    public void TheDefaultWidthIsTheOneCodeGrepUsesAndBounded()
    {
        Assert.Equal(LineCut.DefaultChars, OutputView.Width(null));
        Assert.Equal(40, OutputView.Width(1));
        Assert.Equal(4_000, OutputView.Width(1_000_000));
        Assert.Equal(1_000, OutputView.Width(1_000));
    }

    [Fact]
    public void TrailingEmptyLinesAreNotOutput()
    {
        Assert.Equal(["a", string.Empty, "b"], OutputView.Lines("a\r\n\r\nb\r\n\n\n"));
        Assert.Empty(OutputView.Lines(string.Empty));
    }

    [Fact]
    public void WithNoOptionTheLastLinesAreShown()
    {
        var view = Window(Numbered(100), fromLine: null, count: OutputView.Count(null, grep: false));

        Assert.Equal("Run #7 (Succeeded) - lines 61-100 of 100:", view[0]);
        Assert.Equal("    61 | line 61", view[1]);
        Assert.Equal("   100 | line 100", view[^1]);
        Assert.Equal(41, view.Length);
    }

    [Fact]
    public void AWindowFromALineSaysWhereTheNextOneStarts()
    {
        var view = Window(Numbered(100), fromLine: 1, count: 10);

        Assert.Equal("Run #7 (Succeeded) - lines 1-10 of 100:", view[0]);
        Assert.Equal("    10 | line 10", view[10]);
        Assert.Equal("(more after: fromLine=11)", view[^1]);
    }

    [Fact]
    public void TheLastWindowHasNoPointer()
    {
        var view = Window(Numbered(100), fromLine: 95, count: 10);

        Assert.Equal("Run #7 (Succeeded) - lines 95-100 of 100:", view[0]);
        Assert.Equal("   100 | line 100", view[^1]);
    }

    [Fact]
    public void ALineThatDoesNotExistIsNamed()
    {
        var view = Window(Numbered(5), fromLine: 9, count: 10);

        Assert.Equal(["Run #7 (Succeeded) - there is no line 9; the output has 5 lines."], view);
    }

    [Fact]
    public void AnEmptyOutputSaysSo()
    {
        var view = Window([], fromLine: null, count: 40);

        Assert.Equal(["Run #7 (Succeeded) - there is no line 1; the output has 0 lines."], view);
    }

    [Fact]
    public void ALongLineIsCutAndTheReplySaysHowToSeeMore()
    {
        var view = Window(["short", new string('x', 5_000)], fromLine: 1, count: 10);

        Assert.Equal("     2 | " + new string('x', 240) + LineCut.Ellipsis, view[2]);
        Assert.Equal("(… marks a line cut to 240 characters; width (up to 4000) shows more of it)", view[^1]);
    }

    [Fact]
    public void AWiderWidthShowsMoreOfTheLine()
    {
        var all = new List<string> { new string('x', 3_000) };

        var view = OutputView.Window(7, CommandRunStatus.Succeeded, false, all, 1, 10, OutputView.Width(4_000), MaxChars).Split('\n');

        Assert.Equal("     1 | " + new string('x', 3_000), view[1]);
        Assert.Equal(2, view.Length);
    }

    [Fact]
    public void WithoutALongLineThereIsNoNote()
    {
        var view = Window(Numbered(3), fromLine: 1, count: 10);

        Assert.DoesNotContain(view, l => l.Contains("marks a line cut", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "(the command is still running; call again for newer lines)")]
    [InlineData(true, "(it keeps running in a terminal; cmd_terminal(action='read') gives only the lines that are new since your last read)")]
    public void ARunThatIsStillGoingSaysSo(bool inTerminal, string note)
    {
        var view = OutputView.Window(7, CommandRunStatus.Running, inTerminal, Numbered(3), null, 10, 240, MaxChars).Split('\n');

        Assert.Equal("Run #7 (Running) - lines 1-3 of 3:", view[0]);
        Assert.Equal(note, view[^1]);
    }

    [Fact]
    public void GrepShowsOnlyMatchingLinesInAnyLetterCase()
    {
        var all = new List<string> { "ok", "src/a.cs(3): error CS1002: ; expected", "ok", "ERROR: build failed" };

        var view = Grep(all, "error", fromLine: null, count: 30);

        Assert.Equal(
            [
                "Run #7 (Failed) - 2 of 4 lines contain 'error' (showing 2):",
                "     2 | src/a.cs(3): error CS1002: ; expected",
                "     4 | ERROR: build failed",
            ],
            view);
    }

    [Fact]
    public void AGrepMatchDeepInAVeryLongLineStaysVisible()
    {
        var all = new List<string> { new string('a', 3_000) + " error CS0246 " + new string('b', 3_000) };

        var view = Grep(all, "error CS", fromLine: null, count: 30);

        Assert.Contains("error CS0246", view[1], StringComparison.Ordinal);
        Assert.Equal("     1 | ".Length + 240 + 2, view[1].Length);
        Assert.StartsWith("(… marks a line cut to 240 characters", view[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void MoreGrepMatchesThanShownPointToTheNextOnes()
    {
        var all = Enumerable.Range(1, 50).Select(i => $"warning {i}").ToList();

        var view = Grep(all, "warning", fromLine: null, count: 10);

        Assert.Equal("Run #7 (Failed) - 50 of 50 lines contain 'warning' (showing 10):", view[0]);
        Assert.Equal("    10 | warning 10", view[10]);
        Assert.Equal("(40 more matches after: fromLine=11)", view[^1]);
    }

    [Fact]
    public void GrepFromALineSearchesFromThere()
    {
        var all = Enumerable.Range(1, 50).Select(i => $"warning {i}").ToList();

        var view = Grep(all, "warning", fromLine: 45, count: 10);

        Assert.Equal("Run #7 (Failed) - 6 of 50 lines contain 'warning' from line 45 (showing 6):", view[0]);
        Assert.Equal("    45 | warning 45", view[1]);
        Assert.Equal("    50 | warning 50", view[^1]);
    }

    [Fact]
    public void GrepWithNoMatchSaysZero()
    {
        var view = Grep(["ok", "fine"], "error", fromLine: null, count: 30);

        Assert.Equal(["Run #7 (Failed) - 0 of 2 lines contain 'error' (showing 0):"], view);
    }

    [Fact]
    public void ATerminalWindowKeepsItsLineNumbersAndCutsLongLines()
    {
        var read = new LogRead([new LogLine(120, "ready"), new LogLine(121, new string('x', 900))], 0, 300, 100, After: 179);

        var view = OutputView.Terminal(7, CommandRunStatus.Running, read, 119, null, 240, MaxChars).Split('\n');

        Assert.Equal(
            [
                "Run #7 (Running) - lines 120-121 of 300:",
                "   120 | ready",
                "   121 | " + new string('x', 240) + LineCut.Ellipsis,
                "(more after: fromLine=122)",
                "(lines before 100 are no longer stored: the log keeps only its newest files)",
                "(… marks a line cut to 240 characters; width (up to 4000) shows more of it)",
                "(it keeps running in a terminal; cmd_terminal(action='read') gives only the lines that are new since your last read)",
            ],
            view);
    }

    [Fact]
    public void ATerminalGrepCutsAroundTheMatch()
    {
        var read = new LogRead([new LogLine(8, new string('a', 900) + "Exception: boom" + new string('b', 900))], 0, 40, 1, After: 2);

        var view = OutputView.Terminal(7, CommandRunStatus.Failed, read, 0, "exception", 100, MaxChars).Split('\n');

        Assert.Equal("Run #7 (Failed) - 1 line(s) of 40 after line 0 contain 'exception', 2 more after the last one shown:", view[0]);
        Assert.Contains("Exception: boom", view[1], StringComparison.Ordinal);
        Assert.Equal("     8 | ".Length + 100 + 2, view[1].Length);
    }

    [Fact]
    public void AnEmptyTerminalReadNamesTheMissingLine()
    {
        var view = OutputView.Terminal(7, CommandRunStatus.Succeeded, new LogRead([], 0, 12, 1), 30, null, 240, MaxChars);

        Assert.Equal("Run #7 (Succeeded) - there is no line 31; the output has 12 lines.", view);
    }

    private static List<string> Numbered(int lines) => [.. Enumerable.Range(1, lines).Select(i => $"line {i}")];

    private static string[] Window(List<string> all, int? fromLine, int count) =>
        OutputView.Window(7, CommandRunStatus.Succeeded, false, all, fromLine, count, OutputView.Width(null), MaxChars).Split('\n');

    private static string[] Grep(List<string> all, string needle, int? fromLine, int count) =>
        OutputView.Grep(7, CommandRunStatus.Failed, false, all, needle, fromLine, count, OutputView.Width(null), MaxChars).Split('\n');
}
