using System.Text.RegularExpressions;

namespace Waymark.Host.Ui;

/// <summary>One piece of a text: plain text, or a marker Waymark put where a secret was.</summary>
public readonly record struct MarkupPart(string Text, bool IsMarker);

/// <summary>
/// Splits a kept output into plain text and the markers Waymark wrote in place of secrets (square brackets around 'redacted:' and a kind from the
/// pattern check, or 'secret:' and a name from the vault), so the Home line can highlight them. Only the markers are found; the text is never changed.
/// </summary>
public static partial class RedactionMarkup
{
    public static IReadOnlyList<MarkupPart> Split(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var parts = new List<MarkupPart>();
        var at = 0;
        foreach (Match match in Marker().Matches(text))
        {
            if (match.Index > at)
            {
                parts.Add(new MarkupPart(text[at..match.Index], false));
            }

            parts.Add(new MarkupPart(match.Value, true));
            at = match.Index + match.Length;
        }

        if (at < text.Length)
        {
            parts.Add(new MarkupPart(text[at..], false));
        }

        return parts;
    }

    /// <summary>How many markers the text holds.</summary>
    public static int Count(string? text) => string.IsNullOrEmpty(text) ? 0 : Marker().Count(text);

    [GeneratedRegex(@"\[(?:redacted|secret):[A-Za-z0-9_.\-]{1,64}\]", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Marker();
}
