using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Waymark.Core.Code;
using Waymark.Core.Code.Embedded;

namespace Waymark.Modules.Code.Razor;

/// <summary>
/// Turns a .razor component or a .cshtml view into C# with exactly the same lines, so Roslyn's line numbers are the file's:
/// <list type="bullet">
/// <item>Line 1 opens <c>public partial class &lt;FileName&gt;</c>; the class is never closed in the text, Roslyn closes it at the end of the file.</item>
/// <item>The body of <c>@code { }</c> and <c>@functions { }</c> stays in its lines as class members; Roslyn itself finds where the block ends.</item>
/// <item><c>@inject T Name</c> becomes an <c>[Inject]</c> property in its line; the other directives are read into <see cref="RazorProjection"/> and their lines are left empty.</item>
/// <item>Each run of markup lines becomes one render method (<c>BuildRenderTree</c> for a component, <c>ExecuteAsync</c> for a view) whose statements are
/// the C# of the markup: <c>@x</c> and <c>@(x)</c> expressions, event handlers (<c>@onclick="Save"</c> calls <c>Save</c>), the headers of <c>@if</c>,
/// <c>@foreach</c> and the like, and the code of <c>@{ }</c> blocks.</item>
/// </list>
/// Every piece of markup C# is parsed on its own before it is used, and a render method that does not parse is rebuilt from less (no @{ } code,
/// then nothing), so broken markup can never swallow the members after it.
/// </summary>
internal static class RazorProjector
{
    private const string MemberBlockPrefix = "class __RazorBlock ";

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest, DocumentationMode.None, SourceCodeKind.Regular);

    private static readonly HashSet<string> LineDirectives = new(StringComparer.Ordinal)
    {
        "namespace", "inject", "inherits", "implements", "typeparam", "attribute", "page", "layout", "model", "rendermode",
        "preservewhitespace", "addTagHelper", "removeTagHelper", "tagHelperPrefix",
    };

    private static readonly HashSet<string> ControlKeywords = new(StringComparer.Ordinal) { "if", "while", "switch", "foreach", "for", "lock" };

    private static readonly HashSet<string> SkippedKeywords = new(StringComparer.Ordinal) { "else", "do", "try", "finally", "section" };

    public static RazorProjection Project(string text, string relativePath, bool includeMarkup)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(relativePath);
        var scan = new Scan(text, relativePath, includeMarkup);
        scan.Run();
        return scan.Build();
    }

    /// <summary>True when the C# parses as one statement without any error.</summary>
    internal static bool IsStatement(string statement)
    {
        var parsed = SyntaxFactory.ParseStatement(statement, 0, ParseOptions, consumeFullText: true);
        return !parsed.ContainsDiagnostics;
    }

    private static bool IsMethod(string declaration)
    {
        var parsed = SyntaxFactory.ParseMemberDeclaration(declaration, 0, ParseOptions, consumeFullText: true);
        return parsed is MethodDeclarationSyntax && !parsed.ContainsDiagnostics;
    }

    private sealed class Scan(string text, string relativePath, bool includeMarkup)
    {
        private readonly TextLines _lines = new(text);
        private readonly char[] _code = LineProjection.BlankBuffer(text);
        private readonly char[] _terms = LineProjection.BlankBuffer(text);
        private readonly List<string> _usings = [];
        private readonly List<string> _attributes = [];
        private readonly List<string> _implements = [];
        private readonly List<string> _typeParameters = [];
        private string? _namespace;
        private string? _inherits;
        private string? _model;
        private bool _isPage;
        private bool[] _memberLine = [];
        private bool[] _directiveLine = [];
        private bool[] _contentLine = [];
        private bool[] _blockCodeLine = [];
        private List<string>?[] _snippets = [];
        private string?[] _declarations = [];

        private bool IsView => relativePath.EndsWith(EmbeddedFormats.Cshtml, StringComparison.OrdinalIgnoreCase);

        private bool IsImports
        {
            get
            {
                var name = Path.GetFileName(relativePath);
                return name.Equals("_Imports.razor", StringComparison.OrdinalIgnoreCase) || name.Equals("_ViewImports.cshtml", StringComparison.OrdinalIgnoreCase);
            }
        }

        public void Run()
        {
            var count = _lines.Count;
            _memberLine = new bool[count + 1];
            _directiveLine = new bool[count + 1];
            _contentLine = new bool[count + 1];
            _blockCodeLine = new bool[count + 1];
            _snippets = new List<string>?[count + 1];
            _declarations = new string?[count + 1];
            ScanRange(0, text.Length, raw: false);
        }

        public RazorProjection Build()
        {
            var count = _lines.Count;
            var className = EmbeddedFormats.ComponentName(relativePath);
            var projection = LineProjection.FromBuffer(_code, count);
            var markupDropped = false;
            for (var line = 1; line <= count; line++)
            {
                if (_declarations[line] is { } declaration)
                {
                    projection.SetBase(line, declaration);
                }
            }

            if (!IsImports && count > 0)
            {
                var typeParameters = _typeParameters.Count == 0 ? string.Empty : "<" + string.Join(", ", _typeParameters) + ">";
                projection.AddBefore(1, $"public partial class {className}{typeParameters} {{");
            }

            if (!IsImports)
            {
                foreach (var (first, last) in Regions())
                {
                    markupDropped |= !AddRegion(projection, first, last);
                }
            }

            var bases = new List<string>();
            if (_inherits is not null)
            {
                bases.Add(_inherits);
            }
            else if (IsView)
            {
                bases.Add(_isPage ? "Page" : _model is null ? "RazorPage" : $"RazorPage<{_model}>");
            }
            else
            {
                bases.Add("ComponentBase");
            }

            bases.AddRange(_implements);
            return new RazorProjection(
                projection.Build(),
                new string(_terms),
                className,
                !IsImports,
                _namespace,
                _usings,
                _attributes,
                bases,
                _typeParameters.Count == 0 ? string.Empty : "<" + string.Join(", ", _typeParameters) + ">",
                _isPage,
                IsView,
                IsImports,
                markupDropped);
        }

        // A run of lines that are neither directives nor member lines, trimmed to the lines that hold markup, code or a statement.
        private IEnumerable<(int First, int Last)> Regions()
        {
            var count = _lines.Count;
            var line = 1;
            while (line <= count)
            {
                if (_memberLine[line] || _directiveLine[line])
                {
                    line++;
                    continue;
                }

                var start = line;
                while (line <= count && !_memberLine[line] && !_directiveLine[line])
                {
                    line++;
                }

                var end = line - 1;
                var first = start;
                while (first <= end && !HasSomething(first))
                {
                    first++;
                }

                var last = end;
                while (last >= first && !HasSomething(last))
                {
                    last--;
                }

                if (first <= last)
                {
                    yield return (first, last);
                }
            }
        }

        private bool HasSomething(int line) => _contentLine[line] || _blockCodeLine[line] || _snippets[line] is { Count: > 0 };

        /// <summary>Adds one render method over the lines; false when some of its markup C# had to be left out.</summary>
        private bool AddRegion(LineProjection projection, int first, int last)
        {
            var header = IsView ? "public override async System.Threading.Tasks.Task ExecuteAsync() {" : "protected override void BuildRenderTree() {";
            if (!includeMarkup)
            {
                ClearRegionCode(projection, first, last);
                Apply(projection, first, last, header, withSnippets: false);
                return false;
            }

            // Full region first, then without the code of @{ } blocks, then with the header and footer only: the method must parse, or it could
            // swallow the members that follow it.
            if (Fits(projection, first, last, header, withCode: true, withSnippets: true))
            {
                Apply(projection, first, last, header, withSnippets: true);
                return true;
            }

            ClearRegionCode(projection, first, last);
            if (Fits(projection, first, last, header, withCode: false, withSnippets: true))
            {
                Apply(projection, first, last, header, withSnippets: true);
                return false;
            }

            Apply(projection, first, last, header, withSnippets: false);
            return false;
        }

        private bool Fits(LineProjection projection, int first, int last, string header, bool withCode, bool withSnippets)
        {
            var builder = new StringBuilder(header).Append('\n');
            for (var line = first; line <= last; line++)
            {
                if (withCode)
                {
                    builder.Append(projection.BaseOf(line));
                }

                if (withSnippets && _snippets[line] is { } snippets)
                {
                    builder.Append(' ').Append(string.Join(' ', snippets));
                }

                builder.Append('\n');
            }

            return IsMethod(builder.Append('}').ToString());
        }

        private void ClearRegionCode(LineProjection projection, int first, int last)
        {
            for (var line = first; line <= last; line++)
            {
                if (_blockCodeLine[line])
                {
                    projection.SetBase(line, string.Empty);
                }
            }
        }

        private void Apply(LineProjection projection, int first, int last, string header, bool withSnippets)
        {
            projection.AddBefore(first, header);
            if (withSnippets)
            {
                for (var line = first; line <= last; line++)
                {
                    if (_snippets[line] is { } snippets)
                    {
                        foreach (var snippet in snippets)
                        {
                            projection.AddAfter(line, snippet);
                        }
                    }
                }
            }

            projection.AddAfter(last, "}");
        }

        // ---- scanning ----

        /// <param name="raw">Inside a script or style element: only @ expressions count, the text is not kept for search.</param>
        private void ScanRange(int start, int end, bool raw)
        {
            var i = start;
            while (i < end)
            {
                var c = text[i];
                if (c == '@')
                {
                    i = OnAt(i, end);
                    continue;
                }

                if (c == '<' && !raw)
                {
                    i = OnTag(i, end);
                    continue;
                }

                if (raw && c == '<' && IsClosingRaw(i))
                {
                    return;
                }

                if (!char.IsWhiteSpace(c))
                {
                    MarkContent(i);
                    if (!raw)
                    {
                        _terms[i] = c;
                    }
                }

                i++;
            }
        }

        private bool IsClosingRaw(int i) =>
            Matches(i, "</script") || Matches(i, "</style");

        private int OnAt(int at, int end)
        {
            var next = at + 1;
            if (next >= end)
            {
                return end;
            }

            var c = text[next];
            if (c == '@')
            {
                return next + 1;
            }

            if (c == '*')
            {
                var close = text.IndexOf("*@", next + 1, StringComparison.Ordinal);
                return close < 0 ? end : close + 2;
            }

            // name@example.com is text, not code.
            if (at > 0 && char.IsLetterOrDigit(text[at - 1]))
            {
                MarkContent(at);
                return next;
            }

            if (c == '(')
            {
                var close = FindBalanced(next, '(', ')', end);
                var stop = close < 0 ? EndOfLine(next) : close;
                AddExpression(at, text[(next + 1)..Math.Max(next + 1, stop)]);
                return close < 0 ? stop : close + 1;
            }

            if (c == '{')
            {
                return OnStatementBlock(at, next, end);
            }

            if (c == ':')
            {
                MarkContent(at);
                return next + 1;
            }

            if (!IsIdentifierStart(c))
            {
                MarkContent(at);
                return next;
            }

            var wordEnd = IdentifierEnd(next);
            var word = text[next..wordEnd];
            var atLineStart = IsLineStart(at);
            if (word is "code" or "functions")
            {
                var brace = SkipSpaces(wordEnd);
                if (brace < end && text[brace] == '{')
                {
                    return OnMemberBlock(at, brace);
                }

                return wordEnd;
            }

            if (atLineStart && word == "using" && SkipSpaces(wordEnd) < end && text[SkipSpaces(wordEnd)] != '(')
            {
                return OnDirective(at, word, wordEnd);
            }

            if (atLineStart && LineDirectives.Contains(word))
            {
                return OnDirective(at, word, wordEnd);
            }

            if (ControlKeywords.Contains(word) || word is "using" or "catch")
            {
                var open = SkipSpaces(wordEnd);
                if (open < end && text[open] == '(')
                {
                    var close = FindBalanced(open, '(', ')', end);
                    if (close < 0)
                    {
                        return EndOfLine(open);
                    }

                    if (word != "catch")
                    {
                        AddStatement(at, $"{word} ({LineProjection.OneLine(text[(open + 1)..close])}) {{ }}");
                    }

                    return close + 1;
                }

                return wordEnd;
            }

            if (SkippedKeywords.Contains(word))
            {
                return wordEnd;
            }

            if (word == "await")
            {
                var expressionStart = SkipSpaces(wordEnd);
                if (expressionStart < end && IsIdentifierStart(text[expressionStart]))
                {
                    var expressionEnd = ImplicitEnd(expressionStart, end);
                    AddExpression(at, text[expressionStart..expressionEnd]);
                    return expressionEnd;
                }

                return wordEnd;
            }

            var implicitEnd = ImplicitEnd(next, end);
            AddExpression(at, text[next..implicitEnd]);
            return implicitEnd;
        }

        private int OnDirective(int at, string word, int wordEnd)
        {
            var lineEnd = EndOfLine(wordEnd);
            var value = text[wordEnd..lineEnd].Trim();
            var line = _lines.LineOf(at);
            _directiveLine[line] = true;
            switch (word)
            {
                case "using":
                    var target = value.TrimEnd(';').Trim();
                    if (target.Length > 0)
                    {
                        _usings.Add(FormatUsing(target));
                    }

                    break;
                case "namespace":
                    _namespace = value.TrimEnd(';').Trim();
                    break;
                case "inject":
                    var split = value.LastIndexOf(' ');
                    if (split > 0)
                    {
                        var declaration = $"[Inject] public {value[..split].Trim()} {value[(split + 1)..].Trim()} {{ get; set; }}";
                        if (SyntaxFactory.ParseMemberDeclaration(declaration, 0, ParseOptions, consumeFullText: true) is PropertyDeclarationSyntax property && !property.ContainsDiagnostics)
                        {
                            _declarations[line] = declaration;
                        }
                    }

                    break;
                case "inherits":
                    _inherits = value;
                    break;
                case "implements":
                    _implements.Add(value);
                    break;
                case "typeparam":
                    var name = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (name is not null)
                    {
                        _typeParameters.Add(name);
                    }

                    break;
                case "attribute":
                    var attribute = value.Trim();
                    if (attribute.StartsWith('[') && attribute.EndsWith(']'))
                    {
                        attribute = attribute[1..^1].Trim();
                    }

                    if (attribute.Length > 0)
                    {
                        _attributes.Add(attribute);
                    }

                    break;
                case "page":
                    _isPage = true;
                    _attributes.Add(value.Length == 0 ? "Route" : $"Route({value})");
                    break;
                case "layout":
                    _attributes.Add($"Layout(typeof({value}))");
                    break;
                case "model":
                    _model = value;
                    // The view's Model property, as Razor generates it, so a call through Model (Model.Load()) has a known receiver type.
                    var model = $"public {value} Model {{ get; }}";
                    if (SyntaxFactory.ParseMemberDeclaration(model, 0, ParseOptions, consumeFullText: true) is PropertyDeclarationSyntax modelProperty && !modelProperty.ContainsDiagnostics)
                    {
                        _declarations[line] = model;
                    }

                    break;
                case "rendermode":
                    _attributes.Add($"RenderMode({value})");
                    break;
            }

            return lineEnd;
        }

        private static string FormatUsing(string target)
        {
            var squashed = string.Join(' ', target.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var equals = squashed.IndexOf('=');
            return equals > 0 ? $"{squashed[..equals].Trim()} = {squashed[(equals + 1)..].Trim()}" : squashed;
        }

        // @code { } and @functions { }: class members. Roslyn finds the closing brace, so strings, raw strings and comments with braces are no trouble.
        private int OnMemberBlock(int at, int brace)
        {
            var close = MemberBlockEnd(brace);
            var last = close < 0 ? text.Length : close;
            LineProjection.Keep(_code, text, brace + 1, last);
            LineProjection.Keep(_terms, text, brace + 1, last);
            var firstLine = _lines.LineOf(at);
            var lastLine = _lines.LineOf(Math.Max(at, last - 1 < 0 ? 0 : close < 0 ? text.Length - 1 : close));
            for (var line = firstLine; line <= lastLine; line++)
            {
                _memberLine[line] = true;
            }

            return close < 0 ? text.Length : close + 1;
        }

        private int MemberBlockEnd(int brace)
        {
            var member = SyntaxFactory.ParseMemberDeclaration(MemberBlockPrefix + text[brace..], 0, ParseOptions, consumeFullText: false);
            if (member is ClassDeclarationSyntax type && !type.CloseBraceToken.IsMissing)
            {
                return brace + type.CloseBraceToken.SpanStart - MemberBlockPrefix.Length;
            }

            return -1;
        }

        // @{ }: statements of the render method, with markup lines inside them (which are scanned for expressions, never kept as code).
        private int OnStatementBlock(int at, int brace, int end)
        {
            var close = StatementBlockEnd(brace, end);
            var last = close < 0 ? end : close;
            _code[brace] = '{';
            if (close >= 0)
            {
                _code[close] = '}';
            }

            // The line of the closing brace belongs to the block (it holds the '}' kept in the code), even when the brace is the first thing on it.
            var firstLine = _lines.LineOf(at);
            var lastLine = _lines.LineOf(close >= 0 ? close : Math.Max(brace, last - 1));
            for (var line = firstLine; line <= lastLine; line++)
            {
                _blockCodeLine[line] = true;
                var lineStart = Math.Max(_lines.StartOf(line), brace + 1);
                var lineEnd = Math.Min(EndOfLine(_lines.StartOf(line)), last);
                if (lineStart >= lineEnd)
                {
                    continue;
                }

                if (IsMarkupLine(lineStart, lineEnd))
                {
                    ScanRange(lineStart, lineEnd, raw: false);
                }
                else
                {
                    LineProjection.Keep(_code, text, lineStart, lineEnd);
                    LineProjection.Keep(_terms, text, lineStart, lineEnd);
                }
            }

            return close < 0 ? end : close + 1;
        }

        private bool IsMarkupLine(int start, int end)
        {
            var first = start;
            while (first < end && char.IsWhiteSpace(text[first]))
            {
                first++;
            }

            if (first >= end)
            {
                return false;
            }

            if (text[first] == '@' && first + 1 < end && text[first + 1] == ':')
            {
                return true;
            }

            return text[first] == '<' && first + 1 < end && (char.IsLetter(text[first + 1]) || text[first + 1] == '/' || text[first + 1] == '!');
        }

        /// <summary>The matching '}' of a @{ block, skipping strings, characters, comments and markup lines; -1 when there is none.</summary>
        private int StatementBlockEnd(int brace, int end)
        {
            var depth = 0;
            var i = brace;
            while (i < end)
            {
                if (IsLineStart(i) && i > brace)
                {
                    var lineEnd = EndOfLine(i);
                    if (IsMarkupLine(i, lineEnd))
                    {
                        i = lineEnd;
                        continue;
                    }
                }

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
                    case '/':
                    case '@' when i + 1 < end && text[i + 1] is '"' or '*':
                    case '$' when i + 1 < end && text[i + 1] is '"' or '@':
                        i = SkipLiteralOrComment(i, end);
                        break;
                    default:
                        i++;
                        break;
                }
            }

            return -1;
        }

        // ---- tags ----

        private int OnTag(int open, int end)
        {
            if (Matches(open, "<!--"))
            {
                var close = text.IndexOf("-->", open + 4, StringComparison.Ordinal);
                return close < 0 ? end : close + 3;
            }

            var nameStart = open + 1;
            var closing = nameStart < end && text[nameStart] == '/';
            if (closing)
            {
                nameStart++;
            }

            if (nameStart >= end || !char.IsLetter(text[nameStart]))
            {
                MarkContent(open);
                _terms[open] = ' ';
                return open + 1;
            }

            var nameEnd = nameStart;
            while (nameEnd < end && (char.IsLetterOrDigit(text[nameEnd]) || text[nameEnd] is '-' or ':' or '.' or '_'))
            {
                nameEnd++;
            }

            var name = text[nameStart..nameEnd];
            MarkContent(open);
            if (char.IsUpper(name[0]) || name.Contains('-'))
            {
                LineProjection.Keep(_terms, text, nameStart, nameEnd);
            }

            var i = nameEnd;
            var isComponent = char.IsUpper(name[0]);
            while (i < end)
            {
                var c = text[i];
                if (c == '>')
                {
                    i++;
                    break;
                }

                if (c == '/' && i + 1 < end && text[i + 1] == '>')
                {
                    i += 2;
                    return i;
                }

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                i = OnAttribute(i, end, isComponent);
            }

            if (!closing && (name.Equals("script", StringComparison.OrdinalIgnoreCase) || name.Equals("style", StringComparison.OrdinalIgnoreCase)))
            {
                var stop = text.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
                var rawEnd = stop < 0 ? end : Math.Min(stop, end);
                ScanRange(i, rawEnd, raw: true);
                return rawEnd;
            }

            return i;
        }

        private int OnAttribute(int start, int end, bool isComponent)
        {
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
            var i = SkipSpaces(nameEnd);
            if (i >= end || text[i] != '=')
            {
                return nameEnd;
            }

            i = SkipSpaces(i + 1);
            if (i >= end)
            {
                return end;
            }

            int valueStart;
            int valueEnd;
            int next;
            if (text[i] is '"' or '\'')
            {
                var quote = text[i];
                valueStart = i + 1;
                var close = text.IndexOf(quote, valueStart);
                valueEnd = close < 0 || close > end ? end : close;
                next = Math.Min(end, valueEnd + 1);
            }
            else
            {
                valueStart = i;
                valueEnd = i;
                while (valueEnd < end && !char.IsWhiteSpace(text[valueEnd]) && text[valueEnd] != '>')
                {
                    valueEnd++;
                }

                next = valueEnd;
            }

            var value = text[valueStart..valueEnd];
            var isEvent = (name.StartsWith("@on", StringComparison.Ordinal) && !name.Contains(':'))
                || (isComponent && name.Length > 2 && name.StartsWith("On", StringComparison.Ordinal) && char.IsUpper(name[2]));
            var isCallback = name.StartsWith("@bind", StringComparison.Ordinal) && (name.EndsWith(":set", StringComparison.Ordinal) || name.EndsWith(":after", StringComparison.Ordinal));
            if (isEvent || isCallback)
            {
                AddHandler(start, value);
            }
            else if (name.StartsWith('@'))
            {
                var expression = value.Trim().TrimStart('@');
                if (expression.Length > 0 && !name.Contains(':'))
                {
                    AddExpression(start, expression);
                }
            }
            else
            {
                ScanRange(valueStart, valueEnd, raw: true);
            }

            return next;
        }

        // ---- statements ----

        private void AddHandler(int at, string value)
        {
            var handler = value.Trim();
            if (handler.StartsWith('@'))
            {
                handler = handler[1..].Trim();
            }

            if (handler.Length == 0)
            {
                return;
            }

            handler = LineProjection.OneLine(handler);
            if (IsMemberPath(handler))
            {
                AddStatement(at, handler + "();");
                return;
            }

            if (!TryAdd(at, $"_ = {handler};"))
            {
                TryAdd(at, $"_ = ({handler});");
            }
        }

        private void AddExpression(int at, string expression)
        {
            var code = LineProjection.OneLine(expression).Trim();
            if (code.StartsWith("await ", StringComparison.Ordinal))
            {
                code = code["await ".Length..].Trim();
            }

            if (code.Length == 0)
            {
                return;
            }

            MarkContent(at);
            var start = text.IndexOf(expression, at, StringComparison.Ordinal);
            if (start >= 0)
            {
                LineProjection.Keep(_terms, text, start, start + expression.Length);
            }

            if (!TryAdd(at, $"_ = {code};"))
            {
                TryAdd(at, $"_ = ({code});");
            }
        }

        private void AddStatement(int at, string statement)
        {
            MarkContent(at);
            TryAdd(at, statement);
        }

        private bool TryAdd(int at, string statement)
        {
            if (!includeMarkup || !IsStatement(statement))
            {
                return false;
            }

            var line = _lines.LineOf(at);
            (_snippets[line] ??= []).Add(statement);
            return true;
        }

        // ---- text helpers ----

        private void MarkContent(int offset) => _contentLine[_lines.LineOf(offset)] = true;

        private bool Matches(int at, string value) =>
            at + value.Length <= text.Length && string.Compare(text, at, value, 0, value.Length, StringComparison.OrdinalIgnoreCase) == 0;

        private bool IsLineStart(int offset)
        {
            for (var i = offset - 1; i >= 0; i--)
            {
                if (text[i] == '\n')
                {
                    return true;
                }

                if (!char.IsWhiteSpace(text[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private int EndOfLine(int offset)
        {
            var end = text.IndexOf('\n', Math.Min(offset, text.Length));
            return end < 0 ? text.Length : end;
        }

        private int SkipSpaces(int offset)
        {
            var i = offset;
            while (i < text.Length && text[i] is ' ' or '\t')
            {
                i++;
            }

            return i;
        }

        private int IdentifierEnd(int start)
        {
            var i = start;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
            {
                i++;
            }

            return i;
        }

        /// <summary>The end of an implicit expression: names joined by '.' or '?.', with calls and indexers, the way Razor reads <c>@Model.Items[0].Name</c>.</summary>
        private int ImplicitEnd(int start, int end)
        {
            var i = IdentifierEnd(start);
            while (i < end)
            {
                var c = text[i];
                if (c is '(' or '[')
                {
                    var close = FindBalanced(i, c, c == '(' ? ')' : ']', end);
                    if (close < 0)
                    {
                        break;
                    }

                    i = close + 1;
                }
                else if (c == '.' && i + 1 < end && IsIdentifierStart(text[i + 1]))
                {
                    i = IdentifierEnd(i + 1);
                }
                else if (c == '?' && i + 2 < end && text[i + 1] == '.' && IsIdentifierStart(text[i + 2]))
                {
                    i = IdentifierEnd(i + 2);
                }
                else
                {
                    break;
                }
            }

            return i;
        }

        /// <summary>The index of the bracket that closes the one at <paramref name="open"/>, skipping C# strings and characters; -1 when there is none.</summary>
        private int FindBalanced(int open, char opening, char closing, int end)
        {
            var depth = 0;
            var i = open;
            while (i < end)
            {
                var c = text[i];
                if (c == opening)
                {
                    depth++;
                    i++;
                }
                else if (c == closing)
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }

                    i++;
                }
                else if (c is '"' or '\'' || (c is '@' or '$' && i + 1 < end && text[i + 1] == '"'))
                {
                    i = SkipLiteralOrComment(i, end);
                }
                else
                {
                    i++;
                }
            }

            return -1;
        }

        /// <summary>Skips a C# string (regular, verbatim, interpolated, raw), a character literal or a comment that starts at <paramref name="start"/>.</summary>
        private int SkipLiteralOrComment(int start, int end)
        {
            var c = text[start];
            if (c == '/')
            {
                if (start + 1 < end && text[start + 1] == '/')
                {
                    return EndOfLine(start);
                }

                if (start + 1 < end && text[start + 1] == '*')
                {
                    var close = text.IndexOf("*/", start + 2, StringComparison.Ordinal);
                    return close < 0 ? end : close + 2;
                }

                return start + 1;
            }

            if (c == '@' && start + 1 < end && text[start + 1] == '*')
            {
                var close = text.IndexOf("*@", start + 2, StringComparison.Ordinal);
                return close < 0 ? end : close + 2;
            }

            var i = start;
            var verbatim = false;
            while (i < end && text[i] is '@' or '$')
            {
                verbatim |= text[i] == '@';
                i++;
            }

            if (i >= end)
            {
                return end;
            }

            var quote = text[i];
            if (quote == '\'')
            {
                i++;
                while (i < end && text[i] != '\'' && text[i] != '\n')
                {
                    i += text[i] == '\\' ? 2 : 1;
                }

                return Math.Min(end, i + 1);
            }

            if (quote != '"')
            {
                return i + 1;
            }

            // Raw string: three or more quotes, closed by the same number.
            var quotes = 0;
            while (i + quotes < end && text[i + quotes] == '"')
            {
                quotes++;
            }

            if (quotes >= 3)
            {
                var fence = new string('"', quotes);
                var close = text.IndexOf(fence, i + quotes, StringComparison.Ordinal);
                return close < 0 ? end : close + quotes;
            }

            i++;
            while (i < end)
            {
                var d = text[i];
                if (verbatim)
                {
                    if (d == '"')
                    {
                        if (i + 1 < end && text[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }

                        return i + 1;
                    }
                }
                else
                {
                    if (d == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (d == '"' || d == '\n')
                    {
                        return i + 1;
                    }
                }

                i++;
            }

            return end;
        }

        private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';

        private static bool IsMemberPath(string value)
        {
            if (value.Length == 0 || !IsIdentifierStart(value[0]))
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

                if (!char.IsLetterOrDigit(c) && c != '_')
                {
                    return false;
                }

                previousDot = false;
            }

            return !previousDot;
        }
    }
}
