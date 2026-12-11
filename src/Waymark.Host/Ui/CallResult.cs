using System.Globalization;
using System.Text.RegularExpressions;

namespace Waymark.Host.Ui;

/// <summary>
/// What came back from a call, in a few words, read from the start of its kept output: "6 files · 10 matching lines", "lines 1–40 of 198",
/// "0 errors · 0 warnings", "82 results", "2 types · 8 methods". Like <see cref="CallIntent"/> on the Claude side it knows no tool: it reads the
/// counts the results already state (bold "Label: N" pairs, "N matches", "Lines a-b of n", "Results a-b of n", "Types (2)", "0 Error(s)"), and keeps
/// the two that matter most, errors and failures first. Nothing is shown when the output states no count.
/// </summary>
public static partial class CallResult
{
    /// <summary>How much of an output is read: the counts are in the first lines.</summary>
    public const int HeadChars = 1500;

    private const int MaxParts = 2;

    // The nouns a count may be about, the most telling first: what went wrong, what changed, what was found, then sizes.
    private static readonly string[] Nouns =
    [
        "error", "failed", "warning", "passed", "test", "replacement", "lines changed", "file", "match", "matching line", "result", "step",
        "commit", "type", "method", "member", "note", "flow", "symbol", "package", "run", "line",
    ];

    [GeneratedRegex(@"\*\*([A-Za-z][A-Za-z ]{0,30}):\*\*\s*([\d,]+)\b", RegexOptions.CultureInvariant, 200)]
    private static partial Regex BoldPair();

    [GeneratedRegex(@"\b([\d,]+)\s+(errors?|warnings?|tests?|passed|failed|replacements?|lines affected|matching lines?|match(?:es)?|files?|results?|steps?|commits?|types?|methods?|members?|notes?|flows?|symbols?|packages?|runs?|lines?)\b(?:\((?:e?s)\))?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex Phrase();

    [GeneratedRegex(@"^#+\s+([A-Za-z]+)\s*\((\d+)\)", RegexOptions.CultureInvariant | RegexOptions.Multiline, 200)]
    private static partial Regex HeadingCount();

    // The findings of a command report: "errors (3):", "warnings (12):".
    [GeneratedRegex(@"^(errors|warnings) \((\d+)\):", RegexOptions.CultureInvariant | RegexOptions.Multiline, 200)]
    private static partial Regex LabelCount();

    [GeneratedRegex(@"\bLines\s+(\d+)\s*-\s*(\d+)\s+of\s+([\d,]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex LineRange();

    [GeneratedRegex(@"\b(Results|Showing)\s+\d+\s*-\s*\d+\s+of\s+([\d,]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 200)]
    private static partial Regex ResultRange();

    /// <summary>The words for an output, or null when it states no count.</summary>
    public static string? Summarize(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var head = output.Length > HeadChars ? output[..HeadChars] : output;
        try
        {
            // A slice of a file says which part was read: that beats any count.
            if (LineRange().Match(head) is { Success: true } range)
            {
                return $"lines {range.Groups[1].Value}–{range.Groups[2].Value} of {range.Groups[3].Value}";
            }

            var found = new List<(int Rank, string Noun, long Count)>();
            void Add(string label, string count)
            {
                if (NounOf(label) is not { } noun || !long.TryParse(count.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                {
                    return;
                }

                if (found.All(item => item.Noun != noun))
                {
                    found.Add((Array.IndexOf(Nouns, noun), noun, value));
                }
            }

            foreach (Match pair in BoldPair().Matches(head))
            {
                Add(pair.Groups[1].Value, pair.Groups[2].Value);
            }

            if (ResultRange().Match(head) is { Success: true } results)
            {
                Add("results", results.Groups[2].Value);
            }

            foreach (Match heading in HeadingCount().Matches(head))
            {
                Add(heading.Groups[1].Value, heading.Groups[2].Value);
            }

            foreach (Match label in LabelCount().Matches(head))
            {
                Add(label.Groups[1].Value, label.Groups[2].Value);
            }

            // Loose phrases ("27 match(es)", "0 Error(s)", "6 files changed") count only on the output's own summary lines: its first lines, or a
            // line that starts with the count. Elsewhere they are content: a search hit's "7 methods", an example in a file's comments. A count in
            // quotes is an example too.
            var summary = SummaryLines(head);
            foreach (Match phrase in Phrase().Matches(summary))
            {
                if (phrase.Index > 0 && summary[phrase.Index - 1] is '"' or '“' or '\'' or '`')
                {
                    continue;
                }

                Add(phrase.Groups[2].Value, phrase.Groups[1].Value);
            }

            if (found.Count == 0)
            {
                return null;
            }

            return string.Join(" · ", found.OrderBy(item => item.Rank).Take(MaxParts).Select(item => Say(item.Count, item.Noun)));
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    // The output's summary: its first line with text, and any later line that starts with a count ("0 Error(s)", "6 files changed, ...") or a ✅ / ❌ status.
    private static string SummaryLines(string head)
    {
        var lines = head.ReplaceLineEndings("\n").Split('\n');
        var kept = new List<string>();
        var seen = 0;
        foreach (var line in lines)
        {
            var text = line.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            // A command report states its test totals on a "tests:" line; it shows no raw output under a parsed summary.
            if (seen++ == 0 || char.IsAsciiDigit(text[0]) || text[0] is '✅' or '❌' or '⛔' || text.StartsWith("tests:", StringComparison.Ordinal))
            {
                kept.Add(text);
            }
        }

        return string.Join('\n', kept);
    }

    // "Files with matches" → file, "Matching lines" → matching line, "Error(s)" → error, "lines affected" → lines changed; a label about pages,
    // versions or anything else unknown says nothing.
    private static string? NounOf(string label)
    {
        var text = label.Trim().ToLowerInvariant();
        if (text.StartsWith("page", StringComparison.Ordinal))
        {
            return null;
        }

        if (text is "lines affected")
        {
            return "lines changed";
        }

        if (text.StartsWith("matching line", StringComparison.Ordinal))
        {
            return "matching line";
        }

        var first = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        var singular = first switch
        {
            "matches" => "match",
            "passed" or "failed" => first,
            _ when first.EndsWith('s') => first[..^1],
            _ => first,
        };
        return Array.IndexOf(Nouns, singular) >= 0 ? singular : null;
    }

    private static string Say(long count, string noun)
    {
        var number = count.ToString("#,0", CultureInfo.InvariantCulture);
        if (noun is "passed" or "failed" or "lines changed")
        {
            return $"{number} {noun}";
        }

        var plural = count == 1 ? noun : noun switch
        {
            "match" => "matches",
            _ => noun + "s",
        };
        return $"{number} {plural}";
    }
}
