using Waymark.Core.Code;

namespace Waymark.Languages.Java;

/// <summary>
/// Applies the Lombok rules to one type: accessors (<c>@Getter</c>, <c>@Setter</c>, <c>@With</c>, <c>@Accessors</c>), constructors
/// (<c>@NoArgsConstructor</c>, <c>@AllArgsConstructor</c>, <c>@RequiredArgsConstructor</c>, and those <c>@Data</c> and <c>@Value</c> imply), <c>equals</c>,
/// <c>hashCode</c>, <c>toString</c>, the logger field, and <c>@Builder</c> / <c>@SuperBuilder</c> with its nested builder type.
/// </summary>
internal sealed class LombokRules(LombokInput input)
{
    private readonly List<CodeMemberEntry> _members = [];
    private readonly HashSet<string> _added = new(StringComparer.Ordinal);

    public GeneratedResult Build()
    {
        var typeAnnotations = input.TypeAnnotations;
        var data = Find(typeAnnotations, "Data");
        var value = Find(typeAnnotations, "Value");
        var classAccessors = Find(typeAnnotations, "Accessors");

        foreach (var field in input.Fields)
        {
            var config = AccessorConfig.Parse(Find(field.Annotations, "Accessors") ?? classAccessors);
            var baseName = config.Strip(field.Name);
            if (baseName is null)
            {
                continue;
            }

            var isFinal = field.IsFinal || value is not null;
            AddGetter(field, baseName, config, typeAnnotations, data, value);
            if (!isFinal)
            {
                AddSetter(field, baseName, config, typeAnnotations, data);
            }

            AddWith(field, baseName, typeAnnotations);
        }

        AddConstructors(typeAnnotations, data, value);
        AddObjectMethods(typeAnnotations, data, value);
        AddLogField(typeAnnotations);
        var (builderType, builderMembers) = AddBuilder(typeAnnotations, value);
        return new GeneratedResult(_members, builderType, builderMembers);
    }

    private void AddGetter(LombokField field, string baseName, AccessorConfig config, IReadOnlyList<string> typeAnnotations, string? data, string? value)
    {
        var own = Find(field.Annotations, "Getter");
        string producer;
        string? visibility;
        if (own is not null)
        {
            producer = "Getter";
            visibility = Access(own);
        }
        else if (!field.IsStatic && Find(typeAnnotations, "Getter") is { } classGetter)
        {
            producer = "Getter";
            visibility = Access(classGetter);
        }
        else if (!field.IsStatic && (data ?? value) is not null)
        {
            producer = data is not null ? "Data" : "Value";
            visibility = "public";
        }
        else
        {
            return;
        }

        if (visibility is null)
        {
            return;
        }

        var isBoolean = field.TypeText == "boolean";
        var name = config.Fluent ? baseName : isBoolean ? (StartsWithIs(baseName) ? baseName : "is" + JavaText.Capitalize(baseName)) : "get" + JavaText.Capitalize(baseName);
        Add(CodeMemberKind.Method, name, 0, $"{field.TypeText} {name}()", field.TypeText, visibility, field.IsStatic, producer, field);
    }

    private void AddSetter(LombokField field, string baseName, AccessorConfig config, IReadOnlyList<string> typeAnnotations, string? data)
    {
        var own = Find(field.Annotations, "Setter");
        string producer;
        string? visibility;
        if (own is not null)
        {
            producer = "Setter";
            visibility = Access(own);
        }
        else if (!field.IsStatic && Find(typeAnnotations, "Setter") is { } classSetter)
        {
            producer = "Setter";
            visibility = Access(classSetter);
        }
        else if (!field.IsStatic && data is not null)
        {
            producer = "Data";
            visibility = "public";
        }
        else
        {
            return;
        }

        if (visibility is null)
        {
            return;
        }

        var isBoolean = field.TypeText == "boolean";
        var name = config.Fluent ? baseName : "set" + JavaText.Capitalize(isBoolean && StartsWithIs(baseName) ? baseName[2..] : baseName);
        var returns = config.Chain ? input.TypeName : "void";
        Add(CodeMemberKind.Method, name, 1, $"{returns} {name}({field.TypeText} {field.Name})", returns, visibility, field.IsStatic, producer, field);
    }

