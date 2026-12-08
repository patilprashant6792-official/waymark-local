using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Waymark.Core.Text;

namespace Waymark.Core.Security;

/// <summary>
/// The keys-only view of a blocked settings file (appsettings*.json, .env, application*.properties, application*.yml ...): its structure with every
/// value replaced by <c>&lt;text&gt;</c>, <c>&lt;number&gt;</c>, <c>&lt;true/false&gt;</c> or <c>&lt;empty&gt;</c>, and a list by its length.
/// Pure: no file system access. Malformed input never yields a value: a line or document that cannot be read is left out.
/// </summary>
public static partial class SettingsKeyView
{
    /// <summary>The largest text rendered (in characters); a larger file is refused.</summary>
    public const int MaxChars = 2_000_000;

    public const string TextValue = "<text>";
    public const string NumberValue = "<number>";
    public const string BooleanValue = "<true/false>";
    public const string EmptyValue = "<empty>";

    private static readonly string[] NameGlobs =
    [
        "appsettings*.json", ".env", ".env.*",
        "application*.properties", "application*.yml", "application*.yaml",
        "bootstrap*.properties", "bootstrap*.yml", "bootstrap*.yaml",
    ];

    // A '.env.*' name that ends like key material or a database is never shown, even as keys.
    private static readonly HashSet<string> KeyMaterialExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".pfx", ".p12", ".key", ".cert", ".crt", ".der", ".jks", ".keystore", ".truststore", ".bks", ".p8", ".gpg", ".asc",
        ".db", ".sqlite", ".mdf", ".ldf",
    };

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    /// <summary>True when <paramref name="fileName"/> is a settings file whose keys may be shown. Never a key store, a certificate or settings.xml.</summary>
    public static bool Applies(string? fileName)
    {
        var name = Path.GetFileName(fileName ?? string.Empty);
        if (name.Length == 0 || KeyMaterialExtensions.Contains(Path.GetExtension(name)))
        {
            return false;
        }

        return NameGlobs.Any(glob => FileSystemName.MatchesSimpleExpression(glob, name, ignoreCase: true));
    }

    /// <summary>The keys of <paramref name="text"/>, read in the format its file name implies.</summary>
    /// <exception cref="ArgumentException">The file is not a settings file this view applies to, or the text is larger than <see cref="MaxChars"/>.</exception>
    public static string Render(string fileName, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!Applies(fileName))
        {
            throw new ArgumentException($"'{Path.GetFileName(fileName)}' is not a settings file whose keys can be shown.", nameof(fileName));
        }

        if (text.Length > MaxChars)
        {
            throw new ArgumentException($"The file is larger than {MaxChars:N0} characters; its keys are not shown.", nameof(text));
        }

        var name = Path.GetFileName(fileName);
        var extension = Path.GetExtension(name);
        if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
        {
            return RenderEnv(text);
        }

        return extension.ToLowerInvariant() switch
        {
            ".json" => RenderJson(text),
            ".properties" => RenderProperties(text),
            _ => RenderYaml(text),
        };
    }

    /// <summary>The placeholder that stands for one scalar value.</summary>
    public static string Placeholder(string? raw)
    {
        var value = Unquote((raw ?? string.Empty).Trim());
        if (value.Length == 0 || value == "~" || value.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            return EmptyValue;
        }

        if (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return BooleanValue;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? NumberValue : TextValue;
    }

    internal static string RenderJson(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, JsonOptions);
        }
        catch (JsonException)
        {
            return "(The file is not valid JSON, so no keys are shown.)";
        }

        using (document)
        {
            var output = new StringBuilder();
            WriteJson(output, document.RootElement, 0);
            return output.ToString().TrimEnd();
        }
    }

    internal static string RenderProperties(string text)
    {
        var keys = JavaProperties.Parse(text);
        if (keys.Count == 0)
        {
            return "(No keys.)";
        }

        var output = new StringBuilder();
        foreach (var (key, value) in keys.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            output.Append(key).Append(" = ").AppendLine(Placeholder(value));
        }

        return output.ToString().TrimEnd();
    }

    internal static string RenderEnv(string text)
    {
        var output = new StringBuilder();
        foreach (var rawLine in TextLines(text))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..].TrimStart();
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            var name = line[..equals].Trim();
            if (!EnvNameRegex().IsMatch(name))
            {
                continue;
            }

            var value = line[(equals + 1)..].Trim();
            output.Append(name).Append('=').AppendLine(Placeholder(StripComment(value)));
        }

        return output.Length == 0 ? "(No keys.)" : output.ToString().TrimEnd();
    }

    internal static string RenderYaml(string text)
    {
        var output = new StringBuilder();
        var blockIndent = -1;
        var listIndent = -1;
        var listCount = 0;

        void FlushList()
        {
            if (listCount > 0)
            {
                output.Append(' ', listIndent).Append("- [").Append(listCount.ToString(CultureInfo.InvariantCulture)).AppendLine(" items]");
            }

            listCount = 0;
            listIndent = -1;
        }

        foreach (var rawLine in TextLines(text))
        {
            var trimmed = rawLine.Trim();
            var indent = rawLine.Length - rawLine.TrimStart(' ').Length;
            if (blockIndent >= 0)
            {
                // The body of a '|' or '>' block scalar: every line indented deeper than its key, blank lines included.
                if (trimmed.Length == 0 || indent > blockIndent)
                {
                    continue;
                }

                blockIndent = -1;
            }

            if (trimmed.Length == 0 || trimmed[0] == '#' || rawLine.TrimStart(' ').StartsWith('\t'))
            {
                continue;
            }

            if (indent == 0 && (trimmed == "---" || trimmed == "..." || trimmed.StartsWith("--- ", StringComparison.Ordinal)))
            {
                FlushList();
                output.AppendLine("---");
                continue;
            }

            var content = trimmed;
            var itemIndent = indent;
            var isItem = content == "-" || content.StartsWith("- ", StringComparison.Ordinal);
            if (isItem)
            {
                content = content.Length == 1 ? string.Empty : content[2..].TrimStart();
                var match = YamlKeyRegex().Match(content);
                if (!match.Success)
                {
                    // A scalar item: counted, never shown.
                    if (listIndent != itemIndent)
                    {
                        FlushList();
                        listIndent = itemIndent;
                    }

                    listCount++;
                    if (IsBlockIndicator(content))
                    {
                        blockIndent = itemIndent;
                    }

                    continue;
                }

                FlushList();
                blockIndent = AppendYamlKey(output, itemIndent, "- ", match, itemIndent);
                continue;
            }

            var key = YamlKeyRegex().Match(content);
            if (!key.Success)
            {
                // A continuation of a multi-line scalar or something this reader does not know: left out.
                continue;
            }

            FlushList();
            blockIndent = AppendYamlKey(output, indent, string.Empty, key, indent);
        }

        FlushList();
        return output.Length == 0 ? "(No keys.)" : output.ToString().TrimEnd();
    }

    // Appends 'key:' or 'key: <placeholder>' and returns the indent whose deeper lines are a block scalar's body, or -1.
    private static int AppendYamlKey(StringBuilder output, int indent, string prefix, Match match, int keyIndent)
    {
        var key = match.Groups["key"].Value.Trim();
        var value = StripComment(match.Groups["value"].Value.Trim());
        output.Append(' ', indent).Append(prefix).Append(key).Append(':');
        if (value.Length == 0)
        {
            output.AppendLine();
            return -1;
        }

        output.Append(' ');
        if (IsBlockIndicator(value))
        {
            output.AppendLine(TextValue);
            return keyIndent;
        }

        if (value[0] == '[')
        {
            // A flow list gives its length like a block list does (N21); one that runs onto more lines stays [list].
            output.AppendLine(FlowListCount(value) is { } count ? $"[{count.ToString(CultureInfo.InvariantCulture)} items]" : "[list]");
        }
        else if (value[0] == '{')
        {
            output.AppendLine("{map}");
        }
        else
        {
            output.AppendLine(Placeholder(value));
        }

        return -1;
    }

    /// <summary>The number of top-level items of a one-line YAML flow list (<c>[a, "b,c", [d, e]]</c> has 3), or null when it does not close on the line.</summary>
    public static int? FlowListCount(string value)
    {
        var depth = 0;
        var items = 0;
        var sawItem = false;
        char quote = '\0';
        foreach (var c in value)
        {
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
                continue;
            }

            switch (c)
            {
                case '"' or '\'':
                    quote = c;
                    sawItem |= depth == 1;
                    break;
                case '[' or '{':
                    sawItem |= depth == 1;
                    depth++;
                    break;
                case ']' or '}':
                    depth--;
                    if (depth == 0)
                    {
                        return items + (sawItem ? 1 : 0);
                    }

                    break;
                case ',' when depth == 1:
                    items++;
                    sawItem = false;
                    break;
                default:
                    sawItem |= depth == 1 && !char.IsWhiteSpace(c);
                    break;
            }
        }

        return null;
    }

    private static bool IsBlockIndicator(string value) =>
        value.Length > 0 && (value[0] == '|' || value[0] == '>') && BlockHeaderRegex().IsMatch(value);

    private static void WriteJson(StringBuilder output, JsonElement element, int indent)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                output.AppendLine("{");
                var properties = element.EnumerateObject().ToList();
                for (var i = 0; i < properties.Count; i++)
                {
                    output.Append(' ', (indent + 1) * 2).Append(JsonSerializer.Serialize(properties[i].Name)).Append(": ");
                    WriteJson(output, properties[i].Value, indent + 1);
                    if (i < properties.Count - 1)
                    {
                        output.Insert(output.Length - Environment.NewLine.Length, ',');
                    }
                }

                output.Append(' ', indent * 2).AppendLine("}");
                break;
            case JsonValueKind.Array:
                output.Append('[').Append(element.GetArrayLength().ToString(CultureInfo.InvariantCulture)).AppendLine(" items]");
                break;
            case JsonValueKind.String:
                output.AppendLine(Placeholder(element.GetString()));
                break;
            case JsonValueKind.Number:
                output.AppendLine(NumberValue);
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                output.AppendLine(BooleanValue);
                break;
            default:
                output.AppendLine(EmptyValue);
                break;
        }
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')) ? value[1..^1].Trim() : value;

    // ' #' starts a comment after a value; a '#' inside quotes or glued to the value does not.
    private static string StripComment(string value)
    {
        if (value.Length > 0 && (value[0] == '"' || value[0] == '\''))
        {
            return value;
        }

        var hash = value.IndexOf(" #", StringComparison.Ordinal);
        return hash < 0 ? value : value[..hash].TrimEnd();
    }

    private static IEnumerable<string> TextLines(string text) =>
        text.Split('\n').Select(line => line.TrimEnd('\r'));

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.\-]*$")]
    private static partial Regex EnvNameRegex();

    // 'key: value' or 'key:' with a plain, single-quoted or double-quoted key. A ':' must be followed by a space or the end of the line.
    [GeneratedRegex(@"^(?<key>""[^""]*""|'[^']*'|[^\s#'""\-\[{&*!|>%@`?][^#]*?|\?[^#]*?)\s*:(?:\s+(?<value>.*))?$")]
    private static partial Regex YamlKeyRegex();

    [GeneratedRegex(@"^[|>][+\-]?[1-9]?[+\-]?\s*(#.*)?$")]
    private static partial Regex BlockHeaderRegex();
}
