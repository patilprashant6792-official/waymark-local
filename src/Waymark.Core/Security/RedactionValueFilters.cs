using System.Text.RegularExpressions;

namespace Waymark.Core.Security;

/// <summary>Checks that tell a real secret value from a placeholder, a reference or ordinary text.</summary>
internal static partial class RedactionValueFilters
{
    private const string VaultMarkerPrefix = "[secret:";

    // Words a type annotation, a schema or a template puts where a value goes: 'password: string', 'token: Optional'.
    private static readonly HashSet<string> NotValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "null", "none", "nil", "undefined", "string", "str", "bytes", "number", "boolean", "bool", "object", "any",
        "required", "optional", "password", "passwd", "secret", "token", "redacted", "hidden", "masked", "example", "placeholder",
    };

    /// <summary>True when the value already holds a Waymark marker or the text of an unchecked output.</summary>
    public static bool HoldsMarker(string value) =>
        value.Contains(SensitiveDataScanner.MarkerPrefix, StringComparison.Ordinal)
        || value.Contains(VaultMarkerPrefix, StringComparison.Ordinal)
        || value.Contains(SensitiveDataScanner.UncheckedText, StringComparison.Ordinal);


    // The longest marker: '[redacted:' + a kind of at most MaxKindLength + ']', or '[secret:' + a vault name (kept short).
    private const int MaxMarkerLength = 128;

    /// <summary>
    /// True when the span [<paramref name="start"/>, start + <paramref name="length"/>) of <paramref name="input"/> overlaps a Waymark or vault
    /// marker, even partly ('[redacted' or 'url-credentials]' alone).
    /// </summary>
    public static bool OverlapsMarker(string input, int start, int length)
    {
        ArgumentNullException.ThrowIfNull(input);
        var end = Math.Min(input.Length, start + length);
        var from = Math.Max(0, start - MaxMarkerLength);
        return Overlaps(input, from, start, end, SensitiveDataScanner.MarkerPrefix)
            || Overlaps(input, from, start, end, VaultMarkerPrefix)
            || Overlaps(input, from, start, end, SensitiveDataScanner.UncheckedText);
    }

    private static bool Overlaps(string input, int from, int start, int end, string prefix)
    {
        // A marker that starts inside the span may run past its end, so the search reaches one prefix length further.
        var limit = Math.Min(input.Length, end + prefix.Length - 1);
        var at = input.IndexOf(prefix, from, limit - from, StringComparison.Ordinal);
        while (at >= 0)
        {
            var close = input.IndexOf(']', at + 1, Math.Min(MaxMarkerLength, input.Length - at - 1));
            var markerEnd = close < 0 ? at + prefix.Length : close + 1;
            if (at < end && markerEnd > start)
            {
                return true;
            }

            var next = at + 1;
            at = next < limit ? input.IndexOf(prefix, next, limit - next, StringComparison.Ordinal) : -1;
        }

        return false;
    }
    /// <summary>
    /// True for a value that only names where the secret comes from or shows its shape: ${DB_PASSWORD}, $DB_PASSWORD (upper case only, so
    /// '$ecret123' still counts), {{ secrets.X }}, %DB_PWD%, &lt;your-password&gt;, {password}, @TOKEN@, a printf directive, a system path,
    /// one character repeated, the alphabet, and words such as true, null or string. Surrounding quotes are ignored. A shell command substitution
    /// $(...) counts too, also when a rule's match stops before its closing parenthesis ('password=$(...)`)' in Markdown, RN5).
    /// </summary>
    public static bool IsPlaceholder(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var trimmed = value.Trim().Trim('"', '\'', '`');
        if (trimmed.Length == 0 || NotValues.Contains(trimmed))
        {
            return true;
        }

        if (trimmed.All(c => c == trimmed[0]))
        {
            return true;
        }

        if (trimmed.Contains("abcdefghijklmnopqrstuvwxyz", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A printf directive followed by an escape or the next field of the same format ('%s\nkeyPassword=%s\n' in a shell printf): a format, not a
        // value (N20).
        if (PrintfFormat().IsMatch(trimmed))
        {
            return true;
        }

        try
        {
            if (Placeholder().IsMatch(trimmed))
            {
                return true;
            }

            // Markdown inline code ends at its backtick: `password=$(rand 8)`) is the placeholder $(rand 8) followed by the prose around it (RN5).
            var codeEnd = trimmed.IndexOf('`', StringComparison.Ordinal);
            return codeEnd > 0 && Placeholder().IsMatch(trimmed[..codeEnd].TrimEnd());
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^%[-+ #0]*\d*(?:\.\d+)?[sdqvxf](?:\\[nrt]|[;&\s]|$)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PrintfFormat();

    [GeneratedRegex(
        @"^(?:\$\{[^}\r\n]*\}|\$\{\{.*\}\}|\{\{.*\}\}|\$\([^)\r\n]*\)?|\$[A-Z_][A-Z0-9_]*|\$\d+|%[A-Za-z_][A-Za-z0-9_]*%|<[^<>\r\n]*>|\{[^{}\r\n]*\}|@[A-Za-z_]+@|%[+\-# 0]?[a-zA-Z])$"
        + @"|^/(?:Users|home|etc|usr|var|opt|tmp|bin)/",
        RegexOptions.CultureInvariant,
        100)]
    private static partial Regex Placeholder();

    /// <summary>Shannon entropy in bits per character; 0 for an empty value.</summary>
    public static double Entropy(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return 0;
        }

        var counts = new Dictionary<char, int>();
        foreach (var c in value)
        {
            counts[c] = counts.TryGetValue(c, out var n) ? n + 1 : 1;
        }

        double entropy = 0;
        foreach (var count in counts.Values)
        {
            var p = (double)count / value.Length;
            entropy -= p * Math.Log2(p);
        }

        return entropy;
    }

    /// <summary>
    /// True for a long token that looks machine-made rather than written: at least 32 characters, upper and lower case letters and digits,
    /// an entropy of at least 3.8 bits, and few runs of four or more lower-case letters. The last test is what keeps identifiers and paths
    /// (ConfigureWaymarkToolPipeline2Async, src/Waymark/Core) readable: words are long lower-case runs, random text has almost none.
    /// </summary>
    public static bool LooksRandom(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length < 32)
        {
            return false;
        }

        bool upper = false, lower = false, digit = false;
        var inWords = 0;
        var run = 0;
        foreach (var c in value)
        {
            upper |= char.IsAsciiLetterUpper(c);
            lower |= char.IsAsciiLetterLower(c);
            digit |= char.IsAsciiDigit(c);
            if (char.IsAsciiLetterLower(c))
            {
                run++;
                continue;
            }

            inWords += run >= 4 ? run : 0;
            run = 0;
        }

        inWords += run >= 4 ? run : 0;
        return upper && lower && digit && Entropy(value) >= 3.8 && (double)inWords / value.Length < 0.45;
    }

    // The names a reference to a setting usually starts with: process.env.KEY, settings.Password, secrets.GH_TOKEN, os.environ.
    private static readonly HashSet<string> CodeRoots = new(StringComparer.Ordinal)
    {
        "process", "os", "env", "environ", "config", "configuration", "settings", "options", "opts", "this", "self", "ctx", "context",
        "request", "req", "args", "props", "secrets", "vars", "inputs", "params", "Environment", "Configuration", "Settings", "Options",
    };

    /// <summary>
    /// True for a reference in code rather than a value: a dotted chain of identifier-shaped names (camelCase, PascalCase, snake_case or
    /// UPPER_CASE, optionally ending in a call) that starts with a usual root (process, settings, secrets...) or has an upper-case letter.
    /// Random tokens and the parts of a JWT are not identifier-shaped, and a dotted phrase of lower-case words (correct.horse.battery) has neither
    /// a root nor a capital, so both stay values.
    /// </summary>
    public static bool IsCodeReference(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = value.EndsWith("()", StringComparison.Ordinal) ? value[..^2] : value;
        if (text.Length is 0 or > 120 || !text.Contains('.'))
        {
            return false;
        }

        var segments = text.Split('.');
        try
        {
            if (!segments.All(segment => Identifier().IsMatch(segment)))
            {
                return false;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        return CodeRoots.Contains(segments[0]) || segments.Any(segment => segment.Any(char.IsAsciiLetterUpper));
    }

    // One name: snake_case or camelCase, PascalCase, or UPPER_CASE. A capital must be followed by lower case or digits (except in UPPER_CASE), which
    // is what random text and base64 never keep up for long.
    [GeneratedRegex(@"^(?:[a-z][a-z0-9_]*|[A-Z][a-z0-9_]+|[A-Z][A-Z0-9_]*)(?:[A-Z][a-z0-9_]+)*$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Identifier();
}