    private void AddWith(LombokField field, string baseName, IReadOnlyList<string> typeAnnotations)
    {
        if (field.IsStatic)
        {
            return;
        }

        var annotation = Find(field.Annotations, "With") ?? Find(typeAnnotations, "With");
        var visibility = annotation is null ? null : Access(annotation);
        if (visibility is null)
        {
            return;
        }

        var isBoolean = field.TypeText == "boolean";
        var name = "with" + JavaText.Capitalize(isBoolean && StartsWithIs(baseName) ? baseName[2..] : baseName);
        Add(CodeMemberKind.Method, name, 1, $"{input.TypeName} {name}({field.TypeText} {field.Name})", input.TypeName, visibility, false, "With", field);
    }

    private void AddConstructors(IReadOnlyList<string> typeAnnotations, string? data, string? value)
    {
        var instance = input.Fields.Where(f => !f.IsStatic).ToList();
        var noArgs = Find(typeAnnotations, "NoArgsConstructor");
        var allArgs = Find(typeAnnotations, "AllArgsConstructor");
        var requiredArgs = Find(typeAnnotations, "RequiredArgsConstructor");
        var anyConstructorAnnotation = noArgs is not null || allArgs is not null || requiredArgs is not null;
        var implied = input.Explicit.Constructors == 0 && !anyConstructorAnnotation;

        if (noArgs is not null)
        {
            AddConstructor("NoArgsConstructor", noArgs, []);
        }

        var allFields = instance.Where(f => !(f.IsFinal && f.HasInitializer)).ToList();
        if (allArgs is not null)
        {
            AddConstructor("AllArgsConstructor", allArgs, allFields);
        }
        else if (value is not null && implied)
        {
            AddConstructor("Value", null, allFields);
        }

        var required = instance.Where(f => !f.HasInitializer && (f.IsFinal || value is not null || Find(f.Annotations, "NonNull") is not null)).ToList();
        if (requiredArgs is not null)
        {
            AddConstructor("RequiredArgsConstructor", requiredArgs, required);
        }
        else if (data is not null && value is null && implied)
        {
            AddConstructor("Data", null, required);
        }
    }

    private void AddConstructor(string producer, string? annotation, IReadOnlyList<LombokField> fields)
    {
        if (input.Kind == CodeTypeKind.Interface || input.Kind == CodeTypeKind.Enum && annotation is null)
        {
            return;
        }

        var parameters = string.Join(", ", fields.Select(f => $"{f.TypeText} {f.Name}"));
        var staticName = annotation is null ? null : ArgString(JavaText.AnnotationArguments(annotation), "staticName");
        var visibility = annotation is null ? "public" : Access(annotation) ?? "public";
        if (!string.IsNullOrEmpty(staticName))
        {
            AddHeader(CodeMemberKind.Method, staticName, fields.Count, $"static {input.TypeName} {staticName}({parameters})", input.TypeName, visibility, true, producer);
            visibility = "private";
        }

        AddHeader(CodeMemberKind.Constructor, input.TypeName, fields.Count, $"{input.TypeName}({parameters})", null, visibility, false, producer);
    }

    private void AddObjectMethods(IReadOnlyList<string> typeAnnotations, string? data, string? value)
    {
        var both = data ?? value;
        var producer = data is not null ? "Data" : "Value";
        if (both is not null || Find(typeAnnotations, "EqualsAndHashCode") is not null)
        {
            var from = both is not null ? producer : "EqualsAndHashCode";
            AddHeader(CodeMemberKind.Method, "equals", 1, "boolean equals(Object o)", "boolean", "public", false, from);
            AddHeader(CodeMemberKind.Method, "hashCode", 0, "int hashCode()", "int", "public", false, from);
        }

        if (both is not null || Find(typeAnnotations, "ToString") is not null)
        {
            AddHeader(CodeMemberKind.Method, "toString", 0, "String toString()", "String", "public", false, both is not null ? producer : "ToString");
        }
    }

    private void AddLogField(IReadOnlyList<string> typeAnnotations)
    {
        var loggerType = JavaGeneratedMembers.LogFieldType(typeAnnotations, input.Imports);
        if (loggerType is null || input.Explicit.HasField("log") || !_added.Add("field:log"))
        {
            return;
        }

        var producer = typeAnnotations.Select(JavaText.AnnotationName).FirstOrDefault(n => JavaGeneratedMembers.LogFieldType([n], input.Imports) is not null) ?? "Slf4j";
        _members.Add(JavaGeneratedMembers.Entry(
            input.TypeIndex, CodeMemberKind.Field, "log", $"{loggerType} log", loggerType, "private", true, producer,
            $"Generated by Lombok @{producer}: the class logger.", input.HeaderStart, input.HeaderEnd));
    }

