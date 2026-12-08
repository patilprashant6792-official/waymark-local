using System.Text;
using System.Text.RegularExpressions;

namespace Waymark.Languages.Java;

/// <param name="Text">Java text with exactly the lines of the page.</param>
/// <param name="HasCode">False when the page holds no scriptlet, expression or declaration.</param>
/// <param name="Imports">The classes and packages that <c>page import</c> directives name, in order.</param>
internal sealed record JspProjection(string Text, bool HasCode, IReadOnlyList<string> Imports);

/// <summary>
/// Turns a JSP page (<c>.jsp</c>, <c>.jspx</c>, <c>.jspf</c>, <c>.tag</c>, <c>.tagx</c>) into Java with the same lines, as the Razor projector does for C#.
/// <c>&lt;%@ page import %&gt;</c> becomes import statements; <c>&lt;%! %&gt;</c> declarations stay in their lines as members of a class named after the file;
/// scriptlets and <c>&lt;%= %&gt;</c> expressions become statements of <c>_jspService</c>, which is closed before a declaration and opened again
/// after it, so nesting stays valid. The JSPX forms (<c>jsp:scriptlet</c>, <c>jsp:declaration</c>, <c>jsp:expression</c>, <c>jsp:directive.page</c>)
/// map the same way. Comments, markup, Expression Language and tags become blanks; every line break is kept.
/// </summary>
internal static partial class JspProjector
{
    public const string ServiceMethod = "_jspService";

    private const string ServiceOpen = "public void " + ServiceMethod + "() throws Exception { ";

    private enum BlockKind
    {
        Comment,
        Directive,
        Declaration,
        Expression,
        Scriptlet,
    }

    public static JspProjection Project(string text, string className)
    {
        ArgumentNullException.ThrowIfNull(text);
        var blocks = FindBlocks(text);
        var imports = new List<string>();
        foreach (var block in blocks.Where(b => b.Kind == BlockKind.Directive))
        {
            imports.AddRange(ReadImports(text.Substring(block.BodyStart, block.BodyEnd - block.BodyStart)));
        }

        var output = new StringBuilder(text.Length + 256);

        // Every import goes before the class: on the page's first line, which keeps the line count.
        foreach (var import in imports)
        {
            output.Append("import ").Append(import).Append("; ");
        }

        var classOpen = false;
        var serviceOpen = false;
        var position = 0;
        foreach (var block in blocks)
        {
            Blank(output, text, position, block.Start);
            if (block.Kind is BlockKind.Comment or BlockKind.Directive)
            {
                Blank(output, text, block.Start, block.End);
                position = block.End;
                continue;
            }

            if (!classOpen)
            {
                output.Append("public class ").Append(className).Append(" { ");
                classOpen = true;
            }

            var body = Decode(text.Substring(block.BodyStart, block.BodyEnd - block.BodyStart), block.Xml);
            switch (block.Kind)
            {
                case BlockKind.Declaration:
                    if (serviceOpen)
                    {
                        output.Append("} ");
                        serviceOpen = false;
                    }

                    Blank(output, text, block.Start, block.BodyStart);
                    output.Append(body);
                    break;
                case BlockKind.Expression:
                    serviceOpen = OpenService(output, serviceOpen);
                    Blank(output, text, block.Start, block.BodyStart);
                    output.Append("Object _jspOut = (").Append(body).Append(");");
                    break;
                default:
                    serviceOpen = OpenService(output, serviceOpen);
                    Blank(output, text, block.Start, block.BodyStart);
                    output.Append(body).Append(' ');
                    break;
            }

            Blank(output, text, block.BodyEnd, block.End);
            position = block.End;
        }

        Blank(output, text, position, text.Length);
        if (classOpen)
        {
            var closing = (serviceOpen ? " }" : string.Empty) + " }";
            var insertAt = output.Length;
            while (insertAt > 0 && output[insertAt - 1] == '\n')
            {
                insertAt--;
            }

            output.Insert(insertAt, closing);
        }

        return new JspProjection(output.ToString(), classOpen, imports);
    }

    private static bool OpenService(StringBuilder output, bool serviceOpen)
    {
        if (!serviceOpen)
        {
            output.Append(ServiceOpen);
        }

        return true;
    }

