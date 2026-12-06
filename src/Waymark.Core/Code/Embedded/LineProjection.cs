using System.Text;

namespace Waymark.Core.Code.Embedded;

/// <summary>
/// The text an embedded format becomes for its host parser: exactly as many lines as the original file, so a line number the parser reports is the
/// line of the original. Each line has a base (code copied in its own columns, or blank) and text added in front of it and after it: the header of a
/// generated member, the statements made of markup expressions, a closing brace. Nothing here can add or remove a line.
/// </summary>
public sealed class LineProjection
{
    private readonly string[] _base;
    private readonly List<string>?[] _before;
    private readonly List<string>?[] _after;

    /// <param name="lineCount">The number of lines of the original file.</param>
    public LineProjection(int lineCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lineCount);
        _base = new string[lineCount];
        Array.Fill(_base, string.Empty);
        _before = new List<string>?[lineCount];
        _after = new List<string>?[lineCount];
    }

    public int LineCount => _base.Length;

    /// <summary>
    /// A projection whose bases come from <paramref name="kept"/>: a buffer as long as the original text, with the characters to keep in their places
    /// and a space or a line break everywhere else.
    /// </summary>
    public static LineProjection FromBuffer(char[] kept, int lineCount)
    {
        ArgumentNullException.ThrowIfNull(kept);
        var projection = new LineProjection(lineCount);
        var line = 0;
        var start = 0;
        for (var i = 0; i <= kept.Length && line < lineCount; i++)
        {
            if (i == kept.Length || kept[i] == '\n')
            {
                projection._base[line] = new string(kept, start, i - start).TrimEnd();
                line++;
                start = i + 1;
            }
        }

        return projection;
    }

    /// <summary>A buffer for <see cref="FromBuffer"/>: spaces, with the line breaks of <paramref name="text"/> in their places.</summary>
    public static char[] BlankBuffer(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var buffer = new char[text.Length];
        for (var i = 0; i < text.Length; i++)
        {
            buffer[i] = text[i] == '\n' ? '\n' : ' ';
        }

        return buffer;
    }

    /// <summary>Copies <paramref name="text"/>[start, end) into the buffer, line breaks included.</summary>
    public static void Keep(char[] buffer, string text, int start, int end)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(text);
        for (var i = Math.Max(0, start); i < Math.Min(end, text.Length); i++)
        {
            buffer[i] = text[i];
        }
    }

    /// <summary>Replaces the base of a line (1-based). A text with a line break in it is refused.</summary>
    public void SetBase(int line, string text)
    {
        RequireSingleLine(text);
        _base[Index(line)] = text;
    }

    public string BaseOf(int line) => _base[Index(line)];

    /// <summary>Adds text in front of the line, after any text added in front of it before.</summary>
    public void AddBefore(int line, string text)
    {
        RequireSingleLine(text);
        (_before[Index(line)] ??= []).Add(text);
    }

    /// <summary>Adds text after the line, after any text added after it before.</summary>
    public void AddAfter(int line, string text)
    {
        RequireSingleLine(text);
        (_after[Index(line)] ??= []).Add(text);
    }

    public bool HasAdditions(int line) => _before[Index(line)] is { Count: > 0 } || _after[Index(line)] is { Count: > 0 };

    /// <summary>The whole projection, one '\n' between lines and none after the last, so it counts as <see cref="LineCount"/> lines.</summary>
    public string Build()
    {
        var builder = new StringBuilder();
        for (var i = 0; i < _base.Length; i++)
        {
            if (i > 0)
            {
                builder.Append('\n');
            }

            builder.Append(Compose(i));
        }

        return builder.ToString();
    }

    /// <summary>One line of the projection as it will be parsed.</summary>
    public string Composed(int line) => Compose(Index(line));

    /// <summary>Collapses the line breaks and tabs of a piece of code onto one line, so it can be placed on the line where it starts.</summary>
    public static string OneLine(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (code.IndexOfAny(['\n', '\r', '\t']) < 0)
        {
            return code;
        }

        return code.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
    }

    private string Compose(int index)
    {
        var before = _before[index];
        var after = _after[index];
        if (before is null && after is null)
        {
            return _base[index];
        }

        var builder = new StringBuilder();
        if (before is not null)
        {
            foreach (var piece in before)
            {
                builder.Append(piece).Append(' ');
            }
        }

        builder.Append(_base[index]);
        if (after is not null)
        {
            foreach (var piece in after)
            {
                builder.Append(' ').Append(piece);
            }
        }

        return builder.ToString();
    }

    private int Index(int line)
    {
        if (line < 1 || line > _base.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(line), line, $"The projection has {_base.Length} lines.");
        }

        return line - 1;
    }

    private static void RequireSingleLine(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0)
        {
            throw new ArgumentException("A projected piece must stay on one line.", nameof(text));
        }
    }
}
