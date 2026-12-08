using System.Text;

namespace Waymark.Languages.Java;

/// <summary>Turns pieces of Java source into the short single-line texts the index keeps.</summary>
internal static class JavaText
{
    private const string Ellipsis = "...";

    private static readonly HashSet<string> Primitives = new(StringComparer.Ordinal)
    {
        "byte", "short", "int", "long", "float", "double", "boolean", "char", "void", "var",
    };

    /// <summary>Collapses every run of white space to one space and cuts the text to <paramref name="maxChars"/>.</summary>
    public static string Squash(string text, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= maxChars
            ? collapsed
            : string.Concat(collapsed.AsSpan(0, Math.Max(0, maxChars - Ellipsis.Length)), Ellipsis);
    }

    /// <summary>
    /// The simple name of a written type: annotations, type arguments, array brackets, varargs dots and package or outer qualifiers are dropped,
    /// so <c>java.util.Map.Entry&lt;K, V&gt;[]</c> gives <c>Entry</c>. Null for a primitive, <c>var</c>, or text that holds no name.
    /// </summary>
    public static string? SimpleName(string? typeText)
    {
        if (string.IsNullOrWhiteSpace(typeText))
        {
            return null;
        }

        var bare = new StringBuilder(typeText.Length);
        var angle = 0;
        var paren = 0;
        for (var i = 0; i < typeText.Length; i++)
        {
            var c = typeText[i];
            if (c == '<')
            {
                angle++;
                continue;
            }

            if (c == '>')
            {
                angle = Math.Max(0, angle - 1);
                continue;
            }

            if (angle > 0)
            {
                continue;
            }

            if (c == '@' && paren == 0)
            {
                // An annotation on the type: skip its (possibly qualified) name and any argument list.
                i++;
                while (i < typeText.Length && (char.IsLetterOrDigit(typeText[i]) || typeText[i] is '_' or '$' or '.'))
                {
                    i++;
                }

                while (i < typeText.Length && char.IsWhiteSpace(typeText[i]))
                {
                    i++;
                }

                if (i < typeText.Length && typeText[i] == '(')
                {
                    var depth = 0;
                    for (; i < typeText.Length; i++)
                    {
                        if (typeText[i] == '(')
                        {
                            depth++;
                        }
                        else if (typeText[i] == ')' && --depth == 0)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    i--;
                }

                bare.Append(' ');
                continue;
            }

            if (c is '[' or ']')
            {
                continue;
            }

            bare.Append(c);
        }

        var text = bare.ToString().Replace("...", string.Empty, StringComparison.Ordinal).Trim();
        var lastSpace = text.LastIndexOf(' ');
        if (lastSpace >= 0)
        {
            text = text[(lastSpace + 1)..];
        }

        var name = text[(text.LastIndexOf('.') + 1)..].Trim();
        if (name.Length == 0 || Primitives.Contains(name) || !(char.IsLetter(name[0]) || name[0] is '_' or '$'))
        {
            return null;
        }

        return name;
    }

    /// <summary>True when the written type is an array or varargs (<c>int[]</c>, <c>String...</c>).</summary>
    public static bool IsArray(string? typeText) =>
        typeText is not null && (typeText.Contains('[', StringComparison.Ordinal) || typeText.Contains("...", StringComparison.Ordinal));

    /// <summary><c>name</c> with its first letter upper case, as Lombok and bean accessors build names.</summary>
    public static string Capitalize(string name) =>
        name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    /// <summary>The last dotted segment of an annotation's name without its arguments: <c>lombok.Getter(AccessLevel.NONE)</c> gives <c>Getter</c>.</summary>
    public static string AnnotationName(string annotation)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        var text = annotation.TrimStart('@').Trim();
        var open = text.IndexOf('(', StringComparison.Ordinal);
        var bare = (open < 0 ? text : text[..open]).Trim();
        return bare[(bare.LastIndexOf('.') + 1)..];
    }

    /// <summary>The text between the parentheses of an annotation, or an empty string when it has none.</summary>
    public static string AnnotationArguments(string annotation)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        var open = annotation.IndexOf('(', StringComparison.Ordinal);
        var close = annotation.LastIndexOf(')');
        return open < 0 || close <= open ? string.Empty : annotation[(open + 1)..close];
    }
}
