namespace Waymark.Modules.NuGet.Maven;

/// <summary>The API of a library read from its class files: the same visibility, shaded and internal rules as the sources.</summary>
internal static partial class JavaApiModel
{
    private static readonly HashSet<string> ImplicitSupers = new(StringComparer.Ordinal)
    {
        "java/lang/Object", "java/lang/Enum", "java/lang/Record", "java/lang/annotation/Annotation",
    };

    /// <param name="exportedPackages">The packages a module-info exports; null when unknown.</param>
    public static IReadOnlyList<JavaApiType> FromClasses(IReadOnlyList<ClassFileModel> classes, IReadOnlySet<string>? exportedPackages = null)
    {
        ArgumentNullException.ThrowIfNull(classes);
        var byName = classes.GroupBy(c => c.InternalName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var visible = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<JavaApiType>();

        // Outer classes first, so a member class can check that the class around it is visible too.
        foreach (var model in classes.OrderBy(c => c.InternalName.Count(ch => ch == '$')).ThenBy(c => c.InternalName, StringComparer.Ordinal))
        {
            if (IsShaded(model.Package) || (model.Flags & (AccessFlags.Public | AccessFlags.Protected)) == 0)
            {
                continue;
            }

            if (model.OuterName is { } outer && (!byName.ContainsKey(outer) || !visible.Contains(outer)))
            {
                continue;
            }

            visible.Add(model.InternalName);
            var name = NestedName(model, byName);
            var fullName = model.Package.Length == 0 ? name : $"{model.Package}.{name}";
            var (typeParameters, baseList) = BaseOf(model);
            var header = Header(TypeModifiers(model), model.Kind, fullName + typeParameters, baseList);
            result.Add(new JavaApiType(
                model.Package,
                name,
                fullName,
                model.Kind,
                header,
                baseList,
                null,
                model.Deprecated,
                IsInternal(model.Package, exportedPackages),
                Members(model).ToList()));
        }

        return result;
    }

    private static string NestedName(ClassFileModel model, Dictionary<string, ClassFileModel> byName)
    {
        var parts = new List<string> { model.SimpleName };
        var outer = model.OuterName;
        for (var depth = 0; outer is not null && depth < 16; depth++)
        {
            if (!byName.TryGetValue(outer, out var enclosing))
            {
                break;
            }

            parts.Insert(0, enclosing.SimpleName);
            outer = enclosing.OuterName;
        }

        return string.Join('.', parts);
    }

    private static (string TypeParameters, string? BaseList) BaseOf(ClassFileModel model)
    {
        var parsed = model.Signature is null ? null : JvmDescriptors.ParseClassSignature(model.Signature);
        var bases = new List<string>();
        if (parsed is not null)
        {
            if (parsed.SuperClass is { } super && super is not ("Object" or "Record") && !super.StartsWith("Enum<", StringComparison.Ordinal))
            {
                bases.Add(super);
            }

            bases.AddRange(parsed.Interfaces.Where(i => i != "Annotation"));
            return (parsed.TypeParameters, bases.Count == 0 ? null : string.Join(", ", bases));
        }

        if (model.SuperName is { } superName && !ImplicitSupers.Contains(superName))
        {
            bases.Add(JvmDescriptors.SimpleName(superName));
        }

        bases.AddRange(model.Interfaces.Where(i => !ImplicitSupers.Contains(i)).Select(JvmDescriptors.SimpleName));
        return (string.Empty, bases.Count == 0 ? null : string.Join(", ", bases));
    }

    private static IEnumerable<JavaApiMember> Members(ClassFileModel model)
    {
        var isInterface = model.Kind is "interface" or "annotation";
        foreach (var component in model.RecordComponents)
        {
            yield return new JavaApiMember(Component, component[(component.LastIndexOf(' ') + 1)..], component, null, false);
        }

        foreach (var field in model.Fields)
        {
            if ((field.Flags & AccessFlags.Enum) != 0)
            {
                yield return new JavaApiMember(Constant, field.Name, field.Name, null, true);
                continue;
            }

            if (!IsVisible(field.Flags, isInterface) || model.Kind == "record" && (field.Flags & AccessFlags.Static) == 0)
            {
                continue;
            }

            var type = (field.Signature is null ? null : JvmDescriptors.ParseFieldSignature(field.Signature)) ?? JvmDescriptors.TypeName(field.Descriptor);
            var value = field.ConstantValue is null ? string.Empty : " = " + field.ConstantValue;
            var signature = $"{Deprecation(field.Deprecated)}{MemberModifiers(field.Flags, isInterface, isField: true)}{type} {field.Name}{value}";
            yield return new JavaApiMember(Field, field.Name, signature, null, (field.Flags & AccessFlags.Static) != 0);
        }

        foreach (var method in model.Methods)
        {
            if (!IsVisible(method.Flags, isInterface))
            {
                continue;
            }

            var isConstructor = method.Name == "<init>";
            var name = isConstructor ? model.SimpleName : method.Name;
            var parsed = method.Signature is null ? null : JvmDescriptors.ParseMethodSignature(method.Signature);
            var (descriptorParameters, descriptorReturn) = JvmDescriptors.ParseMethod(method.Descriptor);
            var parameters = parsed?.Parameters ?? descriptorParameters;
            var names = method.ParameterNames is { } known && known.Count == parameters.Count
                ? known
                : Enumerable.Range(0, parameters.Count).Select(i => "arg" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
            var shownParameters = parameters.Select((type, i) =>
                i == parameters.Count - 1 && (method.Flags & AccessFlags.VarArgs) != 0 && type.EndsWith("[]", StringComparison.Ordinal)
                    ? $"{type[..^2]}... {names[i]}"
                    : $"{type} {names[i]}");
            var throws = parsed is { Throws.Count: > 0 }
                ? parsed.Throws
                : method.Exceptions.Select(JvmDescriptors.SimpleName).ToList();
            var typeParameters = parsed is { TypeParameters.Length: > 0 } ? parsed.TypeParameters + " " : string.Empty;
            var returns = isConstructor ? string.Empty : (parsed?.Return ?? descriptorReturn) + " ";
            var signature = $"{Deprecation(method.Deprecated)}{MemberModifiers(method.Flags, isInterface, isField: false)}{typeParameters}{returns}{name}({string.Join(", ", shownParameters)})"
                + (throws.Count == 0 ? string.Empty : " throws " + string.Join(", ", throws));
            yield return new JavaApiMember(isConstructor ? Constructor : Method, name, signature, null, (method.Flags & AccessFlags.Static) != 0);
        }
    }

    private static bool IsVisible(int flags, bool isInterface) =>
        (flags & (AccessFlags.Public | AccessFlags.Protected)) != 0 || (isInterface && (flags & AccessFlags.Private) == 0);

    private static string TypeModifiers(ClassFileModel model)
    {
        var words = new List<string>();
        words.Add((model.Flags & AccessFlags.Protected) != 0 ? "protected" : "public");
        if ((model.Flags & AccessFlags.Static) != 0 && model.OuterName is not null && model.Kind == "class")
        {
            words.Add("static");
        }

        if ((model.Flags & AccessFlags.Abstract) != 0 && model.Kind == "class")
        {
            words.Add("abstract");
        }

        if (model.Permitted.Count > 0)
        {
            words.Add("sealed");
        }
        else if ((model.Flags & AccessFlags.Final) != 0 && model.Kind == "class")
        {
            words.Add("final");
        }

        return string.Join(' ', words);
    }

    private static string MemberModifiers(int flags, bool isInterface, bool isField)
    {
        var words = new List<string>();
        if (!isInterface)
        {
            words.Add((flags & AccessFlags.Protected) != 0 ? "protected" : "public");
        }

        if ((flags & AccessFlags.Static) != 0 && !(isInterface && isField))
        {
            words.Add("static");
        }

        if (!isInterface && !isField && (flags & AccessFlags.Abstract) != 0)
        {
            words.Add("abstract");
        }

        if (isInterface && !isField && (flags & (AccessFlags.Abstract | AccessFlags.Static)) == 0)
        {
            words.Add("default");
        }

        if (!isInterface && (flags & AccessFlags.Final) != 0)
        {
            words.Add("final");
        }

        return words.Count == 0 ? string.Empty : string.Join(' ', words) + " ";
    }

    private static string Deprecation(bool deprecated) => deprecated ? "@Deprecated " : string.Empty;
}
