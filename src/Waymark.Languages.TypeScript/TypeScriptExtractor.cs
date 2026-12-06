using System.Text;
using TreeSitter;
using Waymark.Core.Code;

namespace Waymark.Languages.TypeScript;

internal sealed record TypeScriptExtraction(
    IReadOnlyList<string> Imports,
    IReadOnlyList<CodeTypeEntry> Types,
    IReadOnlyList<CodeMemberEntry> Members,
    IReadOnlyList<CodeCallSiteEntry> CallSites,
    bool Truncated);

/// <summary>
/// Reads the declarations of one parsed TypeScript or JavaScript file into types, members and call sites. Statements are walked recursively (nesting is
/// shallow); expressions are scanned with an explicit stack, so a very deep expression cannot overflow the stack. One instance per file.
/// </summary>
/// <remarks>
/// Mapping: a class is a Class, an interface an Interface, an enum an Enum, a type alias a TypeAlias, a namespace or <c>declare module</c> a Namespace (its members belong to it).
/// A function declaration, a function signature and a const or let that holds an arrow or function expression are Functions; so is a const whose value is a
/// call that wraps a function (<c>forwardRef(fn)</c>, <c>memo(forwardRef(fn))</c>, <c>createAsyncThunk("x", fn)</c>). Any other top-level const, let or var is a Variable.
/// In a class: a method, a constructor, a get accessor (Property), a field (a field that holds a function is a Method), a constructor parameter with an access modifier (Field).
/// Inside the body of a module-level function (a React component, a custom hook) the nested function declarations and the const/let that hold a function
/// or wrap one (<c>useCallback(fn)</c>, <c>debounce(fn)</c>) are local Functions, and <c>useMemo(fn)</c> values are local Variables, down to <see cref="MaxLocalDepth"/>
/// levels. They carry the <see cref="LocalMembers.Modifier"/> modifier, no type, and the lines of their own statement; the calls in their bodies belong to them.
/// A top-level name is public when it is exported, also through <c>export { a }</c> or <c>export default a</c> (or <c>export default memo(a)</c>);
/// in a file with no import or export (a script, CommonJS, a .d.ts) everything is public.
/// </remarks>
internal sealed class TypeScriptExtractor(string moduleName, int lineCount, CodeIndexLimits limits, CancellationToken ct)
{
    private const int MaxSignatureChars = 1000;
    private const int MaxAttributeChars = 500;
    private const int MaxImportChars = 300;
    private const int MaxSummaryChars = 500;
    private const int MaxValueChars = 80;
    private const int MaxValueRows = 4;
    private const int MaxImports = 1000;
    private const int MaxNesting = 48;
    private const int MaxChainDepth = 64;
    private const string Elided = "...";

    /// <summary>How deep local declarations are read: a component (0), its handlers (1), functions inside those (2) and so on.</summary>
    private const int MaxLocalDepth = 4;

    /// <summary>How many wrapper calls are looked through to find a function: <c>memo(forwardRef(fn))</c> is two.</summary>
    private const int MaxWrapperDepth = 4;

    private static readonly HashSet<string> FunctionValues = new(StringComparer.Ordinal) { "arrow_function", "function_expression", "function", "generator_function" };

    /// <summary>Wrapper calls whose result is a value computed by the function, not a function: these locals are Variables.</summary>
    private static readonly HashSet<string> ValueWrappers = new(StringComparer.Ordinal) { "useMemo", "useState", "useRef", "useReducer", "computed" };

    private readonly List<string> _imports = [];
    private readonly HashSet<string> _seenImports = new(StringComparer.Ordinal);
    private readonly List<CodeTypeEntry> _types = [];
    private readonly List<CodeMemberEntry> _members = [];
    private readonly List<CodeCallSiteEntry> _calls = [];
    private bool _topLevelPublic;
    private readonly HashSet<string> _namedExports = new(StringComparer.Ordinal);
    private readonly HashSet<string> _defaultExports = new(StringComparer.Ordinal);
    private bool _membersFull;
    private bool _callsFull;

    private sealed record TypeScope(int Index, string Name, string FullName, bool IsNamespace);

    private sealed record Context(TypeScope? Scope, bool Exported, bool IsDefault, string? Doc, IReadOnlyList<string> Decorators);

    /// <summary>Identifies a syntax node by its type and span; node objects are not reused between reads, so they cannot be compared by reference.</summary>
    private readonly record struct NodeKey(string Type, int StartRow, int StartColumn, int EndRow, int EndColumn);

    /// <summary>
    /// Set for the script of a Vue or Svelte single-file component (the name is the component's, from its file name). Every top-level name is then
    /// public, because the component's template uses them without an export, and a default-exported options object (<c>export default { methods: {...} }</c>
    /// or <c>export default defineComponent({...})</c>) is a namespace named after the component, with the entries of methods, computed and watch as members.
    /// </summary>
    internal string? SfcComponentName { get; init; }

    public TypeScriptExtraction Extract(Node root)
    {
        ArgumentNullException.ThrowIfNull(root);
        _topLevelPublic = SfcComponentName is not null || !root.NamedChildren.Any(n => n.Type is "export_statement" or "import_statement");

        // export { A, B as C };  names a local declaration as exported without the export keyword on it.
        // export default A;  export default memo(A);  does the same for the default export.
        foreach (var statement in root.NamedChildren.Where(n => n.Type == "export_statement" && n.GetChildForField("source") is null))
        {
            foreach (var clause in statement.NamedChildren.Where(c => c.Type == "export_clause"))
            {
                foreach (var specifier in clause.NamedChildren.Where(c => c.Type == "export_specifier"))
                {
                    var local = specifier.GetChildForField("name")?.Text;
                    if (!string.IsNullOrEmpty(local))
                    {
                        _namedExports.Add(local);
                        if (specifier.GetChildForField("alias")?.Text == "default")
                        {
                            _defaultExports.Add(local);
                        }
                    }
                }
            }

            if (statement.GetChildForField("declaration") is null && statement.Children.Any(c => c.Type == "default"))
            {
                var value = statement.GetChildForField("value")
                    ?? statement.NamedChildren.FirstOrDefault(c => c.Type is not ("comment" or "decorator" or "export_clause"));
                if (value is not null)
                {
                    MarkDefaultExport(value);
                }
            }
        }
        WalkStatements(root.NamedChildren, null, 0);
        return new TypeScriptExtraction(_imports, _types, _members, _calls, _membersFull || _callsFull);
    }