    // The span becomes blanks: every line break stays, everything else becomes one space per character.
    private static void Blank(StringBuilder output, string text, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            output.Append(text[i] == '\n' ? '\n' : ' ');
        }
    }

    // JSPX bodies are XML text: CDATA markers go, the five entities are decoded. A decoded entity is shorter, never longer, and never a line break.
    private static string Decode(string body, bool xml)
    {
        if (!xml)
        {
            return body;
        }

        return body
            .Replace("<![CDATA[", "         ", StringComparison.Ordinal)
            .Replace("]]>", "   ", StringComparison.Ordinal)
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }

    /// <summary>The names of a <c>page</c> directive's <c>import</c> attributes, split on commas; other directives give none.</summary>
    internal static IEnumerable<string> ReadImports(string directive)
    {
        var trimmed = directive.TrimStart();
        var isPage = trimmed.StartsWith("page", StringComparison.Ordinal) || trimmed.StartsWith("jsp:directive.page", StringComparison.Ordinal);
        if (!isPage)
        {
            yield break;
        }

        foreach (Match match in ImportRegex().Matches(directive))
        {
            var value = match.Groups["double"].Success ? match.Groups["double"].Value : match.Groups["single"].Value;
            foreach (var name in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (ImportNameRegex().IsMatch(name))
                {
                    yield return name;
                }
            }
        }
    }

    private static List<Block> FindBlocks(string text)
    {
        var blocks = new List<Block>();
        var index = 0;
        while (index < text.Length)
        {
            var classic = text.IndexOf("<%", index, StringComparison.Ordinal);
            var xml = text.IndexOf("<jsp:", index, StringComparison.Ordinal);
            if (classic < 0 && xml < 0)
            {
                break;
            }

            var block = xml >= 0 && (classic < 0 || xml < classic) ? ReadXml(text, xml) : ReadClassic(text, classic);
            if (block is null)
            {
                // Unclosed or unknown: skip the opener and keep looking, so broken markup never hides the blocks after it.
                index = (xml >= 0 && (classic < 0 || xml < classic) ? xml : classic) + 2;
                continue;
            }

            blocks.Add(block);
            index = block.End;
        }

        return blocks;
    }

    private static Block? ReadClassic(string text, int start)
    {
        if (string.CompareOrdinal(text, start, "<%--", 0, 4) == 0)
        {
            var close = text.IndexOf("--%>", start + 4, StringComparison.Ordinal);
            var end = close < 0 ? text.Length : close + 4;
            return new Block(BlockKind.Comment, start, end, end, end, false);
        }

        var marker = start + 2 < text.Length ? text[start + 2] : '\0';
        var (kind, bodyStart) = marker switch
        {
            '@' => (BlockKind.Directive, start + 3),
            '!' => (BlockKind.Declaration, start + 3),
            '=' => (BlockKind.Expression, start + 3),
            _ => (BlockKind.Scriptlet, start + 2),
        };
        var closeAt = text.IndexOf("%>", bodyStart, StringComparison.Ordinal);
        if (closeAt >= 0)
        {
            return new Block(kind, start, bodyStart, closeAt, closeAt + 2, false);
        }

        // No %> anywhere after it: a scriptlet, expression or declaration runs to the end of the page, as the JSP compiler reads it before it
        // reports the error, so its code and calls are kept (N15). An unclosed directive is dropped.
        return kind == BlockKind.Directive ? null : new Block(kind, start, bodyStart, text.Length, text.Length, false);
    }

    private static Block? ReadXml(string text, int start)
    {
        foreach (var (tag, kind) in XmlTags)
        {
            if (string.CompareOrdinal(text, start, tag, 0, tag.Length) != 0)
            {
                continue;
            }

            var after = start + tag.Length;
            if (after >= text.Length || !(text[after] == '>' || text[after] == '/' || char.IsWhiteSpace(text[after])))
            {
                continue;
            }

            var openEnd = text.IndexOf('>', after);
            if (openEnd < 0)
            {
                return null;
            }

            if (kind == BlockKind.Directive)
            {
                // <jsp:directive.page import="..."/>: the attributes are the body.
                return new Block(kind, start, start + 1, openEnd, openEnd + 1, true);
            }

            if (text[openEnd - 1] == '/')
            {
                return new Block(BlockKind.Comment, start, openEnd + 1, openEnd + 1, openEnd + 1, true);
            }

            var closeTag = "</" + tag[1..] + ">";
            var close = text.IndexOf(closeTag, openEnd + 1, StringComparison.Ordinal);
            return close < 0 ? null : new Block(kind, start, openEnd + 1, close, close + closeTag.Length, true);
        }

        return null;
    }

    private static readonly (string Tag, BlockKind Kind)[] XmlTags =
    [
        ("<jsp:scriptlet", BlockKind.Scriptlet),
        ("<jsp:declaration", BlockKind.Declaration),
        ("<jsp:expression", BlockKind.Expression),
        ("<jsp:directive.page", BlockKind.Directive),
        ("<jsp:directive.include", BlockKind.Directive),
        ("<jsp:directive.tag", BlockKind.Directive),
    ];

    private sealed record Block(BlockKind Kind, int Start, int BodyStart, int BodyEnd, int End, bool Xml);

    [GeneratedRegex(@"\bimport\s*=\s*(?:""(?<double>[^""]*)""|'(?<single>[^']*)')", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ImportRegex();

    [GeneratedRegex(@"^(?:static\s+)?[A-Za-z_$][\w$]*(?:\.[A-Za-z_$][\w$]*)*(?:\.\*)?$")]
    private static partial Regex ImportNameRegex();
}
