using System.Text;
using System.Text.RegularExpressions;
using TreeSitter;
using Waymark.Core.Code.Embedded;

namespace Waymark.Languages.TypeScript;

/// <summary>A single-file component turned into TypeScript or JavaScript with the same lines (see <see cref="SfcProjector"/>).</summary>
/// <param name="ParseText">The text the parser reads: script code in its own lines and columns, and one <c>template</c> function per markup region.</param>
/// <param name="TermsText">The text body words come from: script code, markup expressions, visible text and component tag names, in their lines.</param>
/// <param name="Grammar">The tree-sitter grammar the scripts need (TypeScript, Tsx or JavaScript).</param>
/// <param name="IsJavaScript">No script says lang="ts" or lang="tsx".</param>
/// <param name="MarkupDropped">True when some markup could not be read as code and was left out.</param>
internal sealed record SfcProjection(string ParseText, string TermsText, string Grammar, bool IsJavaScript, bool MarkupDropped);

/// <summary>
/// Turns a Vue or Svelte single-file component into one script with exactly the same lines, so the parser's line numbers are the file's:
/// <list type="bullet">
/// <item>The code of every <c>&lt;script&gt;</c> block stays in its lines and columns (Vue's <c>&lt;script&gt;</c> and <c>&lt;script setup&gt;</c>, Svelte's
/// instance and module scripts).</item>
/// <item>A Vue <c>&lt;template&gt;</c>, and each run of Svelte markup, becomes <c>function template() { ... }</c> whose statements are the code of the markup,
/// each on the line where it is written: <c>{{ expr }}</c> and <c>{expr}</c>, bound attributes, the source of <c>v-for</c> and <c>{#each}</c>, and event
/// handlers (<c>@click="save"</c> and <c>on:click={save}</c> call <c>save</c>).</item>
/// <item>Styles and other blocks are left out.</item>
/// </list>
/// Every statement is parsed on its own before it is used, and a template that does not parse loses its statements, so a markup oddity never costs
/// the script its members.
/// </summary>
internal static partial class SfcProjector
{
    private const string TemplateHeader = "function template() {";
    private const string TemplateFooter = "}";

    private static readonly HashSet<string> VueExpressionDirectives = new(StringComparer.Ordinal)
    {
        "v-if", "v-else-if", "v-show", "v-html", "v-text", "v-model", "v-memo",
    };