    private void WalkStatements(IReadOnlyList<Node> statements, TypeScope? scope, int depth)
    {
        string? doc = null;
        var docEndRow = -10;
        foreach (var statement in statements)
        {
            ct.ThrowIfCancellationRequested();
            if (_membersFull)
            {
                return;
            }

            if (statement.Type == "comment")
            {
                var summary = TypeScriptText.JsDocSummary(statement.Text, MaxSummaryChars);
                if (summary is not null)
                {
                    doc = summary;
                    docEndRow = statement.EndPosition.Row;
                }

                continue;
            }

            var attached = doc is not null && statement.StartPosition.Row - docEndRow <= 1 ? doc : null;
            doc = null;
            WalkStatement(statement, new Context(scope, false, false, attached, []), depth);
        }
    }

    private void WalkStatement(Node node, Context context, int depth)
    {
        switch (node.Type)
        {
            case "import_statement":
                AddImport(node);
                break;
            case "export_statement":
                WalkExport(node, context, depth);
                break;
            case "ambient_declaration":
                foreach (var child in node.NamedChildren)
                {
                    if (child.Type != "comment")
                    {
                        WalkStatement(child, context with { Exported = true }, depth);
                    }
                }

                break;
            case "class_declaration":
            case "abstract_class_declaration":
            case "class":
                AddClass(node, node, context, depth);
                break;
            case "interface_declaration":
                AddInterface(node, node, context, depth);
                break;
            case "enum_declaration":
                AddEnum(node, node, context, depth);
                break;
            case "type_alias_declaration":
                AddTypeAlias(node, node, context);
                break;
            case "function_declaration":
            case "generator_function_declaration":
            case "function_signature":
                AddFunction(node, node, context);
                break;
            case "lexical_declaration":
            case "variable_declaration":
                AddVariables(node, node, context);
                break;
            case "internal_module":
            case "module":
                AddNamespace(node, node, context, depth);
                break;
            case "expression_statement":
                if (node.NamedChildren.Count == 1 && node.NamedChildren[0].Type is "internal_module" or "module")
                {
                    AddNamespace(node.NamedChildren[0], node, context, depth);
                }
                else if (!TryAddAssignedObject(node, context, depth))
                {
                    AddCalls(node, context.Scope?.Name, null);
                }

                break;
            case "comment":
                break;
            default:
                AddCalls(node, context.Scope?.Name, null);
                break;
        }
    }

    private void WalkExport(Node node, Context context, int depth)
    {
        var decorators = DecoratorsOf(node);
        var isDefault = node.Children.Any(c => c.Type == "default");
        var declaration = node.GetChildForField("declaration");
        var source = node.GetChildForField("source");

        // export declare class X {}, export declare function f(): void, export declare const c: T: the declaration sits inside an ambient_declaration.
        var ambient = declaration?.Type == "ambient_declaration" ? declaration : node.NamedChildren.FirstOrDefault(c => c.Type == "ambient_declaration");
        if (ambient is not null)
        {
            WalkStatement(ambient, context with { Exported = true, IsDefault = isDefault, Decorators = decorators }, depth);
            return;
        }

        if (declaration is null)
        {
            if (source is null && isDefault && TryAddSfcOptions(node, context))
            {
                return;
            }

            // export { a } from "x";  export * from "x";  export default someValue;
            if (source is not null)
            {
                AddImport(node);
            }
            else
            {
                AddCalls(node, context.Scope?.Name, null);
            }

            return;
        }

        var inner = context with { Exported = true, IsDefault = isDefault, Decorators = decorators };
        if (declaration.Type == "expression_statement" || declaration.Type == "parenthesized_expression")
        {
            AddCalls(declaration, context.Scope?.Name, null);
            return;
        }

        // The span is the whole export statement, so a decorator written before 'export' belongs to the class.
        switch (declaration.Type)
        {
            case "class_declaration":
            case "abstract_class_declaration":
            case "class":
                AddClass(declaration, node, inner, depth);
                break;
            case "interface_declaration":
                AddInterface(declaration, node, inner, depth);
                break;
            case "enum_declaration":
                AddEnum(declaration, node, inner, depth);
                break;
            case "type_alias_declaration":
                AddTypeAlias(declaration, node, inner);
                break;
            case "function_declaration":
            case "generator_function_declaration":
            case "function_signature":
                AddFunction(declaration, node, inner);
                break;
            case "lexical_declaration":
            case "variable_declaration":
                AddVariables(declaration, node, inner);
                break;
            case "internal_module":
            case "module":
                AddNamespace(declaration, node, inner, depth);
                break;
            default:
                // export default <expression>: an arrow function, a call, an object.
                AddCalls(declaration, context.Scope?.Name, null);
                break;
        }
    }

    private void AddImport(Node node)
    {
        if (_imports.Count >= MaxImports)
        {
            return;
        }

        var text = TypeScriptText.Squash(node.Text, MaxImportChars);
        if (text.Length > 0 && _seenImports.Add(text))
        {
            _imports.Add(text);
        }
    }

    private void AddClass(Node node, Node span, Context context, int depth)
    {
        var name = NameOf(node) ?? (context.IsDefault ? "default" : null);
        if (name is null || depth >= MaxNesting || !CanAddType())
        {
            return;
        }

        var bases = new List<string>();
        foreach (var heritage in node.NamedChildren.Where(c => c.Type == "class_heritage"))
        {
            var clauses = heritage.NamedChildren.Where(c => c.Type is "extends_clause" or "implements_clause").ToList();
            foreach (var clause in clauses.Count > 0 ? clauses.SelectMany(c => c.NamedChildren) : heritage.NamedChildren)
            {
                if (clause.Type is not ("type_arguments" or "comment"))
                {
                    var text = TypeScriptText.Squash(clause.Text, 200);
                    if (text.Length > 0)
                    {
                        bases.Add(text);
                    }
                }
            }
        }

        var modifiers = TopLevelVisibility(context, name);
        if (node.Type == "abstract_class_declaration")
        {
            modifiers += " abstract";
        }

        if (context.IsDefault)
        {
            modifiers += " default";
        }

        var scope = BeginType(CodeTypeKind.Class, name, span, context, bases, modifiers, node);
        var body = node.GetChildForField("body");
        if (body is not null)
        {
            WalkClassBody(body, scope, depth);
        }
    }

    private void AddInterface(Node node, Node span, Context context, int depth)
    {
        var name = NameOf(node);
        if (name is null || depth >= MaxNesting || !CanAddType())
        {
            return;
        }

        var bases = new List<string>();
        foreach (var clause in node.NamedChildren.Where(c => c.Type is "extends_type_clause" or "extends_clause"))
        {
            foreach (var item in clause.NamedChildren)
            {
                if (item.Type is not ("type_arguments" or "comment"))
                {
                    bases.Add(TypeScriptText.Squash(item.Text, 200));
                }
            }
        }

        var scope = BeginType(CodeTypeKind.Interface, name, span, context, bases, TopLevelVisibility(context, name), node);
        var body = node.GetChildForField("body");
        if (body is not null)
        {
            WalkClassBody(body, scope, depth);
        }
    }

