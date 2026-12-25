using System.Text;
using System.Text.RegularExpressions;

namespace Waymark.Host.Ui;

/// <summary>A run of text in an agent's reply: plain, bold (**x**) or code (`x`).</summary>
public sealed record ProseSpan(string Text, bool Bold = false, bool Code = false);

public enum ProseBlockKind
{
    Paragraph,
    Bullets,
    Numbered,
    Code,
    Table
}

/// <param name="Lines">A paragraph's lines (shown with line breaks), a list's items, the lines of code as written, or a table's rows as one line each.</param>
/// <param name="Start">The first number of a numbered list.</param>
public sealed record ProseBlock(ProseBlockKind Kind, IReadOnlyList<IReadOnlyList<ProseSpan>> Lines, int Start = 1)
{
    /// <summary>A table's rows of cells, the headings first, each as long as the headings; empty for every other kind.</summary>
    public IReadOnlyList<IReadOnlyList<IReadOnlyList<ProseSpan>>> Rows { get; init; } = [];
}

/// <summary>
/// The little Markdown models write in answers (bold, inline code, bullets, numbered items, headings, fenced code, tables) read into blocks the
/// page draws as text, never as HTML, so nothing a model writes can inject markup. Anything else stays as written.
/// </summary>
public static partial class AgentProse
{
    private const int MaxLength = 50_000;
    private const int MinMarks = 3;

    public static IReadOnlyList<ProseBlock> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var source = (text.Length > MaxLength ? text[..MaxLength] : text).ReplaceLineEndings("\n").Split('\n');
        var blocks = new List<ProseBlock>();
        var lines = new List<IReadOnlyList<ProseSpan>>();
        var kind = ProseBlockKind.Paragraph;
        var start = 1;

        void Flush()
        {
            if (lines.Count > 0)
            {
                blocks.Add(new ProseBlock(kind, [.. lines], start));
                lines.Clear();
            }
        }

        for (var i = 0; i < source.Length; i++)
        {
            var line = source[i].Trim();
            var fence = FenceOf(line);
            var table = fence == 0 && IsTableHead(source, i);
            if (line.Length == 0 || fence > 0 || table || IsRule(line))
            {
                Flush();
                kind = ProseBlockKind.Paragraph;
                if (fence > 0)
                {
                    i = ReadCode(source, i, fence, blocks);
                }
                else if (table)
                {
                    i = ReadTable(source, i, blocks);
                }

                continue;
            }

            var (lineKind, number, body) = Classify(line);
            if (lineKind != kind || (lineKind != ProseBlockKind.Paragraph && lines.Count == 0))
            {
                Flush();
                kind = lineKind;
                start = number;
            }

            lines.Add(Inline(body));
        }

