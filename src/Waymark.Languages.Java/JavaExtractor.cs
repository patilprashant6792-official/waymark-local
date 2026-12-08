using TreeSitter;
using Waymark.Core.Code;

namespace Waymark.Languages.Java;

/// <param name="Imports">Import statements as written without the final <c>;</c>; for <c>module-info.java</c> the module directives.</param>
/// <param name="GeneratedTypes">Types that exist only after compilation (a Lombok builder); they follow <paramref name="Types"/> in the stored order.</param>
/// <param name="GeneratedMembers">Members that exist only after compilation; their type index already counts <paramref name="GeneratedTypes"/>.</param>
/// <param name="PackageNotice">For <c>package-info.java</c>: one line naming the package, its annotations and its Javadoc summary.</param>
internal sealed record JavaExtraction(
    IReadOnlyList<string> Imports,
    IReadOnlyList<CodeTypeEntry> Types,
    IReadOnlyList<CodeMemberEntry> Members,
    IReadOnlyList<CodeCallSiteEntry> CallSites,
    IReadOnlyList<CodeTypeEntry> GeneratedTypes,
    IReadOnlyList<CodeMemberEntry> GeneratedMembers,
    bool Truncated,
    string? Package,
    string? PackageNotice);

/// <summary>
/// Reads one parsed Java file into types, members and call sites. Declarations are walked recursively up to a nesting cap; expressions are scanned
/// with an explicit stack, so a very deep builder chain cannot overflow the stack. One instance per file.
/// </summary>
/// <remarks>
/// Mapping: class, interface, enum and record are their own kinds; an <c>@interface</c> is an Interface with the modifier <c>annotation</c>;
/// <c>module-info.java</c> gives one Namespace type named after the module. Methods, constructors (named after the class), fields (one per declarator),
/// enum constants and annotation elements are members. Anonymous and local classes and lambdas stay inside the member that declares them.
/// Annotations are the attributes; the Javadoc's first sentence is the summary. Members that exist only after compilation are returned apart
/// (<see cref="JavaExtraction.GeneratedMembers"/>), so body words are never taken for them.
/// </remarks>
internal sealed partial class JavaExtractor(string relativePath, int lineCount, CodeIndexLimits limits, CancellationToken ct)
{
    private const int MaxImports = 1000;
    private const int MaxNesting = 48;
    private const int MaxChainDepth = 64;

    private static readonly HashSet<string> TypeDeclarations = new(StringComparer.Ordinal)
    {
        "class_declaration", "interface_declaration", "enum_declaration", "record_declaration", "annotation_type_declaration",
    };

    private readonly List<string> _imports = [];
    private readonly HashSet<string> _seenImports = new(StringComparer.Ordinal);
    private readonly List<CodeTypeEntry> _types = [];
    private readonly List<CodeMemberEntry> _members = [];
    private readonly List<CodeCallSiteEntry> _calls = [];
    private readonly List<CodeMemberEntry> _generatedMembers = [];
    private readonly List<(CodeTypeEntry Type, IReadOnlyList<CodeMemberEntry> Members)> _builders = [];
    private readonly StaticImports _staticImports = new();
    private LombokImports _lombok = LombokImports.None;
    private string? _package;
    private Node? _packageDeclaration;
    private bool _membersFull;
    private bool _callsFull;

    public JavaExtraction Extract(Node root)
    {
        ArgumentNullException.ThrowIfNull(root);
        ReadHeader(root.NamedChildren, insideError: false);
        _lombok = JavaGeneratedMembers.ReadImports(_imports);
        WalkProgram(root.NamedChildren, insideError: false);
        var (generatedTypes, generatedMembers) = FinishGenerated();
        return new JavaExtraction(
            _imports,
            _types,
            _members,
            _calls,
            generatedTypes,
            generatedMembers,
            _membersFull || _callsFull,
            _package,
            PackageNotice());
    }

    private void ReadHeader(IReadOnlyList<Node> nodes, bool insideError)
    {
        foreach (var node in nodes)
        {
            switch (node.Type)
            {
                case "package_declaration":
                    if (_package is null)
                    {
                        _packageDeclaration = node;
                        _package = FirstOfType(node, "scoped_identifier", "identifier")?.Text.Trim();
                    }

                    break;
                case "import_declaration":
                    AddImport(node);
                    break;
                case "ERROR" when !insideError:
                    ReadHeader(node.NamedChildren, insideError: true);
                    break;
            }
        }
    }