    private (CodeTypeEntry? Type, IReadOnlyList<CodeMemberEntry> Members) AddBuilder(IReadOnlyList<string> typeAnnotations, string? value)
    {
        var annotation = Find(typeAnnotations, "Builder") ?? Find(typeAnnotations, "SuperBuilder");
        if (annotation is null || input.Kind is CodeTypeKind.Interface or CodeTypeKind.Enum)
        {
            return (null, []);
        }

        var producer = JavaText.AnnotationName(annotation);
        var arguments = JavaText.AnnotationArguments(annotation);
        var builderClass = ArgString(arguments, "builderClassName") is { Length: > 0 } custom ? custom : input.TypeName + "Builder";
        var builderMethod = ArgString(arguments, "builderMethodName") ?? "builder";
        var buildMethod = ArgString(arguments, "buildMethodName") is { Length: > 0 } build ? build : "build";
        var toBuilder = Compact(arguments).Contains("toBuilder=true", StringComparison.Ordinal);
        if (builderMethod.Length > 0)
        {
            AddHeader(CodeMemberKind.Method, builderMethod, 0, $"static {builderClass} {builderMethod}()", builderClass, "public", true, producer);
        }

        if (toBuilder)
        {
            AddHeader(CodeMemberKind.Method, "toBuilder", 0, $"{builderClass} toBuilder()", builderClass, "public", false, producer);
        }

        var builderType = new CodeTypeEntry(
            CodeTypeKind.Class,
            builderClass,
            $"{input.TypeFullName}.{builderClass}",
            input.Namespace,
            null,
            "public static " + JavaGeneratedMembers.GeneratedModifier,
            producer,
            $"Generated by Lombok @{producer}: the builder of {input.TypeName}.",
            input.HeaderStart,
            Math.Max(input.HeaderStart, input.HeaderEnd));
        var doc = $"Generated by Lombok @{producer} on {input.TypeName}.";
        var members = new List<CodeMemberEntry>();
        foreach (var field in input.Fields.Where(f => !f.IsStatic && !((f.IsFinal || value is not null) && f.HasInitializer)))
        {
            members.Add(JavaGeneratedMembers.Entry(
                null, CodeMemberKind.Method, field.Name, $"{builderClass} {field.Name}({field.TypeText} {field.Name})", builderClass, "public", false, producer, doc, field.StartLine, field.EndLine));
        }

        members.Add(JavaGeneratedMembers.Entry(
            null, CodeMemberKind.Method, buildMethod, $"{input.TypeName} {buildMethod}()", input.TypeName, "public", false, producer, doc, input.HeaderStart, input.HeaderEnd));
        return (builderType, members);
    }

    private void Add(CodeMemberKind kind, string name, int arity, string signature, string? returns, string visibility, bool isStatic, string producer, LombokField field)
    {
        if (input.Explicit.Has(name, arity) || !_added.Add(name + "/" + arity))
        {
            return;
        }

        _members.Add(JavaGeneratedMembers.Entry(
            input.TypeIndex, kind, name, JavaText.Squash(signature, JavaSignatures.MaxSignatureChars), returns, visibility, isStatic, producer,
            $"Generated by Lombok @{producer} from field '{field.Name}'.", field.StartLine, field.EndLine));
    }

    private void AddHeader(CodeMemberKind kind, string name, int arity, string signature, string? returns, string visibility, bool isStatic, string producer)
    {
        if (input.Explicit.Has(name, arity) || !_added.Add(name + "/" + arity))
        {
            return;
        }

        _members.Add(JavaGeneratedMembers.Entry(
            input.TypeIndex, kind, name, JavaText.Squash(signature, JavaSignatures.MaxSignatureChars), returns, visibility, isStatic, producer,
            $"Generated by Lombok @{producer} on {input.TypeName}.", input.HeaderStart, input.HeaderEnd));
    }

    /// <summary>The first annotation in <paramref name="annotations"/> named <paramref name="simpleName"/> that the file takes from Lombok.</summary>
    private string? Find(IReadOnlyList<string> annotations, string simpleName)
    {
        foreach (var annotation in annotations)
        {
            if (JavaText.AnnotationName(annotation) == simpleName && JavaGeneratedMembers.IsLombok(annotation, simpleName, input.Imports))
            {
                return annotation;
            }
        }

        return null;
    }

