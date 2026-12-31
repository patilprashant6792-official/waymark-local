using System.Text;
using System.Text.RegularExpressions;
using Waymark.Core.Agents;
using Waymark.Host.Ui;

namespace Waymark.Host.Agents;

/// <summary>
/// Reads out of a finished answer what the trail needs: whether it says that nothing is new, and the points it leaves for the owner under the heading
/// every agent is told to use (<see cref="AgentReportRules.OwnerHeading"/>). Models write headings in several ways, so a mark, bold or plain text, with or
/// without a colon, all count. What cannot be read stays where it is: the whole answer is always kept. Pure.
/// </summary>
public static partial class AgentReportReader
{
    // What agents wrote before they were told one heading; some still will.
    private static readonly string[] Headings = [AgentReportRules.OwnerHeading, "Left for the owner"];

    // An agent that keeps the heading with nothing below it says so in one of these.
    private static readonly HashSet<string> Nothings = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "nothing", "n/a", "no", "nothing new", "nothing open", "none open", "nothing for the owner", "none for the owner", "nothing left", "nothing to decide",
        "nothing this time", "nothing this run", "none this time", "none this run",
    };

    /// <summary>Whether the answer begins with the line of a run that found nothing.</summary>
    public static bool SaysNothingNew(string? answer)
    {
        var first = (answer ?? string.Empty).Split('\n').Select(line => Plain(line)).FirstOrDefault(line => line.Length > 0);
        return first is not null
            && (first.StartsWith(AgentReportRules.QuietLine, StringComparison.OrdinalIgnoreCase)
                || string.Equals(first, AgentReportRules.QuietLine.TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// An update for the wall from an answer whose agent handed in none: its first sentence as the title, the answer as the text. The line of a run that
    /// found nothing is passed over: whether it did is for <see cref="AgentReportRules.ChangedNothing"/> to say. Null when no other words are left.
    /// </summary>
    public static AgentUpdate? Update(string? answer)
    {
        if (AgentTrailView.Lead(answer) is not { } lead || SaysNothingNew(lead))
        {
            return null;
        }

        var end = lead.IndexOf(". ", StringComparison.Ordinal);
        return new AgentUpdate(WallRules.Cut(end > 0 ? lead[..end] : lead.TrimEnd('.'), WallRules.MaxTitleChars), WallRules.Cut(answer!.Trim(), WallRules.MaxBodyChars));
    }

    /// <summary>The points left for the owner, each on one line without its marks, the same one once; none when the answer has no such part.</summary>
    public static IReadOnlyList<string> Points(string? answer)
    {
        var found = new List<string>();
        var current = new StringBuilder();
        var fenced = false;
        // How far in the heading stands while its part is being read; null outside it.
        int? inside = null;
        int? itemIndent = null;
        var gap = false;

        foreach (var raw in (answer ?? string.Empty).ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                gap = true;
                continue;
            }

            if (fenced)
            {
                continue;
            }

            if (line.Length == 0)
            {
                gap = true;
                continue;
            }

            var indent = raw.Length - raw.TrimStart().Length;
            var item = ItemMark().Match(line);
            var body = item.Success ? line[item.Length..].Trim() : line;
            if (OwnerPart(body) is { } rest)
            {
                Close();
                inside = item.Success ? indent : -1;
                itemIndent = null;
                gap = false;
                Add(rest);
                Close();
                continue;
            }

            if (inside is not { } heading)
            {
                continue;
            }

            // The part ends at the next heading, a rule, or an item beside the one the heading stood in.
            if (IsHeading(line) || IsRule(line) || (item.Success && indent <= heading))
            {
                Close();
                inside = null;
                continue;
            }

            if (item.Success && (itemIndent is null || indent <= itemIndent))
            {
                Close();
                itemIndent = indent;
                Add(body);
            }
            else if (item.Success || !gap || (itemIndent is { } at && indent > at))
            {
                // A line that belongs to the point above it: wrapped, or a smaller item below it.
                Add(body);
            }
            else if (itemIndent is null && current.Length == 0)
            {
                Add(body);
            }
            else
            {
                Close();
                inside = null;
            }

            gap = false;
        }

        Close();
        return [.. found.DistinctBy(AgentReportRules.KeyOf).Take(AgentReportRules.MaxPointsPerRun)];

        void Add(string text)
        {
            if (text.Length > 0)
            {
                current.Append(current.Length > 0 ? " " : string.Empty).Append(text);
            }
        }

        void Close()
        {
            var text = Plain(current.ToString());
            current.Clear();
            if (text.Length > 0 && !IsNothing(text))
            {
                found.Add(Fit(text));
            }
        }
    }

    /// <summary>What follows the heading on its own line, empty when it stands alone; null when the line is not the heading.</summary>
    private static string? OwnerPart(string line)
    {
        var text = HeadingMark().Replace(line, string.Empty);
        var plain = Plain(text);
        foreach (var heading in Headings)
        {
            if (!plain.StartsWith(heading, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = plain[heading.Length..].TrimStart();
            if (rest.Length == 0)
            {
                return string.Empty;
            }

            // "For the owner: decide X" is the heading with its point; "For the owner this means" is a sentence.
            if (rest[0] is ':' or '-' or '\u2013' or '\u2014')
            {
                return rest[1..].Trim();
            }
        }

        return null;
    }

    private static bool IsHeading(string line) =>
        HeadingMark().IsMatch(line) || (line.TrimEnd(':') is { Length: > 4 } bold && bold.StartsWith("**", StringComparison.Ordinal) && bold.IndexOf("**", 2, StringComparison.Ordinal) == bold.Length - 2);

    private static bool IsRule(string line) => line.Length >= 3 && line[0] is '-' or '*' or '_' && line.All(c => c == line[0]);

    private static bool IsNothing(string text)
    {
        var words = text.TrimEnd('.', '!', ' ');
        return Nothings.Contains(words) || text.StartsWith("None.", StringComparison.OrdinalIgnoreCase) || text.StartsWith("None:", StringComparison.OrdinalIgnoreCase);
    }

    // Bold and code marks taken out and the spaces evened, so a point reads as one plain sentence.
    private static string Plain(string text) =>
        string.Join(' ', string.Concat(AgentProse.Inline(HeadingMark().Replace(text.Trim(), string.Empty)).Select(span => span.Text)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Fit(string text)
    {
        if (text.Length <= AgentReportRules.MaxPointChars)
        {
            return text;
        }

        var keep = AgentReportRules.MaxPointChars - 1;
        return text[..(char.IsHighSurrogate(text[keep - 1]) ? keep - 1 : keep)] + "\u2026";
    }

    [GeneratedRegex(@"^(?:[-*\u2022]|\d{1,3}[.)])\s+(?:\[[ xX]\]\s+)?", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex ItemMark();

    [GeneratedRegex(@"^#{1,6}\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex HeadingMark();
}
