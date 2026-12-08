using TreeSitter;
using Waymark.Core.Code;

namespace Waymark.Languages.Java;

/// <summary>Members of a type: methods, constructors, fields, enum constants, annotation elements, record components, and top-level members.</summary>
internal sealed partial class JavaExtractor
{
    private void AddMethod(Node declaration, TypeScope scope)
    {
        var name = declaration.GetChildForField("name")?.Text;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        scope.Explicit.AddMethod(name, JavaSignatures.ParameterCount(declaration.GetChildForField("parameters")));
        var type = declaration.GetChildForField("type");
        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(declaration), scope.MembersImplicitlyPublic, null);
        var (start, end) = Lines(declaration);
        var added = AddMemberEntry(new CodeMemberEntry(
            scope.Index,
            CodeMemberKind.Method,
            name,
            JavaSignatures.Method(declaration),
            type is null ? null : JavaText.Squash(type.Text, JavaSignatures.MaxSignatureChars),
            modifiers,
            attributes,
            Doc(declaration),
            start,
            end));
        if (added)
        {
            var locals = JavaReceivers.Collect(declaration, ct);

            // A JSP page's scriptlets are one method split around its declarations: a local of an earlier part is still in scope later.
            AddCalls(declaration, scope, name, name == JspProjector.ServiceMethod ? scope.CarryServiceLocals(locals) : locals);
        }
    }

    private void AddConstructor(Node declaration, TypeScope scope)
    {
        scope.Explicit.AddConstructor(scope.Name, JavaSignatures.ParameterCount(declaration.GetChildForField("parameters")));
        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(declaration), false, null);
        var (start, end) = Lines(declaration);
        var added = AddMemberEntry(new CodeMemberEntry(
            scope.Index,
            CodeMemberKind.Constructor,
            scope.Name,
            JavaSignatures.Constructor(declaration, scope.Name),
            null,
            modifiers,
            attributes,
            Doc(declaration),
            start,
            end));
        if (added)
        {
            AddCalls(declaration, scope, scope.Name, JavaReceivers.Collect(declaration, ct));
        }
    }

    /// <summary><c>record R(int x) { R { ... } }</c>: the compact canonical constructor takes the record's components as its parameters.</summary>
    private void AddCompactConstructor(Node declaration, TypeScope scope)
    {
        scope.Explicit.AddConstructor(scope.Name, scope.RecordComponents.Count);
        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(declaration), false, null);
        var (start, end) = Lines(declaration);
        var added = AddMemberEntry(new CodeMemberEntry(
            scope.Index,
            CodeMemberKind.Constructor,
            scope.Name,
            JavaSignatures.CompactConstructor(scope.Name, scope.RecordParameters ?? "()"),
            null,
            modifiers,
            attributes,
            Doc(declaration),
            start,
            end));
        if (!added)
        {
            return;
        }

        var locals = JavaReceivers.Collect(declaration, ct);
        foreach (var (type, name) in scope.RecordComponents)
        {
            if (!locals.Types.ContainsKey(name))
            {
                locals.Declare(name, JavaText.IsArray(type) ? null : JavaText.SimpleName(type));
            }
        }

        AddCalls(declaration, scope, scope.Name, locals);
    }

    /// <summary>One field per declarator: <c>int a, b[] = {1}, c;</c> gives three. Interface constants are implicitly <c>public static final</c>.</summary>
    private void AddFields(Node declaration, TypeScope scope, bool interfaceConstant)
    {
        var typeNode = declaration.GetChildForField("type");
        var typeText = typeNode is null ? string.Empty : JavaText.Squash(typeNode.Text, JavaSignatures.MaxSignatureChars);
        var implicitConstant = interfaceConstant || scope.MembersImplicitlyPublic;
        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(declaration), implicitConstant, implicitConstant ? "static final" : null);
        var words = (modifiers ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var isStatic = words.Contains("static", StringComparer.Ordinal);
        var isFinal = words.Contains("final", StringComparer.Ordinal);
        var annotations = SplitAttributes(attributes);
        var doc = Doc(declaration);
        var (start, end) = Lines(declaration);
        foreach (var declarator in declaration.GetChildrenForField("declarator"))
        {
            var name = declarator.GetChildForField("name")?.Text;
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var dimensions = declarator.GetChildForField("dimensions");
            var value = declarator.GetChildForField("value");
            var fieldType = dimensions is null ? typeText : typeText + dimensions.Text;
            scope.LombokFields.Add(new LombokField(name, fieldType, isStatic, isFinal, value is not null, annotations, start, end));
            var added = AddMemberEntry(new CodeMemberEntry(
                scope.Index,
                CodeMemberKind.Field,
                name,
                JavaSignatures.Field(typeText, declarator, withValue: true),
                fieldType,
                modifiers,
                attributes,
                doc,
                start,
                end));
            if (!added)
            {
                return;
            }

            if (value is not null)
            {
                AddCalls(value, scope, null, MethodLocals.Empty());
            }
        }
    }

    /// <summary>An enum constant is implicitly <c>public static final</c>; calls in its arguments and its class body have the constant as caller.</summary>
    private void AddEnumConstant(Node constant, TypeScope scope)
    {
        var name = constant.GetChildForField("name")?.Text;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(constant), true, "static final");
        var (start, end) = Lines(constant);
        var added = AddMemberEntry(new CodeMemberEntry(
            scope.Index,
            CodeMemberKind.EnumMember,
            name,
            JavaSignatures.EnumConstant(constant),
            null,
            modifiers,
            attributes,
            Doc(constant),
            start,
            end));
        if (added)
        {
            AddCalls(constant, scope, name, MethodLocals.Empty());
        }
    }

    /// <summary>An element of an <c>@interface</c>: a method that is implicitly public, with its default value in the signature.</summary>
    private void AddAnnotationElement(Node element, TypeScope scope)
    {
        var name = element.GetChildForField("name")?.Text;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        scope.Explicit.AddMethod(name, 0);
        var type = element.GetChildForField("type");
        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(element), true, null);
        var (start, end) = Lines(element);
        AddMemberEntry(new CodeMemberEntry(
            scope.Index,
            CodeMemberKind.Method,
            name,
            JavaSignatures.AnnotationElement(element),
            type is null ? null : JavaText.Squash(type.Text, JavaSignatures.MaxSignatureChars),
            modifiers,
            attributes,
            Doc(element),
            start,
            end));
    }

    /// <summary>The record header: each component is a field of the record for receiver types, an accessor and a constructor parameter.</summary>
    private static void AddRecordComponents(Node? parameters, TypeScope scope)
    {
        if (parameters is null)
        {
            return;
        }

        scope.RecordParameters = JavaText.Squash(parameters.Text, JavaSignatures.MaxSignatureChars);
        var (headerStart, headerEnd) = scope.HeaderLines;
        foreach (var component in parameters.NamedChildren)
        {
            string? name;
            string typeText;
            Node? componentModifiers = JavaSignatures.ModifiersOf(component);
            if (component.Type == "formal_parameter")
            {
                name = component.GetChildForField("name")?.Text;
                var dimensions = component.GetChildForField("dimensions")?.Text ?? string.Empty;
                typeText = (component.GetChildForField("type")?.Text ?? string.Empty) + dimensions;
            }
            else if (component.Type == "spread_parameter")
            {
                var declarator = component.NamedChildren.FirstOrDefault(c => c.Type == "variable_declarator");
                name = declarator?.GetChildForField("name")?.Text;
                var element = component.NamedChildren.FirstOrDefault(c => c.Type is not ("modifiers" or "variable_declarator" or "marker_annotation" or "annotation"));
                typeText = (element?.Text ?? string.Empty) + "...";
            }
            else
            {
                continue;
            }

            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            typeText = JavaText.Squash(typeText, JavaSignatures.MaxSignatureChars);
            scope.Fields[name] = JavaText.IsArray(typeText) ? null : JavaText.SimpleName(typeText);
            if (!JavaText.IsArray(typeText) && typeText.Contains('<', StringComparison.Ordinal))
            {
                scope.FieldTypeTexts[name] = typeText;
            }
            scope.RecordComponents.Add((typeText, name));
            var (_, attributes) = JavaSignatures.Modifiers(componentModifiers, false, null);
            scope.LombokFields.Add(new LombokField(name, typeText, false, true, false, SplitAttributes(attributes), headerStart, headerEnd));
        }
    }

    /// <summary>A method declared outside any class (a compact source file, final in Java 25): a function of the file.</summary>
    private void AddTopLevelMethod(Node declaration)
    {
        var name = declaration.GetChildForField("name")?.Text;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        var type = declaration.GetChildForField("type");
        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(declaration), true, null);
        var (start, end) = Lines(declaration);
        var added = AddMemberEntry(new CodeMemberEntry(
            null,
            CodeMemberKind.Function,
            name,
            JavaSignatures.Method(declaration),
            type is null ? null : JavaText.Squash(type.Text, JavaSignatures.MaxSignatureChars),
            modifiers,
            attributes,
            Doc(declaration),
            start,
            end));
        if (added)
        {
            AddCalls(declaration, null, name, JavaReceivers.Collect(declaration, ct));
        }
    }

    /// <summary>A field of a compact source file: a variable of the file.</summary>
    private void AddTopLevelVariables(Node declaration)
    {
        var typeNode = declaration.GetChildForField("type");
        var typeText = typeNode is null ? string.Empty : JavaText.Squash(typeNode.Text, JavaSignatures.MaxSignatureChars);
        var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(declaration), true, null);
        var (start, end) = Lines(declaration);
        foreach (var declarator in declaration.GetChildrenForField("declarator"))
        {
            var name = declarator.GetChildForField("name")?.Text;
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var added = AddMemberEntry(new CodeMemberEntry(
                null,
                CodeMemberKind.Variable,
                name,
                JavaSignatures.Field(typeText, declarator, withValue: true),
                typeText.Length == 0 ? null : typeText,
                modifiers,
                attributes,
                Doc(declaration),
                start,
                end));
            if (!added)
            {
                return;
            }

            var value = declarator.GetChildForField("value");
            if (value is not null)
            {
                AddCalls(value, null, null, MethodLocals.Empty());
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

    private static string? Doc(Node declaration) => JavadocReader.Summary(JavadocReader.For(declaration), JavaSignatures.MaxSummaryChars);
}
