using Waymark.Core.Code;
using TreeSitter;

namespace Waymark.Languages.Java;

/// <summary>A type being walked: its names, its superclass, the declared types of its fields and what the generated-member rules need from it.</summary>
internal sealed class TypeScope(int index, string name, string fullName, string? superName, TypeScope? outer, CodeTypeKind kind, bool isAnnotation)
{
    public int Index { get; } = index;

    public string Name { get; } = name;

    public string FullName { get; } = fullName;

    /// <summary>The simple name of the <c>extends</c> type of a class; null for interfaces, enums, records and classes that extend nothing.</summary>
    public string? SuperName { get; } = superName;

    public TypeScope? Outer { get; } = outer;

    public CodeTypeKind Kind { get; } = kind;

    public bool IsAnnotation { get; } = isAnnotation;

    /// <summary>Members of an interface or annotation type are public unless they say <c>private</c>.</summary>
    public bool MembersImplicitlyPublic => Kind == CodeTypeKind.Interface;

    /// <summary>Field name to the simple name of its declared type; null when the type is unknown (an array, a primitive, <c>var</c>).</summary>
    public Dictionary<string, string?> Fields { get; } = new(StringComparer.Ordinal);

    /// <summary>Field name to its declared type as written (<c>Map&lt;String, Account&gt;</c>), for what its container methods return.</summary>
    public Dictionary<string, string> FieldTypeTexts { get; } = new(StringComparer.Ordinal);

    public ExplicitMembers Explicit { get; } = new();

    public List<LombokField> LombokFields { get; } = [];

    public List<(string Type, string Name)> RecordComponents { get; } = [];

    /// <summary>The record header as written, <c>(int x, int y)</c>; null for a type that is not a record.</summary>
    public string? RecordParameters { get; set; }

    public IReadOnlyList<string> Annotations { get; set; } = [];

    public (int Start, int End) HeaderLines { get; set; }

    private MethodLocals? _serviceLocals;

    /// <summary>
    /// The locals of one part of a JSP page's service method, joined with those of the parts above it (index.jsp declares <c>cart</c> in one
    /// scriptlet and uses it in an expression after a declaration block). A name the later part declares again keeps its own type.
    /// </summary>
    public MethodLocals CarryServiceLocals(MethodLocals locals)
    {
        ArgumentNullException.ThrowIfNull(locals);
        if (_serviceLocals is not null)
        {
            foreach (var (name, typeName) in _serviceLocals.Types)
            {
                if (locals.Types.TryAdd(name, typeName) && _serviceLocals.TypeTexts.TryGetValue(name, out var text))
                {
                    locals.TypeTexts[name] = text;
                }
            }
        }

        _serviceLocals = locals;
        return locals;
    }
}

/// <summary>The declared types of the parameters and locals of one member. A name declared twice with different types is unknown (null).</summary>
internal sealed class MethodLocals
{
    public Dictionary<string, string?> Types { get; } = new(StringComparer.Ordinal);

    /// <summary>Name to the declared type as written, when it has type arguments; a name declared twice is left out.</summary>
    public Dictionary<string, string?> TypeTexts { get; } = new(StringComparer.Ordinal);

    public static MethodLocals Empty() => new();

    public void Declare(string? name, string? type, string? typeText = null)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        if (Types.TryGetValue(name, out var existing))
        {
            TypeTexts[name] = null;
            if (!string.Equals(existing, type, StringComparison.Ordinal))
            {
                Types[name] = null;
                return;
            }
        }
        else if (typeText is not null && typeText.Contains('<', StringComparison.Ordinal))
        {
            TypeTexts[name] = typeText;
        }

        Types[name] = type;
    }
}

/// <summary><c>import static a.b.C.m;</c> lines: member name to the simple name of its class. Wildcard static imports are not followed.</summary>
internal sealed class StaticImports
{
    private readonly Dictionary<string, string> _members = new(StringComparer.Ordinal);

    public int Count => _members.Count;

    public void Add(string qualifiedMember)
    {
        var parts = qualifiedMember.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts[^1] == "*")
        {
            return;
        }

        _members.TryAdd(parts[^1], parts[^2]);
    }

    public bool TryGet(string member, out string className) => _members.TryGetValue(member, out className!);
}

/// <summary>The declared type of a call's receiver, from what one file declares. Java declares types, so most receivers resolve without a compiler.</summary>
internal static class JavaReceivers
{
    private const int MaxChainDepth = 64;

    private static readonly HashSet<string> LocalTypeDeclarations = new(StringComparer.Ordinal)
    {
        "class_declaration", "interface_declaration", "enum_declaration", "record_declaration", "annotation_type_declaration",
    };

