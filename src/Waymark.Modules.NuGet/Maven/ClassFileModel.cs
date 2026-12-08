namespace Waymark.Modules.NuGet.Maven;

/// <summary>What Waymark keeps of one class file: names, kind, access flags, generic signatures and the members, never the code.</summary>
/// <param name="InternalName"><c>org/x/Outer$Inner</c>.</param>
/// <param name="Package">The dotted package, empty for the default package.</param>
/// <param name="SimpleName">The class's own name (<c>Inner</c>).</param>
/// <param name="OuterName">The internal name of the enclosing class of a member class; null for a top-level class.</param>
/// <param name="Kind"><c>class</c>, <c>interface</c>, <c>enum</c>, <c>record</c> or <c>annotation</c>.</param>
/// <param name="Flags">The access flags; for a member class those of its InnerClasses entry, which keep protected, private and static.</param>
/// <param name="Annotations">The internal names of the runtime-visible annotation types, such as <c>kotlin/Metadata</c>.</param>
internal sealed record ClassFileModel(
    string InternalName,
    string Package,
    string SimpleName,
    string? OuterName,
    string Kind,
    int Flags,
    string? Signature,
    string? SuperName,
    IReadOnlyList<string> Interfaces,
    IReadOnlyList<string> Permitted,
    IReadOnlyList<ClassField> Fields,
    IReadOnlyList<ClassMethod> Methods,
    IReadOnlyList<string> RecordComponents,
    IReadOnlyList<string> Annotations,
    bool Deprecated);

/// <param name="ConstantValue">The value of a constant field, as Java would write it; null when it has none.</param>
internal sealed record ClassField(string Name, string Descriptor, string? Signature, int Flags, string? ConstantValue, bool Deprecated);

/// <param name="ParameterNames">From MethodParameters, else from the debug table of local variables; null when the class file has neither.</param>
/// <param name="Exceptions">The internal names the method declares it throws.</param>
internal sealed record ClassMethod(
    string Name,
    string Descriptor,
    string? Signature,
    int Flags,
    IReadOnlyList<string>? ParameterNames,
    IReadOnlyList<string> Exceptions,
    bool Deprecated);

/// <summary>The access flags of the class file format (JVMS 4.1, 4.5, 4.6).</summary>
internal static class AccessFlags
{
    public const int Public = 0x0001;
    public const int Private = 0x0002;
    public const int Protected = 0x0004;
    public const int Static = 0x0008;
    public const int Final = 0x0010;
    public const int Bridge = 0x0040;
    public const int VarArgs = 0x0080;
    public const int Interface = 0x0200;
    public const int Abstract = 0x0400;
    public const int Synthetic = 0x1000;
    public const int Annotation = 0x2000;
    public const int Enum = 0x4000;
    public const int Module = 0x8000;
}
