namespace Waymark.Core.Code.Embedded;

/// <summary>
/// A text whose line breaks are all '\n' (see <see cref="SourceTextReader.NormalizeLineBreaks"/>), split into lines the way the readers count them:
/// a final line break does not start another line, an empty text has none. Offsets are positions in <see cref="Text"/>; lines are 1-based.
/// </summary>
public sealed class TextLines
{
    private readonly int[] _starts;

    public TextLines(string normalizedText)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);
        Text = normalizedText;
        var starts = new List<int> { 0 };
        for (var i = 0; i < normalizedText.Length; i++)
        {
            if (normalizedText[i] == '\n' && i + 1 < normalizedText.Length)
            {
                starts.Add(i + 1);
            }
        }

        _starts = [.. starts];
        Count = SourceTextReader.CountLines(normalizedText);
    }

    public string Text { get; }

    public int Count { get; }

    /// <summary>The offset of the first character of a line.</summary>
    public int StartOf(int line) => _starts[Math.Clamp(line, 1, Math.Max(1, Count)) - 1];

    /// <summary>The line without its line break.</summary>
    public string Line(int line)
    {
        if (line < 1 || line > Count)
        {
            return string.Empty;
        }

        var start = _starts[line - 1];
        var end = Text.IndexOf('\n', start);
        return end < 0 ? Text[start..] : Text[start..end];
    }

    /// <summary>The 1-based line that holds <paramref name="offset"/>; an offset past the end belongs to the last line.</summary>
    public int LineOf(int offset)
    {
        if (Count == 0)
        {
            return 1;
        }

        var index = Array.BinarySearch(_starts, Math.Clamp(offset, 0, Math.Max(0, Text.Length)));
        var line = index >= 0 ? index + 1 : ~index;
        return Math.Clamp(line, 1, Count);
    }
}