    private void AddImport(Node node)
    {
        if (_imports.Count >= MaxImports)
        {
            return;
        }

        var text = JavaText.Squash(node.Text, JavaSignatures.MaxImportChars).TrimEnd(';').Trim();
        if (text.Length > 0 && _seenImports.Add(text))
        {
            _imports.Add(text);
        }

        var isStatic = node.Children.Any(c => c.Type == "static");
        var wildcard = node.Children.Any(c => c.Type == "asterisk");
        if (isStatic && !wildcard && FirstOfType(node, "scoped_identifier") is { } path)
        {
            _staticImports.Add(path.Text);
        }
    }

    private void WalkProgram(IReadOnlyList<Node> nodes, bool insideError)
    {
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            if (_membersFull)
            {
                return;
            }

            if (TypeDeclarations.Contains(node.Type))
            {
                AddType(node, null, 0);
                continue;
            }

            switch (node.Type)
            {
                case "module_declaration":
                    AddModule(node);
                    break;
                case "method_declaration":
                    AddTopLevelMethod(node);
                    break;
                case "field_declaration":
                case "local_variable_declaration":
                    AddTopLevelVariables(node);
                    break;
                case "ERROR" when !insideError:
                    // tree-sitter wraps what it could not fit (newer syntax such as `import module`) in an ERROR node; what it holds is walked once.
                    WalkProgram(node.NamedChildren, insideError: true);
                    break;
            }
        }
    }

    private void AddType(Node declaration, TypeScope? outer, int depth)
    {
        var name = declaration.GetChildForField("name")?.Text;
        if (string.IsNullOrEmpty(name) || depth >= MaxNesting)
        {
            return;
        }

        if (_types.Count >= limits.MaxMembersPerFile)
        {
            _membersFull = true;
            return;
        }

        var isAnnotation = declaration.Type == "annotation_type_declaration";
        var kind = declaration.Type switch
        {
            "interface_declaration" or "annotation_type_declaration" => CodeTypeKind.Interface,
            "enum_declaration" => CodeTypeKind.Enum,
            "record_declaration" => CodeTypeKind.Record,
            _ => CodeTypeKind.Class,
        };

        // A type nested in an interface is implicitly public and static.
        var implicitPublic = outer?.MembersImplicitlyPublic == true;
        var extra = (isAnnotation ? "annotation " : string.Empty) + (implicitPublic ? "static" : string.Empty);
        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(declaration), implicitPublic, extra.Trim());
        var fullName = outer is not null ? $"{outer.FullName}.{name}" : _package is null ? name : $"{_package}.{name}";
        var (bases, superName) = ReadBases(declaration, kind);
        var (start, end) = Lines(declaration);
        var index = _types.Count;
        _types.Add(new CodeTypeEntry(
            kind,
            name,
            fullName,
            _package,
            bases,
            modifiers,
            attributes,
            JavadocReader.Summary(JavadocReader.For(declaration), JavaSignatures.MaxSummaryChars),
            start,
            end)
        {
            TypeParameters = declaration.GetChildForField("type_parameters") is { } typeParameters
                ? JavaText.Squash(typeParameters.Text, JavaSignatures.MaxAttributeChars)
                : null,
        });

        var body = declaration.GetChildForField("body");
        var scope = new TypeScope(index, name, fullName, superName, outer, kind, isAnnotation)
        {
            Annotations = SplitAttributes(attributes),
            HeaderLines = HeaderLines(declaration, body),
        };

        if (kind == CodeTypeKind.Record)
        {
            AddRecordComponents(declaration.GetChildForField("parameters"), scope);
        }

        if (JavaGeneratedMembers.LogFieldType(scope.Annotations, _lombok) is { } loggerType)
        {
            scope.Fields["log"] = loggerType;
        }

        if (body is not null)
        {
            RegisterFields(body, scope);
            WalkBody(body, scope, depth);
        }

        AddGenerated(scope);
    }

    /// <summary>Superclass first, then the implemented or extended interfaces, comma separated with type arguments kept; <c>permits</c> is left out.</summary>
    private static (string? BaseList, string? SuperName) ReadBases(Node declaration, CodeTypeKind kind)
    {
        var parts = new List<string>();
        string? superName = null;
        foreach (var child in declaration.NamedChildren)
        {
            switch (child.Type)
            {
                case "superclass":
                    var superType = child.NamedChildren.Count > 0 ? child.NamedChildren[^1] : null;
                    if (superType is not null)
                    {
                        var text = JavaText.Squash(superType.Text, JavaSignatures.MaxSignatureChars);
                        parts.Insert(0, text);
                        superName = kind == CodeTypeKind.Class ? JavaText.SimpleName(text) : null;
                    }

                    break;
                case "super_interfaces":
                case "extends_interfaces":
                    var list = FirstOfType(child, "type_list");
                    foreach (var type in list?.NamedChildren ?? child.NamedChildren)
                    {
                        parts.Add(JavaText.Squash(type.Text, JavaSignatures.MaxSignatureChars));
                    }

                    break;
            }
        }

        return (parts.Count == 0 ? null : JavaText.Squash(string.Join(", ", parts), JavaSignatures.MaxSignatureChars), superName);
    }

    private void WalkBody(Node body, TypeScope scope, int depth)
    {
        foreach (var child in body.NamedChildren)
        {
            ct.ThrowIfCancellationRequested();
            if (_membersFull)
            {
                return;
            }

            if (TypeDeclarations.Contains(child.Type))
            {
                AddType(child, scope, depth + 1);
                continue;
            }

            switch (child.Type)
            {
                case "method_declaration":
                    AddMethod(child, scope);
                    break;
                case "constructor_declaration":
                    AddConstructor(child, scope);
                    break;
                case "compact_constructor_declaration":
                    AddCompactConstructor(child, scope);
                    break;
                case "field_declaration":
                    AddFields(child, scope, interfaceConstant: false);
                    break;
                case "constant_declaration":
                    AddFields(child, scope, interfaceConstant: true);
                    break;
                case "enum_constant":
                    AddEnumConstant(child, scope);
                    break;
                case "enum_body_declarations":
                    WalkBody(child, scope, depth);
                    break;
                case "annotation_type_element_declaration":
                    AddAnnotationElement(child, scope);
                    break;
                case "static_initializer":
                case "block":
                    // An initializer is no member: its calls have the type as caller.
                    AddCalls(child, scope, null, JavaReceivers.Collect(child, ct));
                    break;
                case "ERROR":
                    if (depth < MaxNesting)
                    {
                        WalkBody(child, scope, depth + 1);
                    }

                    break;
            }
        }
    }

    /// <summary>Records every field's declared type before member bodies are walked, so a method can use a field declared below it.</summary>
    private static void RegisterFields(Node body, TypeScope scope)
    {
        foreach (var child in body.NamedChildren)
        {
            switch (child.Type)
            {
                case "field_declaration":
                case "constant_declaration":
                    var typeText = child.GetChildForField("type")?.Text;
                    foreach (var declarator in child.GetChildrenForField("declarator"))
                    {
                        var name = declarator.GetChildForField("name")?.Text;
                        if (string.IsNullOrEmpty(name))
                        {
                            continue;
                        }

                        var isArray = declarator.GetChildForField("dimensions") is not null || JavaText.IsArray(typeText);
                        scope.Fields[name] = isArray ? null : JavaText.SimpleName(typeText);
                        if (!isArray && typeText is not null && typeText.Contains('<', StringComparison.Ordinal))
                        {
                            scope.FieldTypeTexts[name] = JavaText.Squash(typeText, JavaSignatures.MaxSignatureChars);
                        }
                        scope.Explicit.AddField(name);
                    }

                    break;
                case "enum_constant":
                    var constant = child.GetChildForField("name")?.Text;
                    if (!string.IsNullOrEmpty(constant))
                    {
                        scope.Fields[constant] = scope.Name;
                    }

                    break;
                case "enum_body_declarations":
                    RegisterFields(child, scope);
                    break;
            }
        }
    }

    private void AddGenerated(TypeScope scope)
    {
        var (headerStart, headerEnd) = scope.HeaderLines;
        if (scope.Kind == CodeTypeKind.Record)
        {
            _generatedMembers.AddRange(JavaGeneratedMembers.ForRecord(scope.Index, scope.Name, scope.RecordComponents, scope.Explicit, headerStart, headerEnd));
        }
        else if (scope.Kind == CodeTypeKind.Enum)
        {
            _generatedMembers.AddRange(JavaGeneratedMembers.ForEnum(scope.Index, scope.Name, headerStart, headerEnd));
        }

        var result = JavaGeneratedMembers.ForLombok(new LombokInput(
            scope.Index,
            scope.Name,
            scope.FullName,
            _package,
            scope.Kind,
            scope.Annotations,
            scope.LombokFields,
            scope.Explicit,
            _lombok,
            headerStart,
            headerEnd));
        _generatedMembers.AddRange(result.Members);
        if (result.BuilderType is not null)
        {
            _builders.Add((result.BuilderType, result.BuilderMembers));
        }
    }

    /// <summary>Gives each builder type its place after the declared types, sets its members' type index, and keeps the per-file member limit.</summary>
    private (IReadOnlyList<CodeTypeEntry> Types, IReadOnlyList<CodeMemberEntry> Members) FinishGenerated()
    {
        var types = new List<CodeTypeEntry>();
        var members = new List<CodeMemberEntry>(_generatedMembers);
        foreach (var (type, builderMembers) in _builders)
        {
            if (_types.Count + types.Count >= limits.MaxMembersPerFile)
            {
                _membersFull = true;
                break;
            }

            var index = _types.Count + types.Count;
            types.Add(type);
            members.AddRange(builderMembers.Select(m => m with { TypeIndex = index }));
        }

        var room = Math.Max(0, limits.MaxMembersPerFile - _members.Count);
        if (members.Count > room)
        {
            members.RemoveRange(room, members.Count - room);
            _membersFull = true;
        }

        return (types, members);
    }

    private void AddModule(Node declaration)
    {
        var name = (declaration.GetChildForField("name") ?? FirstOfType(declaration, "scoped_identifier", "identifier"))?.Text;
        if (string.IsNullOrEmpty(name) || _types.Count >= limits.MaxMembersPerFile)
        {
            return;
        }

        var open = declaration.Children.Any(c => c.Type == "open") ? "open" : null;
        var (_, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(declaration), false, null);
        var (start, end) = Lines(declaration);
        _types.Add(new CodeTypeEntry(
            CodeTypeKind.Namespace,
            name,
            name,
            null,
            null,
            open,
            attributes,
            JavadocReader.Summary(JavadocReader.For(declaration), JavaSignatures.MaxSummaryChars),
            start,
            end));

        var body = declaration.GetChildForField("body") ?? FirstOfType(declaration, "module_body");
        foreach (var directive in body?.NamedChildren ?? [])
        {
            if (directive.Type.EndsWith("_module_directive", StringComparison.Ordinal) && _imports.Count < MaxImports)
            {
                var text = JavaText.Squash(directive.Text, JavaSignatures.MaxImportChars).TrimEnd(';').Trim();
                if (text.Length > 0 && _seenImports.Add(text))
                {
                    _imports.Add(text);
                }
            }
        }
    }

    private string? PackageNotice()
    {
        var fileName = relativePath.Replace('\\', '/');
        fileName = fileName[(fileName.LastIndexOf('/') + 1)..];
        if (!fileName.Equals("package-info.java", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var package = _package ?? JavaPackageNames.FromPath(relativePath);
        var notice = package.Length == 0 ? "package-info.java" : $"package-info.java: package {package}";
        if (_packageDeclaration is not null)
        {
            var annotations = _packageDeclaration.NamedChildren
                .Where(c => c.Type is "annotation" or "marker_annotation")
                .Select(c => JavaText.Squash(c.Text, JavaSignatures.MaxAttributeChars))
                .ToList();
            if (annotations.Count > 0)
            {
                notice += "; annotations: " + string.Join(", ", annotations);
            }

            var summary = JavadocReader.Summary(JavadocReader.For(_packageDeclaration), JavaSignatures.MaxSummaryChars);
            if (summary is not null)
            {
                notice += "; " + summary;
            }
        }

        return notice;
    }

    private static IReadOnlyList<string> SplitAttributes(string? attributes) =>
        attributes is null ? [] : attributes.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The lines of a type's header: from its first annotation to the line its body opens on.</summary>
    private (int Start, int End) HeaderLines(Node declaration, Node? body)
    {
        var (start, _) = Lines(declaration);
        var end = body is null ? start : Math.Max(start, body.StartPosition.Row + 1);
        return (start, Math.Min(end, Math.Max(start, lineCount)));
    }

    private static Node? FirstOfType(Node node, params string[] types)
    {
        foreach (var child in node.NamedChildren)
        {
            if (types.Contains(child.Type, StringComparer.Ordinal))
            {
                return child;
            }
        }

        return null;
    }

    /// <summary>1-based first and last line of a node. A node that ends at the start of a line ends on the line before.</summary>
    private (int Start, int End) Lines(Node node)
    {
        var start = node.StartPosition.Row + 1;
        var endRow = node.EndPosition.Row;
        if (node.EndPosition.Column == 0 && endRow > node.StartPosition.Row)
        {
            endRow--;
        }

        var end = Math.Max(start, endRow + 1);
        return (start, Math.Min(end, Math.Max(start, lineCount)));
    }
}
