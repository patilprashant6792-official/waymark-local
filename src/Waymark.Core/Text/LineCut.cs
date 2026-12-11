namespace Waymark.Core.Text;

/// <summary>
/// Cuts one line of a tool result to a width, so a minified file, a build log or a stack trace on one line cannot fill the reader's context.
/// code_grep, cmd_output and the command reports share <see cref="DefaultChars"/>, so a line reads the same wherever it is shown. A cut is
/// always marked with <see cref="Ellipsis"/> on the side where text was left out.
/// </summary>
public static class LineCut
{
    /// <summary>Characters of one line shown by default: enough for a compiler message with its path, about 60 tokens at most.</summary>
    public const int DefaultChars = 240;

    public const string Ellipsis = "…";

    /// <summary>The start of the line, without trailing spaces. A line that fits is returned as it is.</summary>
    public static string Head(string text, int maxChars = DefaultChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        var trimmed = text.AsSpan().TrimEnd();
        if (trimmed.Length <= maxChars)
        {
            return trimmed.Length == text.Length ? text : trimmed.ToString();
        }

        // Never end on half of a surrogate pair: the result must stay valid text.
        var keep = char.IsHighSurrogate(trimmed[maxChars - 1]) ? maxChars - 1 : maxChars;
        return string.Concat(trimmed[..keep], Ellipsis);
    }

    /// <summary>
    /// A window of the line that holds the match at <paramref name="matchIndex"/>, with a quarter of the width before it. Leading and trailing
    /// white space is dropped first. A line that fits is returned whole.
    /// </summary>
    public static string Around(ReadOnlySpan<char> line, int matchIndex, int maxChars = DefaultChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        var lead = line.Length - line.TrimStart().Length;
        var trimmed = line[lead..].TrimEnd();
        if (trimmed.Length <= maxChars)
        {
            return trimmed.ToString();
        }

        var start = Math.Clamp(Math.Max(0, matchIndex - lead) - (maxChars / 4), 0, trimmed.Length - maxChars);
        var window = trimmed.Slice(start, maxChars).ToString();
        return (start > 0 ? Ellipsis : string.Empty) + window + (start + maxChars < trimmed.Length ? Ellipsis : string.Empty);
    }

    /// <summary>The window around the first place <paramref name="needle"/> occurs, any letter case; the start of the line when it does not occur.</summary>
    public static string Around(string line, string? needle, int maxChars = DefaultChars)
    {
        ArgumentNullException.ThrowIfNull(line);
        var at = string.IsNullOrEmpty(needle) ? -1 : line.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? Head(line, maxChars) : Around(line.AsSpan(), at, maxChars);
    }
}