    /// <summary>
    /// The parameters and locals of a member: formal, varargs and <c>catch</c> parameters, local variables, enhanced-for variables, resources, pattern
    /// variables and lambda parameters (untyped ones are unknown but still hide a field). <c>var</c> takes the type of a <c>new</c> initializer, else
    /// it is unknown. Local class declarations keep their own names and are not entered.
    /// </summary>
    public static MethodLocals Collect(Node memberNode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(memberNode);
        var locals = new MethodLocals();
        var pending = new Stack<Node>();
        pending.Push(memberNode);
        var isRoot = true;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var node = pending.Pop();
            if (!isRoot && LocalTypeDeclarations.Contains(node.Type))
            {
                continue;
            }

            isRoot = false;
            switch (node.Type)
            {
                case "formal_parameter":
                    locals.Declare(
                        node.GetChildForField("name")?.Text,
                        TypeOf(node.GetChildForField("type"), node.GetChildForField("dimensions")),
                        node.GetChildForField("dimensions") is null ? node.GetChildForField("type")?.Text : null);
                    break;
                case "spread_parameter":
                    locals.Declare(FirstOfType(node, "variable_declarator")?.GetChildForField("name")?.Text, null);
                    break;
                case "catch_formal_parameter":
                    var catchType = FirstOfType(node, "catch_type");
                    var single = catchType is not null && catchType.NamedChildren.Count == 1 ? catchType.NamedChildren[0] : null;
                    locals.Declare(node.GetChildForField("name")?.Text, TypeOf(single, node.GetChildForField("dimensions")));
                    break;
                case "local_variable_declaration":
                    var localType = node.GetChildForField("type");
                    foreach (var declarator in node.GetChildrenForField("declarator"))
                    {
                        locals.Declare(
                            declarator.GetChildForField("name")?.Text,
                            IsVar(localType) ? CreatedType(declarator.GetChildForField("value")) : TypeOf(localType, declarator.GetChildForField("dimensions")),
                            IsVar(localType) || declarator.GetChildForField("dimensions") is not null ? null : localType?.Text);
                    }

                    break;
                case "enhanced_for_statement":
                    var loopType = node.GetChildForField("type");
                    locals.Declare(node.GetChildForField("name")?.Text, IsVar(loopType) ? null : TypeOf(loopType, node.GetChildForField("dimensions")));
                    break;
                case "resource":
                    var resourceType = node.GetChildForField("type");
                    if (resourceType is not null)
                    {
                        locals.Declare(
                            node.GetChildForField("name")?.Text,
                            IsVar(resourceType) ? CreatedType(node.GetChildForField("value")) : TypeOf(resourceType, node.GetChildForField("dimensions")));
                    }

                    break;
                case "instanceof_expression":
                    var patternName = node.GetChildForField("name");
                    if (patternName is not null)
                    {
                        locals.Declare(patternName.Text, TypeOf(node.GetChildForField("right"), null));
                    }

                    break;
                case "type_pattern":
                case "record_pattern_component":
                    var parts = node.NamedChildren;
                    if (parts.Count >= 2 && parts[^1].Type == "identifier")
                    {
                        locals.Declare(parts[^1].Text, TypeOf(parts[0], null));
                    }

                    break;
                case "lambda_expression":
                    var lambdaParameters = node.GetChildForField("parameters");
                    if (lambdaParameters?.Type == "identifier")
                    {
                        locals.Declare(lambdaParameters.Text, null);
                    }
                    else if (lambdaParameters?.Type == "inferred_parameters")
                    {
                        foreach (var parameter in lambdaParameters.NamedChildren)
                        {
                            locals.Declare(parameter.Text, null);
                        }
                    }

                    break;
            }

            var children = node.NamedChildren;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                pending.Push(children[i]);
            }
        }

        return locals;
    }

    /// <summary>
    /// The receiver type of one call, first hit wins: no receiver or <c>this</c> is the enclosing class (a static import of the callee wins for a call
    /// with no receiver; inside an anonymous or local class body it is unknown); <c>super</c> the superclass; <c>Outer.this</c> the outer class;
    /// a local, then a field of the type and its outer types; <c>this.x</c> the field's type; <c>new Foo()</c> Foo; a capitalised name no declaration
    /// explains is a guess; anything else (a call result, an array element) is unknown.
    /// </summary>
    public static (string? Type, bool Guessed) Resolve(
        Node? receiver,
        TypeScope? type,
        MethodLocals locals,
        StaticImports imports,
        string calleeName,
        bool inAnonymousBody)
    {
        ArgumentNullException.ThrowIfNull(locals);
        ArgumentNullException.ThrowIfNull(imports);
        if (receiver is null)
        {
            if (imports.TryGet(calleeName, out var importedClass))
            {
                return (importedClass, false);
            }

            return inAnonymousBody ? (null, false) : (type?.Name, false);
        }

        switch (receiver.Type)
        {
            case "this":
                return inAnonymousBody ? (null, false) : (type?.Name, false);
            case "super":
                return inAnonymousBody ? (null, false) : (type?.SuperName, false);
            case "identifier":
                return ResolveName(receiver.Text, type, locals);
            case "object_creation_expression":
                return (JavaText.SimpleName(receiver.GetChildForField("type")?.Text), false);
            case "parenthesized_expression":
                var inner = receiver.NamedChildren.Count == 1 ? receiver.NamedChildren[0] : null;
                return inner?.Type == "object_creation_expression" ? (JavaText.SimpleName(inner.GetChildForField("type")?.Text), false) : (null, false);
            case "field_access":
                var target = receiver.GetChildForField("object");
                var field = receiver.GetChildForField("field");
                if (field?.Type == "this" && target is not null)
                {
                    return (JavaText.SimpleName(target.Text), false);
                }

                if (target?.Type == "this" && field?.Type == "identifier")
                {
                    return inAnonymousBody ? (null, false) : FieldOf(field.Text, type);
                }

                return QualifiedGuess(receiver);
            case "scoped_identifier":
                return QualifiedGuess(receiver);
            case "method_invocation":
                return (ContainerReturn(receiver, type, locals, inAnonymousBody), false);
            default:
                return (null, false);
        }
    }

    /// <summary>
    /// <c>accounts.get(n)</c> as a receiver: the element type when <c>accounts</c> is a local or field declared with type arguments and <c>get</c> is
    /// a JDK container method that returns one (<see cref="JavaGenericReturns"/>); otherwise unknown.
    /// </summary>
    private static string? ContainerReturn(Node call, TypeScope? type, MethodLocals locals, bool inAnonymousBody)
    {
        var method = call.GetChildForField("name")?.Text;
        var target = call.GetChildForField("object");
        if (method is null || target is null)
        {
            return null;
        }

        string? declared = null;
        if (target.Type == "identifier")
        {
            declared = DeclaredText(target.Text, type, locals);
        }
        else if (target.Type == "field_access" && target.GetChildForField("object")?.Type == "this" && !inAnonymousBody
            && target.GetChildForField("field")?.Text is { } fieldName && type is not null)
        {
            declared = type.FieldTypeTexts.GetValueOrDefault(fieldName);
        }

        return JavaGenericReturns.ReturnOf(declared, method);
    }

    // A local hides a field of the same name, even when the local's type has no type arguments.
    private static string? DeclaredText(string name, TypeScope? type, MethodLocals locals)
    {
        if (locals.Types.ContainsKey(name))
        {
            return locals.TypeTexts.GetValueOrDefault(name);
        }

        var depth = 0;
        for (var scope = type; scope is not null && depth < MaxChainDepth; scope = scope.Outer, depth++)
        {
            if (scope.Fields.ContainsKey(name))
            {
                return scope.FieldTypeTexts.GetValueOrDefault(name);
            }
        }

        return null;
    }

    private static (string? Type, bool Guessed) ResolveName(string name, TypeScope? type, MethodLocals locals)
    {
        if (locals.Types.TryGetValue(name, out var local))
        {
            return (local, false);
        }

        var depth = 0;
        for (var scope = type; scope is not null && depth < MaxChainDepth; scope = scope.Outer, depth++)
        {
            if (scope.Fields.TryGetValue(name, out var fieldType))
            {
                return (fieldType, false);
            }
        }

        return name.Length > 0 && char.IsUpper(name[0]) ? (name, true) : (null, false);
    }

    private static (string? Type, bool Guessed) FieldOf(string name, TypeScope? type) =>
        type is not null && type.Fields.TryGetValue(name, out var fieldType) ? (fieldType, false) : (null, false);

    /// <summary><c>java.util.Collections</c> used as a receiver: a dotted chain of plain names whose last part is capitalised is a guessed type.</summary>
    private static (string? Type, bool Guessed) QualifiedGuess(Node receiver)
    {
        var text = receiver.Text;
        if (text.Length == 0 || text.Length > 300 || !text.All(c => char.IsLetterOrDigit(c) || c is '_' or '$' or '.' || char.IsWhiteSpace(c)))
        {
            return (null, false);
        }

        var last = text[(text.LastIndexOf('.') + 1)..].Trim();
        return last.Length > 0 && char.IsUpper(last[0]) ? (last, true) : (null, false);
    }

    private static string? TypeOf(Node? type, Node? dimensions)
    {
        if (type is null || dimensions is not null)
        {
            return null;
        }

        var text = type.Text;
        return JavaText.IsArray(text) ? null : JavaText.SimpleName(text);
    }

    private static bool IsVar(Node? type) => type is not null && type.Text == "var";

    private static string? CreatedType(Node? value) =>
        value?.Type == "object_creation_expression" ? JavaText.SimpleName(value.GetChildForField("type")?.Text) : null;

    private static Node? FirstOfType(Node node, string type)
    {
        foreach (var child in node.NamedChildren)
        {
            if (child.Type == type)
            {
                return child;
            }
        }

        return null;
    }
}