    private void AddEnum(Node node, Node span, Context context, int depth)
    {
        var name = NameOf(node);
        if (name is null || depth >= MaxNesting || !CanAddType())
        {
            return;
        }

        var scope = BeginType(CodeTypeKind.Enum, name, span, context, [], TopLevelVisibility(context, name), node);
        var body = node.GetChildForField("body");
        if (body is null)
        {
            return;
        }

        foreach (var member in body.NamedChildren)
        {
            string? memberName;
            string signature;
            if (member.Type == "enum_assignment")
            {
                memberName = MemberName(member.GetChildForField("name"));
                var value = member.GetChildForField("value");
                signature = memberName is null ? string.Empty : value is null ? memberName : $"{memberName} = {ValueText(value)}";
            }
            else if (member.Type is "property_identifier" or "string" or "computed_property_name")
            {
                memberName = MemberName(member);
                signature = memberName ?? string.Empty;
            }
            else
            {
                continue;
            }

            if (memberName is null)
            {
                continue;
            }

            var (start, end) = Lines(member);
            AddMemberEntry(new CodeMemberEntry(scope.Index, CodeMemberKind.EnumMember, memberName, signature, null, "public", null, null, start, end));
        }
    }

    private void AddTypeAlias(Node node, Node span, Context context)
    {
        var name = NameOf(node);
        if (name is null || !CanAddType())
        {
            return;
        }

        BeginType(CodeTypeKind.TypeAlias, name, span, context, [], TopLevelVisibility(context, name), node);
    }

    private void AddNamespace(Node node, Node span, Context context, int depth)
    {
        var nameNode = node.GetChildForField("name");
        var name = nameNode is null ? null : TypeScriptText.Unquote(TypeScriptText.Squash(nameNode.Text, 200));
        if (string.IsNullOrEmpty(name) || depth >= MaxNesting || !CanAddType())
        {
            return;
        }

        var scope = BeginType(CodeTypeKind.Namespace, name, span, context, [], TopLevelVisibility(context, name), node);
        var body = node.GetChildForField("body");
        if (body is not null)
        {
            WalkStatements(body.NamedChildren, scope, depth + 1);
        }
    }

    /// <summary>
    /// An object of functions given a name by an assignment, the way scripts without modules build their API:
    /// <c>window.api = { load: function () {}, save() {} }</c> and <c>window.api = (function () { function load() {} ... return { load }; })();</c>.
    /// It is recorded as a namespace named after the target (window., globalThis. and self. left out), with its functions as members; the
    /// declarations of an immediately run function become its members, like the body of a TypeScript namespace. Returns false, and records
    /// nothing, for any other assignment.
    /// </summary>
    private bool TryAddAssignedObject(Node statement, Context context, int depth)
    {
        if (statement.NamedChildren.Count != 1 || statement.NamedChildren[0] is not { Type: "assignment_expression" } assignment)
        {
            return false;
        }

        var left = assignment.GetChildForField("left");
        var right = assignment.GetChildForField("right");
        var name = left is null ? null : AssignedName(left);
        if (name is null || right is null)
        {
            return false;
        }

        var value = right;
        while (value.Type == "parenthesized_expression" && value.NamedChildren.Count == 1)
        {
            value = value.NamedChildren[0];
        }

        var body = value.Type == "object" ? null : ImmediatelyRunBody(value);
        if ((value.Type != "object" || !HasFunctionEntry(value)) && body is null)
        {
            return false;
        }

        if (depth >= MaxNesting || !CanAddType())
        {
            AddCalls(statement, context.Scope?.Name, null);
            return true;
        }

        var scope = BeginType(CodeTypeKind.Namespace, name, statement, context, [], "public", statement);
        if (body is not null)
        {
            WalkStatements(body.NamedChildren, scope, depth + 1);
        }
        else
        {
            WalkObjectEntries(value, scope);
        }

        return true;
    }

    /// <summary>The name an assignment gives: a plain dotted path (a, a.b, window.a.b) without the global object in front; null for anything else.</summary>
    private static string? AssignedName(Node left)
    {
        if (left.Type is not ("identifier" or "member_expression"))
        {
            return null;
        }

        // Only identifiers joined by dots: a computed key (a[b]), a call (a().b) or an optional chain is not a name.
        for (var current = left; current.Type == "member_expression"; current = current.GetChildForField("object")!)
        {
            var property = current.GetChildForField("property");
            var target = current.GetChildForField("object");
            if (property is null || property.Type != "property_identifier" || target is null || target.Type is not ("identifier" or "member_expression") || current.Text.Contains("?.", StringComparison.Ordinal))
            {
                return null;
            }
        }

        var text = TypeScriptText.Squash(left.Text, 200);
        foreach (var global in new[] { "window.", "globalThis.", "self." })
        {
            if (text.StartsWith(global, StringComparison.Ordinal) && text.Length > global.Length)
            {
                return text[global.Length..];
            }
        }

        return text;
    }

    /// <summary>The body of a function that is called at once with no arguments, (function () { ... })() or (() => { ... })(); null otherwise.</summary>
    private static Node? ImmediatelyRunBody(Node value)
    {
        if (value.Type != "call_expression" || value.GetChildForField("arguments") is not { } arguments || arguments.NamedChildren.Any(a => a.Type != "comment"))
        {
            return null;
        }

        var callee = value.GetChildForField("function");
        while (callee is { Type: "parenthesized_expression" } && callee.NamedChildren.Count == 1)
        {
            callee = callee.NamedChildren[0];
        }

        if (callee is null || callee.Type is not ("function_expression" or "function" or "arrow_function"))
        {
            return null;
        }

        var body = callee.GetChildForField("body");
        return body is { Type: "statement_block" } ? body : null;
    }

    private static bool HasFunctionEntry(Node objectNode) =>
        objectNode.NamedChildren.Any(entry =>
            entry.Type == "method_definition"
            || (entry.Type == "pair" && entry.GetChildForField("value") is { } value && UnwrapFunction(value, out _, out _) is not null));