    [GeneratedRegex("\\blang\\s*=\\s*[\"']?([A-Za-z]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LangAttribute();

    /// <exception cref="GrammarUnavailableException">The tree-sitter grammar could not be loaded.</exception>
    public static SfcProjection Project(string text, bool svelte, bool includeMarkup)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = new TextLines(text);
        var blocks = FindBlocks(text, svelte);
        var scripts = blocks.Where(block => block.Name.Equals("script", StringComparison.OrdinalIgnoreCase)).ToList();
        var languages = scripts.Select(block => LangAttribute().Match(block.Attributes)).Where(match => match.Success).Select(match => match.Groups[1].Value.ToLowerInvariant()).ToList();
        var grammar = languages.Contains("tsx") ? "Tsx" : languages.Any(lang => lang is "ts" or "typescript") ? "TypeScript" : "JavaScript";
        var isJavaScript = grammar == "JavaScript";

        var code = LineProjection.BlankBuffer(text);
        var terms = LineProjection.BlankBuffer(text);
        foreach (var script in scripts)
        {
            LineProjection.Keep(code, text, script.ContentStart, script.ContentEnd);
            LineProjection.Keep(terms, text, script.ContentStart, script.ContentEnd);
        }

        var projection = LineProjection.FromBuffer(code, lines.Count);
        var dropped = false;
        if (lines.Count > 0)
        {
            using var parser = TypeScriptGrammars.CreateParser(grammar);
            var regions = svelte ? SvelteRegions(text, blocks) : VueRegions(blocks);
            foreach (var region in regions)
            {
                var scanner = new MarkupScanner(text, lines, terms, svelte, includeMarkup && !region.Opaque, statement => IsValid(parser, statement));
                scanner.Scan(region.Start, region.End);
                dropped |= !AddTemplate(projection, parser, lines, region, scanner.Statements) || region.Opaque || !includeMarkup;
            }
        }

        return new SfcProjection(projection.Build(), new string(terms), grammar, isJavaScript, dropped);
    }

    private static bool IsValid(Parser parser, string statement)
    {
        using var tree = parser.Parse(statement);
        return tree is not null && !tree.RootNode.HasError;
    }

    /// <summary>Adds one template function over the region; false when its statements had to be left out.</summary>
    private static bool AddTemplate(LineProjection projection, Parser parser, TextLines lines, MarkupRegion region, Dictionary<int, List<string>> statements)
    {
        var first = lines.LineOf(region.FirstContent);
        var last = lines.LineOf(region.LastContent);
        var withStatements = Compose(projection, first, last, statements);
        var ok = IsValid(parser, withStatements);
        if (!ok && !IsValid(parser, Compose(projection, first, last, [])))
        {
            // Even the bare function does not parse with the code that shares its lines: leave the region out.
            return false;
        }

        projection.AddBefore(first, TemplateHeader);
        if (ok)
        {
            foreach (var (line, list) in statements.OrderBy(pair => pair.Key))
            {
                foreach (var statement in list)
                {
                    projection.AddAfter(line, statement);
                }
            }
        }

        projection.AddAfter(last, TemplateFooter);
        return ok;
    }

    private static string Compose(LineProjection projection, int first, int last, Dictionary<int, List<string>> statements)
    {
        var builder = new StringBuilder(TemplateHeader).Append('\n');
        for (var line = first; line <= last; line++)
        {
            builder.Append(projection.Composed(line));
            if (statements.TryGetValue(line, out var list))
            {
                builder.Append(' ').Append(string.Join(' ', list));
            }

            builder.Append('\n');
        }

        return builder.Append(TemplateFooter).ToString();
    }

    // ---- blocks ----

    internal sealed record Block(string Name, int OpenStart, int ContentStart, int ContentEnd, int CloseEnd, string Attributes);

    /// <param name="Start">First character of the markup.</param>
    /// <param name="End">One past its last character.</param>
    /// <param name="FirstContent">First character of the region that is not white space (the template tag for Vue).</param>
    /// <param name="LastContent">Last such character.</param>
    /// <param name="Opaque">A template in another language (pug): it gets its member but no statements.</param>
    private sealed record MarkupRegion(int Start, int End, int FirstContent, int LastContent, bool Opaque);

    /// <summary>
    /// The top-level blocks of a Vue file (every element at the top), or the script and style elements of a Svelte file (the rest is markup).
    /// A script or style ends at the first closing tag of its name, the way the HTML parser reads it; a Vue template counts nested templates.
    /// </summary>
    internal static List<Block> FindBlocks(string text, bool svelte)
    {
        var blocks = new List<Block>();
        var i = 0;
        while (i < text.Length)
        {
            if (At(text, i, "<!--"))
            {
                var close = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 3;
                continue;
            }

            if (text[i] != '<' || i + 1 >= text.Length || !char.IsLetter(text[i + 1]))
            {
                i++;
                continue;
            }

            var nameEnd = i + 1;
            while (nameEnd < text.Length && (char.IsLetterOrDigit(text[nameEnd]) || text[nameEnd] is '-' or ':' or '_'))
            {
                nameEnd++;
            }

            var name = text[(i + 1)..nameEnd];
            var isRaw = name.Equals("script", StringComparison.OrdinalIgnoreCase) || name.Equals("style", StringComparison.OrdinalIgnoreCase);
            if (svelte && !isRaw)
            {
                i = nameEnd;
                continue;
            }

            var tagEnd = TagEnd(text, nameEnd);
            if (tagEnd < 0)
            {
                break;
            }

            var attributes = text[nameEnd..tagEnd];
            if (text[tagEnd - 1] == '/')
            {
                blocks.Add(new Block(name, i, tagEnd + 1, tagEnd + 1, tagEnd + 1, attributes.TrimEnd('/')));
                i = tagEnd + 1;
                continue;
            }

            var contentStart = tagEnd + 1;
            var closeStart = !svelte && name.Equals("template", StringComparison.OrdinalIgnoreCase)
                ? TemplateClose(text, contentStart)
                : IndexOfIgnoreCase(text, "</" + name, contentStart);
            if (closeStart < 0)
            {
                blocks.Add(new Block(name, i, contentStart, text.Length, text.Length, attributes));
                break;
            }

            var closeEnd = text.IndexOf('>', closeStart);
            closeEnd = closeEnd < 0 ? text.Length : closeEnd + 1;
            blocks.Add(new Block(name, i, contentStart, closeStart, closeEnd, attributes));
            i = closeEnd;
        }

        return blocks;
    }

    private static List<MarkupRegion> VueRegions(List<Block> blocks)
    {
        var regions = new List<MarkupRegion>();
        foreach (var block in blocks.Where(b => b.Name.Equals("template", StringComparison.OrdinalIgnoreCase)))
        {
            var lang = LangAttribute().Match(block.Attributes);
            var opaque = lang.Success && !lang.Groups[1].Value.Equals("html", StringComparison.OrdinalIgnoreCase);
            regions.Add(new MarkupRegion(block.ContentStart, block.ContentEnd, block.OpenStart, Math.Max(block.OpenStart, block.CloseEnd - 1), opaque));
        }

        return regions;
    }

    private static List<MarkupRegion> SvelteRegions(string text, List<Block> blocks)
    {
        var regions = new List<MarkupRegion>();
        var position = 0;
        foreach (var block in blocks.OrderBy(b => b.OpenStart).Append(new Block(string.Empty, text.Length, text.Length, text.Length, text.Length, string.Empty)))
        {
            var start = position;
            var end = block.OpenStart;
            var first = start;
            while (first < end && char.IsWhiteSpace(text[first]))
            {
                first++;
            }

            var last = end - 1;
            while (last >= first && char.IsWhiteSpace(text[last]))
            {
                last--;
            }

            if (first <= last)
            {
                regions.Add(new MarkupRegion(start, end, first, last, false));
            }

            position = Math.Max(position, block.CloseEnd);
        }

        return regions;
    }

    private static int TemplateClose(string text, int from)
    {
        var depth = 1;
        var i = from;
        while (i < text.Length)
        {
            var open = IndexOfIgnoreCase(text, "<template", i);
            var close = IndexOfIgnoreCase(text, "</template", i);
            if (close < 0)
            {
                return -1;
            }

            if (open >= 0 && open < close)
            {
                var end = TagEnd(text, open + "<template".Length);
                if (end > 0 && text[end - 1] != '/')
                {
                    depth++;
                }

                i = end < 0 ? open + 1 : end + 1;
                continue;
            }

            depth--;
            if (depth == 0)
            {
                return close;
            }

            i = close + 1;
        }

        return -1;
    }

    /// <summary>The index of the '&gt;' that ends a start tag, skipping quoted attribute values and Svelte's {expressions}; -1 when there is none.</summary>
    internal static int TagEnd(string text, int from)
    {
        var i = from;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '>')
            {
                return i;
            }

            if (c is '"' or '\'')
            {
                var close = text.IndexOf(c, i + 1);
                i = close < 0 ? text.Length : close + 1;
                continue;
            }

            if (c == '{')
            {
                var close = JsClose(text, i);
                i = close < 0 ? text.Length : close + 1;
                continue;
            }

            i++;
        }

