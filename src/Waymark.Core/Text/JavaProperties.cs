using System.Globalization;
using System.Text;

namespace Waymark.Core.Text;

/// <summary>
/// Reads Java <c>.properties</c> files (<c>gradle.properties</c>, wrapper properties, <c>maven.config</c> values): comments with <c>#</c> or <c>!</c>,
/// separators <c>=</c>, <c>:</c> or white space, a trailing odd backslash continues the line, and the escapes <c>\t \n \r \f \\ \uXXXX</c>.
/// The last value of a key wins. A malformed line is skipped, never thrown.
/// </summary>
public static class JavaProperties
{
    public const int MaxKeys = 20_000;

    public static IReadOnlyDictionary<string, string> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index++].TrimStart(' ', '\t', '\f');
            if (line.Length == 0 || line[0] is '#' or '!')
            {
                continue;
            }

            var logical = new StringBuilder();
            while (true)
            {
                if (EndsWithOddBackslash(line))
                {
                    logical.Append(line, 0, line.Length - 1);
                    if (index >= lines.Length)
                    {
                        break;
                    }

                    line = lines[index++].TrimStart(' ', '\t', '\f');
                    continue;
                }

                logical.Append(line);
                break;
            }

            var (key, value) = Split(logical.ToString());
            if (key.Length == 0)
            {
                continue;
            }

            if (!result.ContainsKey(key) && result.Count >= MaxKeys)
            {
                break;
            }

            result[key] = value;
        }

        return result;
    }

    /// <summary>The bytes as ISO-8859-1 (the format's own encoding before Java 9), then <see cref="Parse"/>.</summary>
    public static IReadOnlyDictionary<string, string> ParseBytes(ReadOnlySpan<byte> content) => Parse(Encoding.Latin1.GetString(content));

    private static bool EndsWithOddBackslash(string line)
    {
        var count = 0;
        for (var i = line.Length - 1; i >= 0 && line[i] == '\\'; i--)
        {
            count++;
        }

        return count % 2 == 1;
    }

    private static (string Key, string Value) Split(string line)
    {
        var i = 0;
        var key = new StringBuilder();
        while (i < line.Length)
        {
            var c = line[i];
            if (c == '\\' && i + 1 < line.Length)
            {
                i = AppendEscape(line, i, key);
                continue;
            }

            if (c is '=' or ':' or ' ' or '\t' or '\f')
            {
                break;
            }

            key.Append(c);
            i++;
        }

        while (i < line.Length && line[i] is ' ' or '\t' or '\f')
        {
            i++;
        }

        if (i < line.Length && line[i] is '=' or ':')
        {
            i++;
            while (i < line.Length && line[i] is ' ' or '\t' or '\f')
            {
                i++;
            }
        }

        var value = new StringBuilder();
        while (i < line.Length)
        {
            if (line[i] == '\\' && i + 1 < line.Length)
            {
                i = AppendEscape(line, i, value);
                continue;
            }

            value.Append(line[i++]);
        }

        return (key.ToString(), value.ToString());
    }

    /// <summary>Appends the character an escape at <paramref name="start"/> stands for and returns the index after it.</summary>
    private static int AppendEscape(string line, int start, StringBuilder target)
    {
        var next = line[start + 1];
        switch (next)
        {
            case 't': target.Append('\t'); return start + 2;
            case 'n': target.Append('\n'); return start + 2;
            case 'r': target.Append('\r'); return start + 2;
            case 'f': target.Append('\f'); return start + 2;
            case 'u':
                if (start + 6 <= line.Length
                    && int.TryParse(line.AsSpan(start + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                {
                    target.Append((char)code);
                    return start + 6;
                }

                target.Append('u');
                return start + 2;
            default:
                target.Append(next);
                return start + 2;
        }
    }
}