    /// <summary>
    /// The options API of a Vue component: <c>export default { ... }</c>, or a call that wraps the object (<c>defineComponent({ ... })</c>,
    /// <c>Vue.extend({ ... })</c>). Only for a single-file component's script (<see cref="SfcComponentName"/>); false leaves the statement to the caller.
    /// </summary>
    private bool TryAddSfcOptions(Node statement, Context context)
    {
        if (SfcComponentName is null || context.Scope is not null)
        {
            return false;
        }

        var value = statement.GetChildForField("value")
            ?? statement.NamedChildren.FirstOrDefault(c => c.Type is not ("comment" or "decorator" or "export_clause"));
        while (value is not null && value.Type == "parenthesized_expression" && value.NamedChildren.Count == 1)
        {
            value = value.NamedChildren[0];
        }

        if (value is not null && value.Type == "call_expression")
        {
            value = value.GetChildForField("arguments")?.NamedChildren.FirstOrDefault(argument => argument.Type != "comment");
        }

        if (value is null || value.Type != "object" || !CanAddType())
        {
            return false;
        }

        var scope = BeginType(CodeTypeKind.Namespace, SfcComponentName, statement, context, [], "public default", statement);
        WalkObjectEntries(value, scope);
        return true;
    }

    /// <summary>The entries of an object recorded as a namespace: functions and methods become methods, other named values properties.</summary>
    private void WalkObjectEntries(Node objectNode, TypeScope scope)
    {
        string? doc = null;
        var docEndRow = -10;
        var seenAccessors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in objectNode.NamedChildren)
        {
            ct.ThrowIfCancellationRequested();
            if (_membersFull)
            {
                return;
            }

            if (entry.Type == "comment")
            {
                var summary = TypeScriptText.JsDocSummary(entry.Text, MaxSummaryChars);
                if (summary is not null)
                {
                    doc = summary;
                    docEndRow = entry.EndPosition.Row;
                }

                continue;
            }

            var attached = doc is not null && entry.StartPosition.Row - docEndRow <= 1 ? doc : null;
            doc = null;
            if (entry.Type == "method_definition")
            {
                AddMethod(entry, scope, [], attached, seenAccessors);
                continue;
            }

            var key = entry.Type == "pair" ? entry.GetChildForField("key") : null;
            var name = key is null || key.Type == "computed_property_name" ? null : MemberName(key);
            var value = entry.GetChildForField("value");
            if (name is null || value is null)
            {
                // A shorthand ({ load }), a spread (...base) or a computed key: no member, but its calls still count.
                AddCalls(entry, scope.Name, null);
                continue;
            }

            // A Vue options object keeps its handlers one level down: methods: { save() {} }, computed: { total() {} }, watch: { query(value) {} }.
            if (SfcComponentName is not null && name is ("methods" or "computed" or "watch") && value.Type == "object")
            {
                WalkObjectEntries(value, scope);
                continue;
            }

            var (start, end) = Lines(entry);
            var function = UnwrapFunction(value, out var wrappers, out _);
            if (function is not null)
            {
                var keywords = Keywords(function);
                var returnType = ReturnTypeText(function);
                var signature = $"{name}: {wrappers}{FunctionText(function, keywords, returnType)}";
                if (AddMemberEntry(new CodeMemberEntry(
                    scope.Index, CodeMemberKind.Method, name, TypeScriptText.Squash(signature, MaxSignatureChars), returnType,
                    keywords.Contains("async") ? "public async" : "public", null, attached, start, end)))
                {
                    AddCalls(value, scope.Name, name);
                }

                continue;
            }

            if (AddMemberEntry(new CodeMemberEntry(
                scope.Index, CodeMemberKind.Property, name, TypeScriptText.Squash($"{name}: {ValueText(value)}", MaxSignatureChars), null,
                "public", null, attached, start, end)))
            {
                AddCalls(value, scope.Name, name);
            }
        }
    }

    /// <summary>Adds the type entry and returns the scope its members are added to.</summary>
    private TypeScope BeginType(CodeTypeKind kind, string name, Node span, Context context, IReadOnlyList<string> bases, string modifiers, Node declaration)
    {
        var index = _types.Count;
        var fullName = context.Scope is not null ? $"{context.Scope.FullName}.{name}" : Qualified(name);
        var (start, end) = Lines(span);
        var decorators = context.Decorators.Concat(DecoratorsOf(declaration)).ToList();
        _types.Add(new CodeTypeEntry(
            kind,
            name,
            fullName,
            ModuleOrNull(),
            bases.Count == 0 ? null : TypeScriptText.Squash(string.Join(", ", bases), MaxSignatureChars),
            modifiers,
            JoinLines(decorators),
            context.Doc,
            start,
            end));
        return new TypeScope(index, name, fullName, kind == CodeTypeKind.Namespace);
    }

    private void WalkClassBody(Node body, TypeScope scope, int depth)
    {
        var decorators = new List<string>();
        string? doc = null;
        var docEndRow = -10;
        var seenAccessors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in body.NamedChildren)
        {
            ct.ThrowIfCancellationRequested();
            if (_membersFull)
            {
                return;
            }

            switch (member.Type)
            {
                case "decorator":
                    decorators.Add(DecoratorText(member));
                    continue;
                case "comment":
                    var summary = TypeScriptText.JsDocSummary(member.Text, MaxSummaryChars);
                    if (summary is not null)
                    {
                        doc = summary;
                        docEndRow = member.EndPosition.Row;
                    }

                    continue;
            }

            var attached = doc is not null && member.StartPosition.Row - docEndRow <= 1 ? doc : null;
            AddClassMember(member, scope, decorators, attached, seenAccessors, depth);
            decorators = [];
            doc = null;
        }
    }

    private void AddClassMember(Node member, TypeScope scope, List<string> decorators, string? doc, HashSet<string> seenAccessors, int depth)
    {
        switch (member.Type)
        {
            case "method_definition":
            case "method_signature":
            case "abstract_method_signature":
                AddMethod(member, scope, decorators, doc, seenAccessors);
                break;
            case "public_field_definition":
            case "field_definition":
            case "property_signature":
                AddField(member, scope, decorators, doc);
                break;
            case "index_signature":
                AddMemberEntry(new CodeMemberEntry(
                    scope.Index,
                    CodeMemberKind.Indexer,
                    "[]",
                    TypeScriptText.Squash(member.Text.TrimEnd(';', ','), MaxSignatureChars),
                    null,
                    "public",
                    null,
                    doc,
                    Lines(member).Start,
                    Lines(member).End));
                break;
            case "class_static_block":
                AddCalls(member, scope.Name, "static");
                break;
            default:
                // call and construct signatures of an interface, and anything this reader does not know, are left out.
                break;
        }
    }

    private void AddMethod(Node member, TypeScope scope, List<string> decorators, string? doc, HashSet<string> seenAccessors)
    {
        var name = MemberName(member.GetChildForField("name"));
        if (name is null)
        {
            return;
        }

        var keywords = Keywords(member);
        var isAccessor = keywords.Contains("get") || keywords.Contains("set");
        var isConstructor = name == "constructor" && member.Type == "method_definition";
        var kind = isConstructor ? CodeMemberKind.Constructor : isAccessor ? CodeMemberKind.Property : CodeMemberKind.Method;
        var parameters = member.GetChildForField("parameters");
        var returnType = ReturnTypeText(member);
        var accessor = keywords.Contains("get") ? "get " : keywords.Contains("set") ? "set " : string.Empty;
        var signature = $"{accessor}{name}{TypeParametersText(member)}{ParametersText(parameters)}{(returnType is null ? string.Empty : ": " + returnType)}";
        var (start, end) = Lines(member);
        var memberName = isConstructor ? scope.Name : name;

        // A setter has the name of its getter; the getter already stands for the property.
        var add = !(isAccessor && !seenAccessors.Add(name));
        if (add)
        {
            var added = AddMemberEntry(new CodeMemberEntry(
                scope.Index,
                kind,
                memberName,
                TypeScriptText.Squash(signature, MaxSignatureChars),
                returnType,
                MemberModifiers(member, name, keywords, scope),
                JoinLines(decorators),
                doc,
                start,
                end));
            if (!added)
            {
                return;
            }
        }

        if (isConstructor)
        {
            AddParameterProperties(parameters, scope);
        }

        var body = member.GetChildForField("body");
        if (body is not null)
        {
            AddCalls(body, scope.Name, memberName);
        }
    }

    private void AddField(Node member, TypeScope scope, List<string> decorators, string? doc)
    {
        var name = MemberName(member.GetChildForField("name") ?? member.GetChildForField("property"));
        if (name is null)
        {
            return;
        }

        var keywords = Keywords(member);
        var typeNode = member.GetChildForField("type");
        var typeText = typeNode is null ? null : TrimTypeAnnotation(typeNode.Text);
        var value = member.GetChildForField("value");
        var optional = member.Children.Any(c => c.Type == "?") ? "?" : string.Empty;
        var (start, end) = Lines(member);
        var modifiers = MemberModifiers(member, name, keywords, scope);

        if (value is not null && FunctionValues.Contains(value.Type))
        {
            // An arrow function held in a field is a method in every way that matters to a reader.
            var arrowReturn = ReturnTypeText(value);
            var signature = $"{name}{TypeParametersText(value)}{ParametersText(value.GetChildForField("parameters") ?? value.GetChildForField("parameter"))}{(arrowReturn is null ? string.Empty : ": " + arrowReturn)}";
            if (AddMemberEntry(new CodeMemberEntry(
                scope.Index, CodeMemberKind.Method, name, TypeScriptText.Squash(signature, MaxSignatureChars), arrowReturn, modifiers, JoinLines(decorators), doc, start, end)))
            {
                AddCalls(value, scope.Name, name);
            }

            return;
        }

        var kind = member.Type == "property_signature" ? CodeMemberKind.Property : CodeMemberKind.Field;
        var text = name + optional + (typeText is null ? string.Empty : ": " + typeText);
        if (value is not null)
        {
            text += " = " + ValueText(value);
        }

        if (AddMemberEntry(new CodeMemberEntry(
            scope.Index, kind, name, TypeScriptText.Squash(text, MaxSignatureChars), typeText, modifiers, JoinLines(decorators), doc, start, end)) && value is not null)
        {
            AddCalls(value, scope.Name, name);
        }
    }

    /// <summary><c>constructor(private readonly repo: Repo)</c> declares a field named repo.</summary>
    private void AddParameterProperties(Node? parameters, TypeScope scope)
    {
        if (parameters is null)
        {
            return;
        }

        foreach (var parameter in parameters.NamedChildren.Where(p => p.Type is "required_parameter" or "optional_parameter"))
        {
            var access = parameter.NamedChildren.FirstOrDefault(c => c.Type == "accessibility_modifier")?.Text;
            var isReadonly = parameter.Children.Any(c => c.Type == "readonly");
            if (access is null && !isReadonly)
            {
                continue;
            }

            var pattern = parameter.GetChildForField("pattern");
            var name = pattern is null ? null : TypeScriptText.Squash(pattern.Text, 100);
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var typeNode = parameter.GetChildForField("type");
            var typeText = typeNode is null ? null : TrimTypeAnnotation(typeNode.Text);
            var (start, end) = Lines(parameter);
            AddMemberEntry(new CodeMemberEntry(
                scope.Index,
                CodeMemberKind.Field,
                name,
                typeText is null ? name : $"{name}: {typeText}",
                typeText,
                (access ?? "public") + (isReadonly ? " readonly" : string.Empty),
                null,
                null,
                start,
                end));
        }
    }

    /// <returns>True when the function was recorded as a member.</returns>
    private bool AddFunction(Node node, Node span, Context context, int localDepth = 0)
    {
        var name = NameOf(node) ?? (context.IsDefault ? "default" : null);
        if (name is null)
        {
            return false;
        }

        var keywords = Keywords(node);
        var returnType = ReturnTypeText(node);
        var star = keywords.Contains("*") || node.Type == "generator_function_declaration" ? "*" : string.Empty;
        var signature = $"{(keywords.Contains("async") ? "async " : string.Empty)}function{star} {name}{TypeParametersText(node)}{ParametersText(node.GetChildForField("parameters"))}{(returnType is null ? string.Empty : ": " + returnType)}";
        var modifiers = localDepth > 0 ? LocalModifiers(keywords) : TopLevelModifiers(context, name);
        return AddFunctionMember(name, CodeMemberKind.Function, signature, returnType, modifiers, context, span, node, node, localDepth);
    }

    /// <summary>
    /// Records the declarators of a const, let or var statement. At module level every named declarator is a member (Function when it holds or wraps a
    /// function, Variable otherwise). Inside a function body (<paramref name="localDepth"/> above 0) only declarators that hold or wrap a function are
    /// recorded; state, refs and plain values stay part of the owner.
    /// </summary>
    /// <returns>The function nodes now owned by a recorded local member, so the owner's call scan can leave them out.</returns>
    private List<Node> AddVariables(Node node, Node span, Context context, int localDepth = 0)
    {
        var claimed = new List<Node>();
        var local = localDepth > 0;
        var keyword = node.Children.FirstOrDefault(c => c.Type is "const" or "let" or "var")?.Type ?? "const";
        foreach (var declarator in node.NamedChildren.Where(c => c.Type == "variable_declarator"))
        {
            var nameNode = declarator.GetChildForField("name");
            if (nameNode is null || nameNode.Type != "identifier")
            {
                // const { a, b } = require("x"), const [value, setValue] = useState(): no symbol, but the right side may call things.
                // Inside a function body the owner's own call scan already covers it.
                if (!local)
                {
                    AddCalls(declarator, context.Scope?.Name, null);
                }

                continue;
            }

            var name = nameNode.Text;
            var value = declarator.GetChildForField("value");
            var typeNode = declarator.GetChildForField("type");
            var typeText = typeNode is null ? null : TrimTypeAnnotation(typeNode.Text);
            Node? functionNode = null;
            var wrapperText = string.Empty;
            string? wrapperName = null;
            if (value is not null)
            {
                functionNode = UnwrapFunction(value, out wrapperText, out wrapperName);
            }

            if (value is not null && functionNode is not null)
            {
                var keywords = Keywords(functionNode);
                var returnType = ReturnTypeText(functionNode);
                var isValue = wrapperName is not null && ValueWrappers.Contains(wrapperName);
                var signature = $"{keyword} {name}{(typeText is null ? string.Empty : ": " + typeText)} = {wrapperText}{FunctionText(functionNode, keywords, returnType)}";
                var modifiers = local ? LocalModifiers(keywords) : TopLevelModifiers(context, name);

                // A local's calls start at its function, so the wrapper call itself (useCallback, useMemo) stays with the owner that makes it.
                var scanNode = local ? functionNode : value;
                if (AddFunctionMember(
                    name,
                    isValue ? CodeMemberKind.Variable : CodeMemberKind.Function,
                    signature,
                    isValue ? typeText : returnType,
                    modifiers,
                    context,
                    span,
                    scanNode,
                    functionNode,
                    localDepth))
                {
                    claimed.Add(functionNode);
                }

                continue;
            }

            if (local)
            {
                continue;
            }

            var (start, end) = Lines(span);
            var text = $"{keyword} {name}{(typeText is null ? string.Empty : ": " + typeText)}{(value is null ? string.Empty : " = " + ValueText(value))}";
            if (AddMemberEntry(new CodeMemberEntry(
                context.Scope?.Index, CodeMemberKind.Variable, name, TypeScriptText.Squash(text, MaxSignatureChars), typeText, TopLevelModifiers(context, name), JoinLines(context.Decorators), context.Doc, start, end))
                && value is not null)
            {
                AddCalls(value, context.Scope?.Name, name);
            }
        }

        return claimed;
    }

    /// <summary>
    /// Records a function-like member, then the local declarations of its body (one level deeper), then the calls it makes. A call made inside a
    /// local that was recorded belongs to that local, so this member's scan leaves the local's function out.
    /// </summary>
    /// <param name="scanNode">The node whose calls belong to this member: the declaration, or the whole value with its wrapper calls.</param>
    /// <param name="function">The function node whose body may hold local declarations.</param>
    private bool AddFunctionMember(
        string name,
        CodeMemberKind kind,
        string signature,
        string? returnType,
        string modifiers,
        Context context,
        Node span,
        Node scanNode,
        Node function,
        int localDepth)
    {
        var (start, end) = Lines(span);
        if (!AddMemberEntry(new CodeMemberEntry(
            context.Scope?.Index,
            kind,
            name,
            TypeScriptText.Squash(signature, MaxSignatureChars),
            returnType,
            modifiers,
            JoinLines(context.Decorators),
            context.Doc,
            start,
            end)))
        {
            return false;
        }

        HashSet<NodeKey>? claimed = null;
        var body = function.GetChildForField("body");

        // Locals are read for module-level functions only: inside a class or namespace the owner is already a type member.
        if (context.Scope is null && localDepth < MaxLocalDepth && body is not null && body.Type == "statement_block")
        {
            claimed = WalkLocals(body, localDepth + 1);
        }

        AddCalls(scanNode, context.Scope?.Name, name, claimed);
        return true;
    }

    /// <summary>
    /// The declarations directly in a function body that deserve a name: nested function declarations, and const/let/var that hold a function or wrap one
    /// (<c>useCallback(fn, deps)</c>, <c>useMemo(fn, deps)</c>, <c>debounce(fn)</c>). JSDoc right above one is its summary.
    /// </summary>
    /// <returns>The nodes now owned by a local member.</returns>
    private HashSet<NodeKey> WalkLocals(Node body, int localDepth)
    {
        var claimed = new HashSet<NodeKey>();
        string? doc = null;
        var docEndRow = -10;
        foreach (var statement in body.NamedChildren)
        {
            ct.ThrowIfCancellationRequested();
            if (_membersFull)
            {
                break;
            }

            if (statement.Type == "comment")
            {
                var summary = TypeScriptText.JsDocSummary(statement.Text, MaxSummaryChars);
                if (summary is not null)
                {
                    doc = summary;
                    docEndRow = statement.EndPosition.Row;
                }

                continue;
            }

            var attached = doc is not null && statement.StartPosition.Row - docEndRow <= 1 ? doc : null;
            doc = null;
            var context = new Context(null, false, false, attached, []);
            switch (statement.Type)
            {
                case "function_declaration":
                case "generator_function_declaration":
                    if (AddFunction(statement, statement, context, localDepth))
                    {
                        claimed.Add(KeyOf(statement));
                    }

                    break;
                case "lexical_declaration":
                case "variable_declaration":
                    foreach (var owned in AddVariables(statement, statement, context, localDepth))
                    {
                        claimed.Add(KeyOf(owned));
                    }

                    break;
            }
        }

        return claimed;
    }

    /// <summary>
    /// Calls that take a callback but give back data, a timer or a subscription, never the callback itself:
    /// <c>const row = rows.find(cb)</c> declares a value, not a function, so it is not a member.
    /// </summary>
    private static readonly HashSet<string> NotWrappers = new(StringComparer.Ordinal)
    {
        "find", "findIndex", "findLast", "findLastIndex", "filter", "map", "flatMap", "reduce", "reduceRight", "some", "every",
        "forEach", "sort", "toSorted", "then", "catch", "finally", "addEventListener", "removeEventListener", "on", "once", "off",
        "subscribe", "setTimeout", "setInterval", "setImmediate", "requestAnimationFrame", "requestIdleCallback", "queueMicrotask",
        "startTransition", "fromEntries", "from",
    };
    /// <summary>
    /// The function a value stands for: the value itself when it is an arrow function or a function expression, or the function passed to a wrapper call,
    /// looked through up to <see cref="MaxWrapperDepth"/> calls: <c>forwardRef(fn)</c>, <c>memo(forwardRef(fn))</c>, <c>React.memo(fn)</c>,
    /// <c>useCallback(fn, deps)</c>, <c>observer(fn)</c>, <c>debounce(fn, ms)</c>. A function argument is preferred to a call argument.
    /// </summary>
    /// <param name="wrappers">The text written before the function, outermost first, such as <c>memo(forwardRef&lt;Ref, Props&gt;(</c>; empty for a plain function.</param>
    /// <param name="outerWrapper">The simple name of the outermost wrapper call (<c>memo</c> for <c>React.memo</c>); null for a plain function.</param>
    /// <returns>Null when the value is not a function and wraps none.</returns>
    private static Node? UnwrapFunction(Node value, out string wrappers, out string? outerWrapper)
    {
        var prefix = new StringBuilder();
        wrappers = string.Empty;
        outerWrapper = null;
        var current = value;
        var calls = 0;
        for (var step = 0; step < MaxWrapperDepth * 4; step++)
        {
            if (current.Type == "parenthesized_expression" && current.NamedChildren.Count == 1)
            {
                current = current.NamedChildren[0];
                continue;
            }

            if (FunctionValues.Contains(current.Type))
            {
                wrappers = prefix.ToString();
                return current;
            }

            if (current.Type != "call_expression" || calls >= MaxWrapperDepth)
            {
                return null;
            }

            var callee = current.GetChildForField("function");
            var arguments = current.GetChildForField("arguments");
            if (callee is null || arguments is null || callee.Type is not ("identifier" or "member_expression") || NotWrappers.Contains(SimpleName(callee) ?? string.Empty))
            {
                return null;
            }

            var candidates = arguments.NamedChildren;
            var next = candidates.FirstOrDefault(a => FunctionValues.Contains(a.Type))
                ?? candidates.FirstOrDefault(a => a.Type is "call_expression" or "parenthesized_expression");
            if (next is null)
            {
                return null;
            }

            outerWrapper ??= SimpleName(callee);
            prefix.Append(TypeScriptText.Squash(callee.Text, 200));
            var typeArguments = current.GetChildForField("type_arguments");
            if (typeArguments is not null)
            {
                prefix.Append(TypeScriptText.Squash(typeArguments.Text, 300));
            }

            prefix.Append('(');

            // createAsyncThunk("user/fetch", async () => ...): the arguments before the function are shown as "...".
            if (candidates.Any(a => a.Type != "comment" && a.StartPosition.Row * 100_000L + a.StartPosition.Column < next.StartPosition.Row * 100_000L + next.StartPosition.Column))
            {
                prefix.Append(Elided).Append(", ");
            }
            current = next;
            calls++;
        }

        return null;
    }

    /// <summary>The function part of a signature: <c>async (a: A): R =&gt;</c> for an arrow function, <c>function(a: A): R</c> otherwise.</summary>
    private static string FunctionText(Node function, HashSet<string> keywords, string? returnType)
    {
        var asyncText = keywords.Contains("async") ? "async " : string.Empty;
        var parameters = function.GetChildForField("parameters") ?? function.GetChildForField("parameter");
        var returns = returnType is null ? string.Empty : ": " + returnType;
        return function.Type == "arrow_function"
            ? $"{asyncText}{TypeParametersText(function)}{ParametersText(parameters)}{returns} =>"
            : $"{asyncText}function{(keywords.Contains("*") ? "*" : string.Empty)}{TypeParametersText(function)}{ParametersText(parameters)}{returns}";
    }

    /// <summary>The last name of a callee: <c>memo</c> for <c>memo</c> and for <c>React.memo</c>.</summary>
    private static string? SimpleName(Node callee) =>
        callee.Type == "member_expression" ? callee.GetChildForField("property")?.Text : callee.Text;

    /// <summary>
    /// <c>export default Foo;</c>, <c>export default memo(Foo);</c> and <c>export default connect(map)(Foo);</c>: the names passed to the default export
    /// are exported. Only the arguments of calls are followed, never the callee, so <c>map</c> in <c>connect(map)</c> stays internal.
    /// </summary>
    private void MarkDefaultExport(Node value)
    {
        var pending = new Stack<(Node Node, int Depth)>();
        pending.Push((value, 0));
        while (pending.Count > 0)
        {
            var (node, depth) = pending.Pop();
            switch (node.Type)
            {
                case "identifier":
                    _namedExports.Add(node.Text);
                    _defaultExports.Add(node.Text);
                    break;
                case "parenthesized_expression":
                    foreach (var child in node.NamedChildren)
                    {
                        pending.Push((child, depth));
                    }

                    break;
                case "call_expression" when depth < MaxWrapperDepth:
                    var arguments = node.GetChildForField("arguments");
                    if (arguments is not null)
                    {
                        foreach (var argument in arguments.NamedChildren)
                        {
                            pending.Push((argument, depth + 1));
                        }
                    }

                    break;
            }
        }
    }

    private bool AddMemberEntry(CodeMemberEntry entry)
    {
        if (_members.Count >= limits.MaxMembersPerFile)
        {
            _membersFull = true;
            return false;
        }

        _members.Add(entry);
        return true;
    }

    private bool CanAddType()
    {
        if (_types.Count < limits.MaxMembersPerFile)
        {
            return true;
        }

        _membersFull = true;
        return false;
    }

    /// <summary>Every call and construction under <paramref name="scopeNode"/>, found with an explicit stack so the depth of an expression does not matter.</summary>
    private void AddCalls(Node scopeNode, string? callerType, string? callerMember, HashSet<NodeKey>? skip = null)
    {
        if (_callsFull)
        {
            return;
        }

        var skipping = skip is { Count: > 0 };
        var scopeKey = KeyOf(scopeNode);
        var pending = new Stack<Node>();
        pending.Push(scopeNode);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var node = pending.Pop();
            if (skipping)
            {
                // A local member owns the calls inside it; they were recorded under its name.
                var key = KeyOf(node);
                if (key != scopeKey && skip!.Contains(key))
                {
                    continue;
                }
            }

            if (node.Type is "call_expression" or "new_expression")
            {
                var site = ReadCall(node, callerType, callerMember);
                if (site is not null)
                {
                    if (_calls.Count >= limits.MaxCallSitesPerFile)
                    {
                        _callsFull = true;
                        return;
                    }

                    _calls.Add(site);
                }
            }

            var children = node.NamedChildren;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                pending.Push(children[i]);
            }
        }
    }

    private static NodeKey KeyOf(Node node) =>
        new(node.Type, node.StartPosition.Row, node.StartPosition.Column, node.EndPosition.Row, node.EndPosition.Column);

    private static CodeCallSiteEntry? ReadCall(Node call, string? callerType, string? callerMember)
    {
        var function = call.GetChildForField(call.Type == "new_expression" ? "constructor" : "function");
        if (function is null)
        {
            return null;
        }

        string callee;
        string? receiver = null;
        string? receiverType = null;
        var guessed = false;
        switch (function.Type)
        {
            case "identifier":
                callee = function.Text;
                break;
            case "member_expression":
                var property = function.GetChildForField("property");
                var target = function.GetChildForField("object");
                if (property is null || target is null)
                {
                    return null;
                }

                callee = property.Text;
                receiver = ReceiverOf(target);
                (receiverType, guessed) = ReceiverTypeOf(target, callerType);
                break;
            default:
                return null;
        }

        return string.IsNullOrEmpty(callee) || callee.Length > 200
            ? null
            : new CodeCallSiteEntry(callerType, callerMember, callee, receiver, call.StartPosition.Row + 1, receiverType, guessed);
    }

    /// <summary>The leftmost name of a receiver chain (<c>this</c> for <c>this.items.push()</c>); null when the chain does not start with a plain name.</summary>
    private static string? ReceiverOf(Node expression)
    {
        var current = expression;
        for (var depth = 0; depth < MaxChainDepth; depth++)
        {
            if (current.Type is "identifier" or "this")
            {
                return current.Text;
            }

            if (current.Type != "member_expression")
            {
                return null;
            }

            var inner = current.GetChildForField("object");
            if (inner is null)
            {
                return null;
            }

            current = inner;
        }

        return null;
    }

    /// <summary><c>this</c> is the enclosing class; a capitalised plain name is probably a class (a guess); everything else, including <c>this.service</c>, is unknown.</summary>
    private static (string? Type, bool Guessed) ReceiverTypeOf(Node target, string? callerType)
    {
        if (target.Type == "this")
        {
            return callerType is null ? (null, false) : (callerType, false);
        }

        if (target.Type != "identifier")
        {
            return (null, false);
        }

        var name = target.Text;
        return name.Length > 0 && char.IsUpper(name[0]) ? (name, true) : (null, false);
    }

    private string MemberModifiers(Node member, string name, HashSet<string> keywords, TypeScope scope)
    {
        var access = member.NamedChildren.FirstOrDefault(c => c.Type == "accessibility_modifier")?.Text;
        var visibility = name.StartsWith('#') ? "private" : access ?? "public";
        var parts = new List<string> { visibility };
        foreach (var keyword in new[] { "static", "abstract", "readonly", "async", "override" })
        {
            if (keywords.Contains(keyword))
            {
                parts.Add(keyword);
            }
        }

        return string.Join(' ', parts);
    }

    /// <summary>The anonymous keyword children of a node (static, async, get, set, abstract, readonly, *, const ...).</summary>
    private static HashSet<string> Keywords(Node node)
    {
        var keywords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in node.Children)
        {
            if (!child.IsNamed && child.Type.Length > 0 && !char.IsPunctuation(child.Type[0]) || child.Type == "*")
            {
                keywords.Add(child.Type);
            }
        }

        return keywords;
    }

    /// <summary>The visibility of a top-level name: exported (or any name in a script or declaration file) is public, the rest is internal to the module.</summary>
    private string TopLevelVisibility(Context context, string name) =>
        context.Scope is not null ? "public" : context.Exported || _topLevelPublic || _namedExports.Contains(name) ? "public" : "internal";

    /// <summary>The visibility of a top-level name, plus <c>default</c> when it is the default export.</summary>
    private string TopLevelModifiers(Context context, string name) =>
        TopLevelVisibility(context, name) + (context.IsDefault || (context.Scope is null && _defaultExports.Contains(name)) ? " default" : string.Empty);

    /// <summary>The modifiers of a member declared inside a function body.</summary>
    private static string LocalModifiers(HashSet<string> keywords) =>
        LocalMembers.Modifier + (keywords.Contains("async") ? " async" : string.Empty);

    private static string? MemberName(Node? node)
    {
        if (node is null)
        {
            return null;
        }

        var text = TypeScriptText.Squash(node.Text, 200);
        if (text.Length == 0)
        {
            return null;
        }

        return node.Type == "string" ? TypeScriptText.Unquote(text) : text;
    }

    private static string? NameOf(Node node)
    {
        var name = node.GetChildForField("name");
        var text = name?.Text;
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string ParametersText(Node? parameters) =>
        parameters is null ? "()" : parameters.Type == "formal_parameters" ? TypeScriptText.Squash(parameters.Text, MaxSignatureChars) : "(" + TypeScriptText.Squash(parameters.Text, MaxSignatureChars) + ")";

    private static string TypeParametersText(Node node)
    {
        var typeParameters = node.GetChildForField("type_parameters");
        return typeParameters is null ? string.Empty : TypeScriptText.Squash(typeParameters.Text, MaxSignatureChars);
    }

    /// <summary>The declared return type without the leading colon; null when there is none.</summary>
    private static string? ReturnTypeText(Node node)
    {
        var annotation = node.GetChildForField("return_type");
        if (annotation is null)
        {
            return null;
        }

        var text = TrimTypeAnnotation(annotation.Text);
        return text.Length == 0 ? null : text;
    }

    private static string TrimTypeAnnotation(string text) =>
        TypeScriptText.Squash(text.TrimStart().TrimStart(':').Trim(), MaxSignatureChars);

    private static string ValueText(Node value) =>
        value.EndPosition.Row - value.StartPosition.Row > MaxValueRows ? Elided : TypeScriptText.Squash(value.Text, MaxValueChars);

    private static List<string> DecoratorsOf(Node node)
    {
        var decorators = new List<string>();
        foreach (var child in node.NamedChildren.Where(c => c.Type == "decorator"))
        {
            var text = DecoratorText(child);
            if (text.Length > 0)
            {
                decorators.Add(text);
            }
        }

        return decorators;
    }

    private static string DecoratorText(Node decorator) =>
        TypeScriptText.Squash(decorator.Text.TrimStart('@'), MaxAttributeChars);

    private static string? JoinLines(IReadOnlyList<string> lines) => lines.Count == 0 ? null : string.Join('\n', lines);

    private string Qualified(string name) => moduleName.Length == 0 ? name : $"{moduleName}.{name}";

    private string? ModuleOrNull() => moduleName.Length == 0 ? null : moduleName;

    /// <summary>1-based first and last line of a node. A node that ends at the start of a line ends on the line before.</summary>
    private (int Start, int End) Lines(Node node, int? startRowOverride = null)
    {
        var start = (startRowOverride ?? node.StartPosition.Row) + 1;
        var endRow = node.EndPosition.Row;
        if (node.EndPosition.Column == 0 && endRow > node.StartPosition.Row)
        {
            endRow--;
        }

        var end = Math.Max(start, endRow + 1);
        return (start, Math.Min(end, Math.Max(start, lineCount)));
    }
}