        Flush();
        return blocks;
    }

    /// <summary>Bold and code runs of one line; a marker without its closing partner stays as text.</summary>
    public static IReadOnlyList<ProseSpan> Inline(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var spans = new List<ProseSpan>();
        var plain = new StringBuilder();

        void FlushPlain()
        {
            if (plain.Length > 0)
            {
                spans.Add(new ProseSpan(plain.ToString()));
                plain.Clear();
            }
        }

        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == '`')
            {
                var end = line.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    FlushPlain();
                    spans.Add(new ProseSpan(line[(i + 1)..end], Code: true));
                    i = end + 1;
                    continue;
                }
            }
            else if (string.CompareOrdinal(line, i, "**", 0, 2) == 0)
            {
                var end = line.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushPlain();
                    spans.AddRange(Inline(line[(i + 2)..end]).Select(span => span with { Bold = true }));
                    i = end + 2;
                    continue;
                }
            }

            plain.Append(line[i]);
            i++;
        }

        FlushPlain();
        return spans;
    }

    /// <summary>The text with the markers taken out, on one line: for a single-line preview.</summary>
    public static string Plain(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var parts = Parse(text).SelectMany(block => block.Lines.Select(line => string.Concat(line.Select(span => span.Text)).Trim())).Where(line => line.Length > 0);
        return string.Join(" ", parts);
    }

    /// <summary>The number of backticks that open a block of code on this line; 0 when it opens none, like code within a sentence.</summary>
    private static int FenceOf(string line)
    {
        var marks = line.Length - line.TrimStart('`').Length;
        return marks >= MinMarks && line.IndexOf('`', marks) < 0 ? marks : 0;
    }

    /// <summary>Adds the code after an opening fence and returns the index of its last line. Without a closing fence (a reply that was cut) the rest is code.</summary>
    private static int ReadCode(string[] source, int at, int fence, List<ProseBlock> blocks)
    {
        // A block inside a list item is indented as a whole: what the fence is indented by is not part of the code.
        var indent = source[at].Length - source[at].TrimStart().Length;
        var code = new List<IReadOnlyList<ProseSpan>>();
        var empty = true;
        var i = at + 1;
        for (; i < source.Length; i++)
        {
            var line = source[i];
            var trimmed = line.Trim();
            if (trimmed.Length >= fence && trimmed.All(c => c == '`'))
            {
                break;
            }

            var skip = Math.Min(indent, line.Length - line.TrimStart().Length);
            code.Add([new ProseSpan(line[skip..].TrimEnd(), Code: true)]);
            empty &= trimmed.Length == 0;
        }

        if (!empty)
        {
            blocks.Add(new ProseBlock(ProseBlockKind.Code, code));
        }

        return i;
    }

    /// <summary>True for a line of headings with the line of dashes below it that makes them a table.</summary>
    private static bool IsTableHead(string[] source, int at)
    {
        if (at + 1 >= source.Length || !source[at].Contains('|', StringComparison.Ordinal))
        {
            return false;
        }

        var below = source[at + 1].Trim();
        return below.Contains('-', StringComparison.Ordinal)
            && below.Contains('|', StringComparison.Ordinal)
            && below.All(c => c is '|' or '-' or ':' or ' ')
            && Cells(below).Count == Cells(source[at]).Count;
    }

    /// <summary>Adds the table that starts here and returns the index of its last line.</summary>
    private static int ReadTable(string[] source, int at, List<ProseBlock> blocks)
    {
        var head = Cells(source[at]);
        var rows = new List<IReadOnlyList<IReadOnlyList<ProseSpan>>> { Row(head, head.Count) };
        var i = at + 2;
        for (; i < source.Length && source[i].Contains('|', StringComparison.Ordinal); i++)
        {
            rows.Add(Row(Cells(source[i]), head.Count));
        }

        // One line per row as well, for a preview without columns.
        blocks.Add(new ProseBlock(ProseBlockKind.Table, [.. rows.Select(row => (IReadOnlyList<ProseSpan>)[.. row.SelectMany(cell => cell.Append(new ProseSpan(" ")))])]) { Rows = rows });
        return i - 1;
    }

    private static IReadOnlyList<IReadOnlyList<ProseSpan>> Row(List<string> cells, int width) =>
        [.. Enumerable.Range(0, width).Select(column => column < cells.Count ? Inline(cells[column]) : [])];

    /// <summary>The cells of a table's line; <c>\|</c> is a bar within a cell.</summary>
    private static List<string> Cells(string line)
    {
        var text = line.Trim();
        if (text.StartsWith('|'))
        {
            text = text[1..];
        }

        if (text.EndsWith('|') && !text.EndsWith("\\|", StringComparison.Ordinal))
        {
            text = text[..^1];
        }

        var cells = new List<string>();
        var cell = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == '|')
            {
                cell.Append('|');
                i++;
            }
            else if (text[i] == '|')
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
            }
            else
            {
                cell.Append(text[i]);
            }
        }

        cells.Add(cell.ToString().Trim());
        return cells;
    }

    /// <summary>A line of dashes, stars or underscores only parts two passages, as a blank line does.</summary>
    private static bool IsRule(string line) => line.Length >= MinMarks && line[0] is '-' or '*' or '_' && line.All(c => c == line[0]);

    private static (ProseBlockKind Kind, int Number, string Body) Classify(string line)
    {
        if (line.Length > 2 && line[0] is '-' or '*' or '•' && line[1] == ' ')
        {
            return (ProseBlockKind.Bullets, 1, line[2..].TrimStart());
        }

        if (NumberedItem().Match(line) is { Success: true } numbered)
        {
            return (ProseBlockKind.Numbered, int.Parse(numbered.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture), line[numbered.Length..]);
        }

        if (Heading().Match(line) is { Success: true } heading)
        {
            var title = line[heading.Length..];
            return (ProseBlockKind.Paragraph, 1, title.Contains("**", StringComparison.Ordinal) ? title : $"**{title}**");
        }

        return (ProseBlockKind.Paragraph, 1, line);
    }

    [GeneratedRegex(@"^(\d{1,3})[.)]\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex NumberedItem();

    [GeneratedRegex(@"^#{1,6}\s+(?=\S)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Heading();
}
