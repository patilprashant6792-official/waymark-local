using System.Globalization;
using System.Text;

namespace Waymark.Languages.Java;

/// <summary>
/// Java's first translation step (JLS 3.3): <c>\u0061</c> is the letter <c>a</c> anywhere in a source file, so <c>\u0061scii()</c> declares
/// <c>ascii()</c>. Tree-sitter does not do this step and read the name as <c>u0061scii</c> (N9). Only escapes that stand for a letter, digit, <c>_</c>
/// or <c>$</c> are decoded, so no line break, quote or bracket appears that was not in the file and line numbers stay those of the file. A
/// backslash preceded by an odd number of backslashes does not start an escape, as in javac.
/// </summary>
internal static class JavaUnicodeEscapes
{
    public static string DecodeIdentifierEscapes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains("\\u", StringComparison.Ordinal))
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            var c = text[index];
            if (c == '\\' && TryEscape(text, index, out var decoded, out var length))
            {
                result.Append(decoded);
                index += length;
                continue;
            }

            if (c == '\\' && index + 1 < text.Length && text[index + 1] == '\\')
            {
                // An escaped backslash: neither of the two starts an escape.
                result.Append("\\\\");
                index += 2;
                continue;
            }

            result.Append(c);
            index++;
        }

        return result.ToString();
    }

    private static bool TryEscape(string text, int start, out char decoded, out int length)
    {
        decoded = default;
        length = 0;
        var position = start + 1;
        if (position >= text.Length || text[position] != 'u')
        {
            return false;
        }

        while (position < text.Length && text[position] == 'u')
        {
            position++;
        }

        if (position + 4 > text.Length || !int.TryParse(text.AsSpan(position, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
        {
            return false;
        }

        var candidate = (char)code;
        if (!char.IsLetterOrDigit(candidate) && candidate != '_' && candidate != '$')
        {
            return false;
        }

        decoded = candidate;
        length = position + 4 - start;
        return true;
    }
}
