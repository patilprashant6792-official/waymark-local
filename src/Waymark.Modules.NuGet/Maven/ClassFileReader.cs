using System.Text;

namespace Waymark.Modules.NuGet.Maven;

/// <summary>
/// Reads the declarations of one class file (JVMS chapter 4) without loading or running it. Every read is bounds-checked: a truncated or malformed
/// file gives null, never an exception. Synthetic, local and anonymous classes and module-info and package-info give null too; synthetic and bridge
/// members are left out. Only the attributes that describe the API are read; every other attribute is skipped by its length.
/// </summary>
internal static partial class ClassFileReader
{
    public const int MaxClassBytes = 5_000_000;
    private const int MaxAnnotationDepth = 16;

    public static ClassFileModel? Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxClassBytes)
        {
            return null;
        }

        try
        {
            return ReadChecked(bytes);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static ClassFileModel? ReadChecked(ReadOnlySpan<byte> bytes)
    {
        var c = new Cursor(bytes);
        if (!c.TryU4(out var magic) || magic != 0xCAFEBABE || !c.TrySkip(4) || !c.TryU2(out var poolCount) || poolCount == 0)
        {
            return null;
        }

        var pool = new Pool(poolCount);
        for (var i = 1; i < poolCount; i++)
        {
            if (!c.TryU1(out var tag) || !pool.ReadEntry(ref c, i, tag, out var wide))
            {
                return null;
            }

            if (wide)
            {
                i++;
            }
        }

        if (!c.TryU2(out var flags) || !c.TryU2(out var thisIndex) || !c.TryU2(out var superIndex) || !c.TryU2(out var interfaceCount))
        {
            return null;
        }

        var internalName = pool.ClassName(thisIndex);
        if (internalName is null || (flags & (AccessFlags.Synthetic | AccessFlags.Module)) != 0
            || internalName.EndsWith("module-info", StringComparison.Ordinal) || internalName.EndsWith("package-info", StringComparison.Ordinal))
        {
            return null;
        }

        var interfaces = new List<string>();
        for (var i = 0; i < interfaceCount; i++)
        {
            if (!c.TryU2(out var index) || pool.ClassName(index) is not { } name)
            {
                return null;
            }

            interfaces.Add(name);
        }

        var fields = ReadFields(ref c, pool);
        var methods = fields is null ? null : ReadMethods(ref c, pool);
        if (fields is null || methods is null || !c.TryU2(out var attributeCount))
        {
            return null;
        }

        string? signature = null;
        string? outerName = null;
        var simpleName = internalName[(internalName.LastIndexOf('/') + 1)..];
        var memberFlags = flags;
        var permitted = new List<string>();
        var components = new List<string>();
        var annotations = new List<string>();
        var deprecated = false;
        var isRecord = false;
        for (var a = 0; a < attributeCount; a++)
        {
            if (!c.TryU2(out var nameIndex) || !c.TryU4(out var length) || !c.TrySlice(length, out var body))
            {
                return null;
            }

            var attribute = new Cursor(body);
            switch (pool.Utf8(nameIndex))
            {
                case "Signature":
                    signature = attribute.TryU2(out var s) ? pool.Utf8(s) : null;
                    break;
                case "EnclosingMethod":
                    return null;
                case "InnerClasses":
                    if (!ReadInnerClasses(ref attribute, pool, thisIndex, ref simpleName, ref outerName, ref memberFlags))
                    {
                        return null;
                    }

                    break;
                case "PermittedSubclasses":
                    if (!attribute.TryU2(out var count))
                    {
                        return null;
                    }

                    for (var i = 0; i < count; i++)
                    {
                        if (!attribute.TryU2(out var p) || pool.ClassName(p) is not { } permittedName)
                        {
                            return null;
                        }

                        permitted.Add(permittedName);
                    }

                    break;
                case "Record":
                    isRecord = true;
                    if (!ReadRecord(ref attribute, pool, components))
                    {
                        return null;
                    }

                    break;
                case "Deprecated":
                    deprecated = true;
                    break;
                case "RuntimeVisibleAnnotations":
                    if (!ReadAnnotationTypes(ref attribute, pool, annotations))
                    {
                        return null;
                    }

                    break;
            }
        }

        if (simpleName.Length == 0)
        {
            // An anonymous class has no inner name.
            return null;
        }

        deprecated |= annotations.Contains("java/lang/Deprecated", StringComparer.Ordinal);
        var slash = internalName.LastIndexOf('/');
        var package = slash < 0 ? string.Empty : internalName[..slash].Replace('/', '.');
        var kind = (flags & AccessFlags.Annotation) != 0 ? "annotation"
            : (flags & AccessFlags.Interface) != 0 ? "interface"
            : (flags & AccessFlags.Enum) != 0 ? "enum"
            : isRecord ? "record"
            : "class";
        return new ClassFileModel(
            internalName,
            package,
            simpleName,
            outerName,
            kind,
            memberFlags,
            signature,
            pool.ClassName(superIndex),
            interfaces,
            permitted,
            fields,
            methods,
            components,
            annotations,
            deprecated);
    }

    private static List<ClassField>? ReadFields(ref Cursor c, Pool pool)
    {
        if (!c.TryU2(out var count))
        {
            return null;
        }

        var fields = new List<ClassField>();
        for (var i = 0; i < count; i++)
        {
            if (!c.TryU2(out var flags) || !c.TryU2(out var nameIndex) || !c.TryU2(out var descriptorIndex) || !c.TryU2(out var attributeCount))
            {
                return null;
            }

            string? signature = null;
            string? constant = null;
            var deprecated = false;
            for (var a = 0; a < attributeCount; a++)
            {
                if (!c.TryU2(out var attributeName) || !c.TryU4(out var length) || !c.TrySlice(length, out var body))
                {
                    return null;
                }

                var attribute = new Cursor(body);
                switch (pool.Utf8(attributeName))
                {
                    case "Signature":
                        signature = attribute.TryU2(out var s) ? pool.Utf8(s) : null;
                        break;
                    case "ConstantValue":
                        constant = attribute.TryU2(out var v) ? pool.Constant(v) : null;
                        break;
                    case "Deprecated":
                        deprecated = true;
                        break;
                    case "RuntimeVisibleAnnotations":
                        var names = new List<string>();
                        deprecated |= ReadAnnotationTypes(ref attribute, pool, names) && names.Contains("java/lang/Deprecated", StringComparer.Ordinal);
                        break;
                }
            }

            var name = pool.Utf8(nameIndex);
            var descriptor = pool.Utf8(descriptorIndex);
            if (name is null || descriptor is null)
            {
                return null;
            }

            if ((flags & AccessFlags.Synthetic) == 0)
            {
                fields.Add(new ClassField(name, descriptor, signature, flags, constant, deprecated));
            }
        }

        return fields;
    }

    private static List<ClassMethod>? ReadMethods(ref Cursor c, Pool pool)
    {
        if (!c.TryU2(out var count))
        {
            return null;
        }

        var methods = new List<ClassMethod>();
        for (var i = 0; i < count; i++)
        {
            if (!c.TryU2(out var flags) || !c.TryU2(out var nameIndex) || !c.TryU2(out var descriptorIndex) || !c.TryU2(out var attributeCount))
            {
                return null;
            }

            var name = pool.Utf8(nameIndex);
            var descriptor = pool.Utf8(descriptorIndex);
            if (name is null || descriptor is null)
            {
                return null;
            }

            string? signature = null;
            List<string>? parameterNames = null;
            List<string>? localNames = null;
            var exceptions = new List<string>();
            var deprecated = false;
            for (var a = 0; a < attributeCount; a++)
            {
                if (!c.TryU2(out var attributeName) || !c.TryU4(out var length) || !c.TrySlice(length, out var body))
                {
                    return null;
                }

                var attribute = new Cursor(body);
                switch (pool.Utf8(attributeName))
                {
                    case "Signature":
                        signature = attribute.TryU2(out var s) ? pool.Utf8(s) : null;
                        break;
                    case "MethodParameters":
                        parameterNames = ReadMethodParameters(ref attribute, pool);
                        break;
                    case "Exceptions":
                        if (attribute.TryU2(out var exceptionCount))
                        {
                            for (var e = 0; e < exceptionCount && attribute.TryU2(out var ex); e++)
                            {
                                if (pool.ClassName(ex) is { } exception)
                                {
                                    exceptions.Add(exception);
                                }
                            }
                        }

                        break;
                    case "Code":
                        localNames = ReadLocalNames(ref attribute, pool, descriptor, (flags & AccessFlags.Static) != 0);
                        break;
                    case "Deprecated":
                        deprecated = true;
                        break;
                    case "RuntimeVisibleAnnotations":
                        var names = new List<string>();
                        deprecated |= ReadAnnotationTypes(ref attribute, pool, names) && names.Contains("java/lang/Deprecated", StringComparer.Ordinal);
                        break;
                }
            }

            if ((flags & (AccessFlags.Synthetic | AccessFlags.Bridge)) == 0 && name != "<clinit>")
            {
                methods.Add(new ClassMethod(name, descriptor, signature, flags, parameterNames ?? localNames, exceptions, deprecated));
            }
        }

        return methods;
    }

    private static List<string>? ReadMethodParameters(ref Cursor attribute, Pool pool)
    {
        if (!attribute.TryU1(out var count))
        {
            return null;
        }

        var names = new List<string>();
        for (var i = 0; i < count; i++)
        {
            if (!attribute.TryU2(out var nameIndex) || !attribute.TrySkip(2))
            {
                return null;
            }

            // A parameter without a name (index 0) makes the list unusable: fall back to the local variables or arg0, arg1.
            if (nameIndex == 0 || pool.Utf8(nameIndex) is not { } name)
            {
                return null;
            }

            names.Add(name);
        }

        return names;
    }

    /// <summary>The parameter names from LocalVariableTable inside Code: the entries that start at 0 in the parameters' slots.</summary>
    private static List<string>? ReadLocalNames(ref Cursor code, Pool pool, string descriptor, bool isStatic)
    {
        if (!code.TrySkip(4) || !code.TryU4(out var codeLength) || !code.TrySkip(codeLength) || !code.TryU2(out var handlers) || !code.TrySkip(handlers * 8)
            || !code.TryU2(out var attributeCount))
        {
            return null;
        }

        for (var a = 0; a < attributeCount; a++)
        {
            if (!code.TryU2(out var nameIndex) || !code.TryU4(out var length) || !code.TrySlice(length, out var body))
            {
                return null;
            }

            if (pool.Utf8(nameIndex) != "LocalVariableTable")
            {
                continue;
            }

            var table = new Cursor(body);
            if (!table.TryU2(out var entries))
            {
                return null;
            }

            var bySlot = new Dictionary<int, string>();
            for (var e = 0; e < entries; e++)
            {
                if (!table.TryU2(out var start) || !table.TrySkip(2) || !table.TryU2(out var localName) || !table.TrySkip(2) || !table.TryU2(out var slot))
                {
                    return null;
                }

                if (start == 0 && pool.Utf8(localName) is { } name)
                {
                    bySlot.TryAdd(slot, name);
                }
            }

            var names = new List<string>();
            var next = isStatic ? 0 : 1;
            foreach (var size in JvmDescriptors.ParameterSlots(descriptor))
            {
                if (!bySlot.TryGetValue(next, out var name))
                {
                    return null;
                }

                names.Add(name);
                next += size;
            }

            return names;
        }

        return null;
    }

    private static bool ReadInnerClasses(ref Cursor attribute, Pool pool, int thisIndex, ref string simpleName, ref string? outerName, ref int flags)
    {
        if (!attribute.TryU2(out var count))
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!attribute.TryU2(out var inner) || !attribute.TryU2(out var outer) || !attribute.TryU2(out var innerName) || !attribute.TryU2(out var innerFlags))
            {
                return false;
            }

            if (inner != thisIndex && pool.ClassName(inner) != pool.ClassName(thisIndex))
            {
                continue;
            }

            // No inner name: anonymous. No outer class: a local class. Neither is API.
            simpleName = innerName == 0 ? string.Empty : pool.Utf8(innerName) ?? string.Empty;
            if (outer == 0 && innerName != 0)
            {
                simpleName = string.Empty;
            }

            outerName = outer == 0 ? null : pool.ClassName(outer);
            flags = innerFlags | (flags & (AccessFlags.Annotation | AccessFlags.Enum | AccessFlags.Interface));
        }

        return true;
    }

    private static bool ReadRecord(ref Cursor attribute, Pool pool, List<string> components)
    {
        if (!attribute.TryU2(out var count))
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!attribute.TryU2(out var nameIndex) || !attribute.TryU2(out var descriptorIndex) || !attribute.TryU2(out var attributeCount))
            {
                return false;
            }

            string? signature = null;
            for (var a = 0; a < attributeCount; a++)
            {
                if (!attribute.TryU2(out var attributeName) || !attribute.TryU4(out var length) || !attribute.TrySlice(length, out var body))
                {
                    return false;
                }

                var inner = new Cursor(body);
                if (pool.Utf8(attributeName) == "Signature" && inner.TryU2(out var s))
                {
                    signature = pool.Utf8(s);
                }
            }

            var name = pool.Utf8(nameIndex);
            var descriptor = pool.Utf8(descriptorIndex);
            if (name is null || descriptor is null)
            {
                return false;
            }

            var type = signature is null ? null : JvmDescriptors.ParseFieldSignature(signature);
            components.Add($"{type ?? JvmDescriptors.TypeName(descriptor)} {name}");
        }

        return true;
    }
}