    /// <summary>The visibility an annotation's <c>AccessLevel</c> asks for; null for <c>AccessLevel.NONE</c>, public when none is given.</summary>
    private static string? Access(string annotation)
    {
        var arguments = JavaText.AnnotationArguments(annotation);
        if (arguments.Contains("AccessLevel.NONE", StringComparison.Ordinal))
        {
            return null;
        }

        if (arguments.Contains("AccessLevel.PROTECTED", StringComparison.Ordinal))
        {
            return "protected";
        }

        if (arguments.Contains("AccessLevel.PRIVATE", StringComparison.Ordinal))
        {
            return "private";
        }

        return arguments.Contains("AccessLevel.PACKAGE", StringComparison.Ordinal) || arguments.Contains("AccessLevel.MODULE", StringComparison.Ordinal)
            ? string.Empty
            : "public";
    }

    private static bool StartsWithIs(string name) => name.Length > 2 && name.StartsWith("is", StringComparison.Ordinal) && char.IsUpper(name[2]);

    private static string Compact(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    /// <summary>The string literal given for <paramref name="key"/> in an annotation's arguments (<c>builderClassName = "Maker"</c>); null when absent.</summary>
    internal static string? ArgString(string arguments, string key)
    {
        var index = 0;
        while ((index = arguments.IndexOf(key, index, StringComparison.Ordinal)) >= 0)
        {
            var i = index + key.Length;
            while (i < arguments.Length && char.IsWhiteSpace(arguments[i]))
            {
                i++;
            }

            if (i < arguments.Length && arguments[i] == '=')
            {
                i++;
                while (i < arguments.Length && char.IsWhiteSpace(arguments[i]))
                {
                    i++;
                }

                if (i < arguments.Length && arguments[i] == '"')
                {
                    var close = arguments.IndexOf('"', i + 1);
                    return close < 0 ? null : arguments[(i + 1)..close];
                }

                return null;
            }

            index = i;
        }

        return null;
    }

    /// <summary>What <c>@Accessors</c> asks for: bare names (<c>fluent</c>), setters that return the type (<c>chain</c>), and field prefixes to strip.</summary>
    private sealed record AccessorConfig(bool Fluent, bool Chain, IReadOnlyList<string> Prefixes)
    {
        private static readonly AccessorConfig Default = new(false, false, []);

        public static AccessorConfig Parse(string? annotation)
        {
            if (annotation is null)
            {
                return Default;
            }

            var arguments = JavaText.AnnotationArguments(annotation);
            var compact = Compact(arguments);
            var fluent = compact.Contains("fluent=true", StringComparison.Ordinal);
            var chain = fluent || compact.Contains("chain=true", StringComparison.Ordinal);
            var prefixes = new List<string>();
            var start = arguments.IndexOf("prefix", StringComparison.Ordinal);
            if (start >= 0)
            {
                var end = arguments.IndexOf('}', start);
                var comma = arguments.IndexOf(',', start);
                var stop = arguments.IndexOf('{', start) is var brace && brace >= 0 && (comma < 0 || brace < comma) ? (end < 0 ? arguments.Length : end) : (comma < 0 ? arguments.Length : comma);
                var section = arguments[start..stop];
                var quote = section.IndexOf('"', StringComparison.Ordinal);
                while (quote >= 0)
                {
                    var close = section.IndexOf('"', quote + 1);
                    if (close < 0)
                    {
                        break;
                    }

                    prefixes.Add(section[(quote + 1)..close]);
                    quote = section.IndexOf('"', close + 1);
                }
            }

            return new AccessorConfig(fluent, chain, prefixes);
        }

        /// <summary>The field name without its prefix; null when prefixes are set and none matches, since Lombok then makes no accessor.</summary>
        public string? Strip(string name)
        {
            if (Prefixes.Count == 0)
            {
                return name;
            }

            foreach (var prefix in Prefixes)
            {
                if (prefix.Length == 0)
                {
                    return name;
                }

                if (name.Length > prefix.Length
                    && name.StartsWith(prefix, StringComparison.Ordinal)
                    && (!char.IsLetter(prefix[^1]) || char.IsUpper(name[prefix.Length])))
                {
                    var rest = name[prefix.Length..];
                    return char.ToLowerInvariant(rest[0]) + rest[1..];
                }
            }

            return null;
        }
    }
}
