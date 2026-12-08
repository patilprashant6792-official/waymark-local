using System.Text;
using TreeSitter;
using Waymark.Core.Code;

namespace Waymark.Languages.Java;

/// <summary>
/// Finds identifiers with the Java grammar and edits the text by position, so every space, comment and line ending outside the renamed names stays.
/// Only <c>identifier</c> and <c>type_identifier</c> leaves count: strings, text blocks and comments are other nodes and are never touched.
/// </summary>
/// <remarks>
/// The offsets the binding reports are taken as UTF-16 characters, UTF-8 bytes or UTF-16 bytes, whichever puts every found identifier on its own
/// name in the text; the unit is decided once per file, so a file with text other than ASCII is edited at the right places.
/// </remarks>
public sealed class JavaRewriter : IJavaRewriter
{
    private static readonly HashSet<string> IdentifierNodes = new(StringComparer.Ordinal) { "identifier", "type_identifier" };

    // Reserved words and the literals true, false and null; contextual words (var, record, yield, sealed, permits, module ...) stay valid names.
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "abstract", "assert", "boolean", "break", "byte", "case", "catch", "char", "class", "const", "continue", "default", "do", "double",
        "else", "enum", "extends", "final", "finally", "float", "for", "goto", "if", "implements", "import", "instanceof", "int",
        "interface", "long", "native", "new", "package", "private", "protected", "public", "return", "short", "static", "strictfp",
        "super", "switch", "synchronized", "this", "throw", "throws", "transient", "try", "void", "volatile", "while", "_",
        "true", "false", "null",
    };

    private enum OffsetUnit
    {
        Characters,
        Utf8Bytes,
        Utf16Bytes,
    }

    public JavaRewriteResult Rewrite(string text, IReadOnlyDictionary<string, string> identifiers)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(identifiers);
        var rules = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (from, to) in identifiers)
        {
            CheckIdentifier(from?.Trim() ?? string.Empty);
            CheckIdentifier(to?.Trim() ?? string.Empty);
            rules[from!.Trim()] = to!.Trim();
        }

        if (rules.Count == 0)
        {
            return new JavaRewriteResult(text, 0, 0);
        }

        var (spans, errors) = Find(text, rules.Keys.ToHashSet(StringComparer.Ordinal));
        var builder = new StringBuilder(text);
        foreach (var (span, name) in spans.OrderByDescending(s => s.Span.Start))
        {
            builder.Remove(span.Start, span.Length).Insert(span.Start, rules[name]);
        }

        return new JavaRewriteResult(builder.ToString(), spans.Count, errors);
    }

    public JavaIdentifierSearch FindIdentifier(string text, string identifier)
    {
        ArgumentNullException.ThrowIfNull(text);
        var name = identifier?.Trim() ?? string.Empty;
        CheckIdentifier(name);
        if (text.Length == 0)
        {
            return new JavaIdentifierSearch([], 0);
        }

        var (spans, errors) = Find(text, new HashSet<string>(StringComparer.Ordinal) { name });
        return new JavaIdentifierSearch([.. spans.Select(s => s.Span).OrderBy(s => s.Start)], errors);
    }

    /// <summary>True when <paramref name="name"/> is a Java identifier that is not a reserved word.</summary>
    public static bool IsValidIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name) || Reserved.Contains(name))
        {
            return false;
        }

        if (!(char.IsLetter(name[0]) || name[0] is '_' or '$'))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '$'))
            {
                return false;
            }
        }

        return true;
    }

    private static void CheckIdentifier(string name)
    {
        if (!IsValidIdentifier(name))
        {
            throw new ArgumentException($"'{name}' is not a valid Java identifier (a reserved word or not an identifier).");
        }
    }

    private static (List<(JavaTokenSpan Span, string Name)> Spans, int Errors) Find(string text, HashSet<string> names)
    {
        if (text.Length == 0)
        {
            return ([], 0);
        }

        var found = new List<(int Start, int End, string Name)>();
        var errors = 0;
        using (var lease = JavaGrammar.RentParser())
        using (var tree = lease.Parser.Parse(text) ?? throw new InvalidDataException("The parser returned no tree."))
        {
            var stack = new Stack<Node>();
            stack.Push(tree.RootNode);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node.IsError || node.IsMissing)
                {
                    errors++;
                }

                if (IdentifierNodes.Contains(node.Type))
                {
                    var nodeText = node.Text;
                    if (names.Contains(nodeText))
                    {
                        found.Add((node.StartIndex, node.EndIndex, nodeText));
                    }

                    continue;
                }

                // Every child, not only the named ones: a MISSING token (a ')' the parser had to invent) is anonymous, and it is an error too.
                var children = node.Children;
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    stack.Push(children[i]);
                }
            }

            if (errors == 0 && tree.RootNode.HasError)
            {
                errors = 1;
            }
        }

        if (found.Count == 0)
        {
            return ([], errors);
        }

        var unit = ChooseUnit(text, found);
        var spans = new List<(JavaTokenSpan, string)>(found.Count);
        var utf8 = unit == OffsetUnit.Utf8Bytes ? Utf8Starts(text) : null;
        foreach (var (start, _, name) in found)
        {
            var at = ToCharIndex(start, unit, utf8);
            if (at >= 0 && IsAt(text, at, name))
            {
                spans.Add((new JavaTokenSpan(at, name.Length), name));
            }
        }

        return (spans, errors);
    }

    // The first unit under which every found identifier sits on its own name; characters when several fit (ASCII text: they agree).
    private static OffsetUnit ChooseUnit(string text, List<(int Start, int End, string Name)> found)
    {
        int[]? utf8 = null;
        foreach (var unit in new[] { OffsetUnit.Characters, OffsetUnit.Utf8Bytes, OffsetUnit.Utf16Bytes })
        {
            if (unit == OffsetUnit.Utf8Bytes)
            {
                utf8 = Utf8Starts(text);
            }

            if (found.TrueForAll(f => IsAt(text, ToCharIndex(f.Start, unit, utf8), f.Name)))
            {
                return unit;
            }
        }

        return OffsetUnit.Characters;
    }

    private static int ToCharIndex(int offset, OffsetUnit unit, int[]? utf8Starts) =>
        unit switch
        {
            OffsetUnit.Utf16Bytes => offset % 2 == 0 ? offset / 2 : -1,
            OffsetUnit.Utf8Bytes when utf8Starts is not null => Array.BinarySearch(utf8Starts, offset) is var index and >= 0 ? index : -1,
            OffsetUnit.Utf8Bytes => -1,
            _ => offset,
        };

    // utf8Starts[i] is the UTF-8 byte offset where character i starts. The low half of a surrogate pair gets the middle of its pair's four bytes, where
    // no token can start, so the array stays sorted for the binary search.
    private static int[] Utf8Starts(string text)
    {
        var starts = new int[text.Length + 1];
        var bytes = 0;
        for (var i = 0; i < text.Length; i++)
        {
            starts[i] = bytes;
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                bytes += 4;
                starts[i + 1] = bytes - 2;
                i++;
                continue;
            }

            bytes += c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
        }

        starts[text.Length] = bytes;
        return starts;
    }

    // The name stands at index, and is not part of a longer identifier.
    private static bool IsAt(string text, int index, string name)
    {
        if (index < 0 || index + name.Length > text.Length || string.CompareOrdinal(text, index, name, 0, name.Length) != 0)
        {
            return false;
        }

        var before = index == 0 || !IsPart(text[index - 1]);
        var after = index + name.Length == text.Length || !IsPart(text[index + name.Length]);
        return before && after;
    }

    private static bool IsPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
}