        return -1;
    }

    /// <summary>The '}' that closes the '{' at <paramref name="open"/>, skipping JavaScript strings and template literals; -1 when there is none.</summary>
    internal static int JsClose(string text, int open)
    {
        var depth = 0;
        var i = open;
        while (i < text.Length)
        {
            var c = text[i];
            switch (c)
            {
                case '{':
                    depth++;
                    i++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }

                    i++;
                    break;
                case '"':
                case '\'':
                    i = SkipQuoted(text, i);
                    break;
                case '`':
                    i = SkipTemplateLiteral(text, i);
                    break;
                default:
                    i++;
                    break;
            }
        }

        return -1;
    }

    private static int SkipQuoted(string text, int start)
    {
        var quote = text[start];
        var i = start + 1;
        while (i < text.Length && text[i] != quote && text[i] != '\n')
        {
            i += text[i] == '\\' ? 2 : 1;
        }

        return Math.Min(text.Length, i + 1);
    }

    private static int SkipTemplateLiteral(string text, int start)
    {
        var i = start + 1;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\')
            {
                i += 2;
                continue;
            }

            if (c == '`')
            {
                return i + 1;
            }

            if (c == '$' && i + 1 < text.Length && text[i + 1] == '{')
            {
                var close = JsClose(text, i + 1);
                i = close < 0 ? text.Length : close + 1;
                continue;
            }

            i++;
        }

        return text.Length;
    }

    private static bool At(string text, int index, string value) =>
        index + value.Length <= text.Length && string.CompareOrdinal(text, index, value, 0, value.Length) == 0;

    private static int IndexOfIgnoreCase(string text, string value, int from) =>
        from >= text.Length ? -1 : text.IndexOf(value, from, StringComparison.OrdinalIgnoreCase);

    // ---- markup ----

    /// <summary>Reads the code of one markup region into statements per line, and its visible words into the terms buffer.</summary>
    private sealed class MarkupScanner(string text, TextLines lines, char[] terms, bool svelte, bool readCode, Func<string, bool> isValid)
    {
        public Dictionary<int, List<string>> Statements { get; } = [];

        public void Scan(int start, int end)
        {
            var i = start;
            while (i < end)
            {
                if (At(text, i, "<!--"))
                {
                    var close = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = close < 0 || close >= end ? end : close + 3;
                    continue;
                }

                var c = text[i];
                if (!svelte && At(text, i, "{{"))
                {
                    var close = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                    var stop = close < 0 || close > end ? end : close;
                    AddExpression(i, i + 2, stop);
                    i = Math.Min(end, stop + 2);
                    continue;
                }

                if (svelte && c == '{')
                {
                    var close = JsClose(text, i);
                    var stop = close < 0 || close > end ? end : close;
                    OnSvelteBlock(i, i + 1, stop);
                    i = Math.Min(end, stop + 1);
                    continue;
                }

                if (c == '<' && i + 1 < end && (char.IsLetter(text[i + 1]) || text[i + 1] == '/'))
                {
                    i = OnTag(i, end);
                    continue;
                }

                if (!char.IsWhiteSpace(c))
                {
                    terms[i] = c;
                }

                i++;
            }
        }

        private int OnTag(int open, int end)
        {
            var closing = text[open + 1] == '/';
            var nameStart = closing ? open + 2 : open + 1;
            var nameEnd = nameStart;
            while (nameEnd < end && (char.IsLetterOrDigit(text[nameEnd]) || text[nameEnd] is '-' or ':' or '.' or '_'))
            {
                nameEnd++;
            }

            var name = text[nameStart..nameEnd];
            if (name.Length > 0 && (char.IsUpper(name[0]) || name.Contains('-')))
            {
                LineProjection.Keep(terms, text, nameStart, nameEnd);
            }

            var i = nameEnd;
            while (i < end)
            {
                var c = text[i];
                if (c == '>')
                {
                    return i + 1;
                }

                if (c == '/' && i + 1 < end && text[i + 1] == '>')
                {
                    return i + 2;
                }

                if (char.IsWhiteSpace(c) || closing)
                {
                    i++;
                    continue;
                }

                i = OnAttribute(i, end);
            }

            return end;
        }

        private int OnAttribute(int start, int end)
        {
            if (svelte && text[start] == '{')
            {
                // {name} shorthand or {...spread}: a value, not a call.
                var close = JsClose(text, start);
                return close < 0 || close >= end ? end : close + 1;
            }

            var nameEnd = start;
            while (nameEnd < end && !char.IsWhiteSpace(text[nameEnd]) && text[nameEnd] is not ('=' or '>') && !(text[nameEnd] == '/' && nameEnd + 1 < end && text[nameEnd + 1] == '>'))
            {
                nameEnd++;
            }

            if (nameEnd == start)
            {
                return start + 1;
            }

            var name = text[start..nameEnd];
            var i = nameEnd;
            while (i < end && text[i] is ' ' or '\t' or '\n')
            {
                i++;
            }

            if (i >= end || text[i] != '=')
            {
                OnBareAttribute(start, name);
                return nameEnd;
            }

            i++;
            while (i < end && text[i] is ' ' or '\t' or '\n')
            {
                i++;
            }

            if (i >= end)
            {
                return end;
            }

            if (svelte && text[i] == '{')
            {
                var close = JsClose(text, i);
                var stop = close < 0 || close > end ? end : close;
                OnSvelteAttribute(start, name, i + 1, stop, braced: true);
                return Math.Min(end, stop + 1);
            }

            if (text[i] is '"' or '\'')
            {
                var quote = text[i];
                var close = text.IndexOf(quote, i + 1);
                var stop = close < 0 || close > end ? end : close;
                if (svelte)
                {
                    OnSvelteAttribute(start, name, i + 1, stop, braced: false);
                }
                else
                {
                    OnVueAttribute(start, name, i + 1, stop);
                }

                return Math.Min(end, stop + 1);
            }

            var valueEnd = i;
            while (valueEnd < end && !char.IsWhiteSpace(text[valueEnd]) && text[valueEnd] != '>')
            {
                valueEnd++;
            }

            if (svelte)
            {
                OnSvelteAttribute(start, name, i, valueEnd, braced: false);
            }
            else
            {
                OnVueAttribute(start, name, i, valueEnd);
            }

            return valueEnd;
        }

        private void OnBareAttribute(int at, string name)
        {
            // use:tooltip without a value runs the action.
            if (svelte && name.StartsWith("use:", StringComparison.Ordinal))
            {
                var action = ActionName(name);
                if (action.Length > 0)
                {
                    Add(at, action + "();");
                }
            }
        }

        private void OnVueAttribute(int at, string name, int valueStart, int valueEnd)
        {
            var value = text[valueStart..valueEnd];
            if (name.StartsWith('@') || name.StartsWith("v-on:", StringComparison.Ordinal))
            {
                AddHandler(at, valueStart, valueEnd);
            }
            else if (name.StartsWith(':') || name.StartsWith("v-bind:", StringComparison.Ordinal) || name.StartsWith("v-model", StringComparison.Ordinal)
                     || VueExpressionDirectives.Contains(name))
            {
                AddExpression(at, valueStart, valueEnd);
            }
            else if (name == "v-for")
            {
                var separator = IndexOfWord(value, " in ");
                if (separator < 0)
                {
                    separator = IndexOfWord(value, " of ");
                }

                if (separator >= 0)
                {
                    AddExpression(at, valueStart + separator + 4, valueEnd);
                }
            }
        }

        private void OnSvelteAttribute(int at, string name, int valueStart, int valueEnd, bool braced)
        {
            if (!braced)
            {
                // A quoted value may hold {expressions}: class="item {active ? 'on' : ''}".
                var i = valueStart;
                while (i < valueEnd)
                {
                    if (text[i] == '{')
                    {
                        var close = JsClose(text, i);
                        var stop = close < 0 || close > valueEnd ? valueEnd : close;
                        OnSvelteAttribute(at, name, i + 1, stop, braced: true);
                        i = stop + 1;
                        continue;
                    }

                    i++;
                }

                return;
            }

            if (name.StartsWith("on:", StringComparison.Ordinal) || IsSvelteEventProperty(name))
            {
                AddHandler(at, valueStart, valueEnd);
            }
            else if (name.StartsWith("use:", StringComparison.Ordinal))
            {
                var action = ActionName(name);
                var argument = LineProjection.OneLine(text[valueStart..valueEnd]).Trim();
                if (action.Length > 0)
                {
                    Add(at, argument.Length == 0 ? action + "();" : $"{action}({argument});");
                }
            }
            else if (name.StartsWith("bind:", StringComparison.Ordinal) || name.StartsWith("transition:", StringComparison.Ordinal)
                     || name.StartsWith("in:", StringComparison.Ordinal) || name.StartsWith("out:", StringComparison.Ordinal)
                     || name.StartsWith("animate:", StringComparison.Ordinal))
            {
                // A binding names a variable and a transition names a function with options: neither runs code of the component here.
            }
            else
            {
                AddExpression(at, valueStart, valueEnd);
            }
        }

        private static bool IsSvelteEventProperty(string name) =>
            name.Length > 2 && name.StartsWith("on", StringComparison.Ordinal) && name.Skip(2).All(char.IsAsciiLetterLower);

        private static string ActionName(string name)
        {
            var action = name["use:".Length..];
            var modifiers = action.IndexOf('|');
            return modifiers >= 0 ? action[..modifiers] : action;
        }

        private void OnSvelteBlock(int at, int start, int end)
        {
            var inner = text[start..end];
            var trimmed = inner.TrimStart();
            var offset = start + (inner.Length - trimmed.Length);
            if (trimmed.StartsWith('#') || trimmed.StartsWith(':') || trimmed.StartsWith('@') || trimmed.StartsWith('/'))
            {
                var keywordEnd = 0;
                while (keywordEnd < trimmed.Length && !char.IsWhiteSpace(trimmed[keywordEnd]))
                {
                    keywordEnd++;
                }

                var keyword = trimmed[..keywordEnd];
                var rest = trimmed[keywordEnd..];
                var restStart = offset + keywordEnd;
                switch (keyword)
                {
                    case "#if":
                    case "#key":
                    case "@html":
                        AddExpression(at, restStart, end);
                        break;
                    case ":else":
                        var ifAt = rest.IndexOf("if ", StringComparison.Ordinal);
                        if (ifAt >= 0 && rest[..ifAt].Trim().Length == 0)
                        {
                            AddExpression(at, restStart + ifAt + 3, end);
                        }

                        break;
                    case "#each":
                        var asAt = IndexOfWord(rest, " as ");
                        AddExpression(at, restStart, asAt < 0 ? end : restStart + asAt);
                        break;
                    case "#await":
                        var thenAt = IndexOfWord(rest, " then");
                        var catchAt = IndexOfWord(rest, " catch");
                        var stop = new[] { thenAt, catchAt }.Where(index => index >= 0).DefaultIfEmpty(-1).Min();
                        AddExpression(at, restStart, stop < 0 ? end : restStart + stop);
                        break;
                    case "@render":
                        var call = LineProjection.OneLine(rest).Trim();
                        if (call.Length > 0)
                        {
                            Add(at, call + ";");
                        }

                        break;
                    case "@const":
                        var equals = rest.IndexOf('=');
                        if (equals >= 0)
                        {
                            AddExpression(at, restStart + equals + 1, end);
                        }

                        break;
                }

                return;
            }

            AddExpression(at, start, end);
        }

        private static int IndexOfWord(string value, string word) => value.IndexOf(word, StringComparison.Ordinal);

        private void AddHandler(int at, int valueStart, int valueEnd)
        {
            var handler = LineProjection.OneLine(text[valueStart..valueEnd]).Trim();
            if (handler.Length == 0)
            {
                return;
            }

            LineProjection.Keep(terms, text, valueStart, valueEnd);
            if (IsMemberPath(handler))
            {
                Add(at, handler + "();");
                return;
            }

            // An arrow function or an inline statement (count++, a(); b()).
            if (!Add(at, $"({handler});"))
            {
                Add(at, handler.EndsWith(';') ? handler : handler + ";");
            }
        }

        private void AddExpression(int at, int start, int end)
        {
            if (end <= start)
            {
                return;
            }

            var code = LineProjection.OneLine(text[start..end]).Trim();
            if (code.Length == 0)
            {
                return;
            }

            LineProjection.Keep(terms, text, start, end);
            Add(at, $"({code});");
        }

        private bool Add(int at, string statement)
        {
            if (!readCode || !isValid(statement))
            {
                return false;
            }

            var line = lines.LineOf(at);
            if (!Statements.TryGetValue(line, out var list))
            {
                list = [];
                Statements[line] = list;
            }

            list.Add(statement);
            return true;
        }

        private static bool IsMemberPath(string value)
        {
            if (value.Length == 0 || !(char.IsLetter(value[0]) || value[0] is '_' or '$'))
            {
                return false;
            }

            var previousDot = false;
            foreach (var c in value)
            {
                if (c == '.')
                {
                    if (previousDot)
                    {
                        return false;
                    }

                    previousDot = true;
                    continue;
                }

                if (!char.IsLetterOrDigit(c) && c is not ('_' or '$'))
                {
                    return false;
                }

                previousDot = false;
            }

            return !previousDot;
        }
    }
}
