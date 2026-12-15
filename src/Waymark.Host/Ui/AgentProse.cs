using System.Text;
using System.Text.RegularExpressions;

namespace Waymark.Host.Ui;

/// <summary>A run of text in an agent's reply: plain, bold (**x**) or code (`x`).</summary>
public sealed record ProseSpan(string Text, bool Bold = false, bool Code = false);

public enum ProseBlockKind
{
    Paragraph,
    Bullets,
    Numbered
}

/// <param name="Lines">A paragraph's lines (shown with line breaks) or a list's items.</param>
/// <param name="Start">The first number of a numbered list.</param>
public sealed record ProseBlock(ProseBlockKind Kind, IReadOnlyList<IReadOnlyList<ProseSpan>> Lines, int Start = 1);

/// <summary>
/// The little Markdown models write in summaries (bold, inline code, bullets, numbered items, headings) read into blocks the page draws as
/// text, never as HTML, so nothing a model writes can inject markup. Anything else stays as written.
/// </summary>
public static partial class AgentProse
{
    private const int MaxLength = 50_000;

    public static IReadOnlyList<ProseBlock> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var source = text.Length > MaxLength ? text[..MaxLength] : text;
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

        foreach (var raw in source.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                Flush();
                kind = ProseBlockKind.Paragraph;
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

        var parts = Parse(text).SelectMany(block => block.Lines.Select(line => string.Concat(line.Select(span => span.Text))));
        return string.Join(" ", parts);
    }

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
