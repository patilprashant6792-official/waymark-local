using System.Text;

namespace Waymark.Tests.MavenPackages;

/// <summary>
/// Writes small, valid class files (JVMS chapter 4) for the reader's tests, so no JDK is needed to make fixtures: a constant pool, the class,
/// its fields and methods and the attributes the reader looks at.
/// </summary>
internal sealed class ClassFileBuilder
{
    public const int Public = 0x0001;
    public const int Private = 0x0002;
    public const int Protected = 0x0004;
    public const int Static = 0x0008;
    public const int Final = 0x0010;
    public const int Super = 0x0020;
    public const int Bridge = 0x0040;
    public const int VarArgs = 0x0080;
    public const int Interface = 0x0200;
    public const int Abstract = 0x0400;
    public const int Synthetic = 0x1000;
    public const int Annotation = 0x2000;
    public const int EnumFlag = 0x4000;
    public const int Module = 0x8000;

    private readonly List<byte[]> _pool = [];
    private readonly Dictionary<string, int> _utf8 = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _classes = new(StringComparer.Ordinal);
    private readonly List<byte[]> _fields = [];
    private readonly List<byte[]> _methods = [];
    private readonly List<byte[]> _attributes = [];
    private readonly List<string> _interfaces = [];
    private readonly int _flags;
    private readonly string _name;
    private readonly string? _super;

    public ClassFileBuilder(string internalName, int flags = Public | Super, string? superName = "java/lang/Object")
    {
        _name = internalName;
        _flags = flags;
        _super = superName;
    }

    public int Utf8(string text)
    {
        if (_utf8.TryGetValue(text, out var index))
        {
            return index;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        index = Add([1, .. U2(bytes.Length), .. bytes]);
        _utf8[text] = index;
        return index;
    }

    public int Class(string internalName)
    {
        if (_classes.TryGetValue(internalName, out var index))
        {
            return index;
        }

        var name = Utf8(internalName);
        index = Add([7, .. U2(name)]);
        _classes[internalName] = index;
        return index;
    }

    public int Integer(int value) => Add([3, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    public int Long(long value)
    {
        var index = Add([5, .. BitConverter.GetBytes(value).Reverse()]);
        _pool.Add([]);
        return index;
    }

    public int String(string text)
    {
        var utf8 = Utf8(text);
        return Add([8, .. U2(utf8)]);
    }

    public ClassFileBuilder Implements(string internalName)
    {
        _interfaces.Add(internalName);
        return this;
    }

    public ClassFileBuilder Field(string name, string descriptor, int flags, params byte[][] attributes)
    {
        _fields.Add(Member(flags, name, descriptor, attributes));
        return this;
    }

    public ClassFileBuilder Method(string name, string descriptor, int flags, params byte[][] attributes)
    {
        _methods.Add(Member(flags, name, descriptor, attributes));
        return this;
    }

    public ClassFileBuilder Attribute(byte[] attribute)
    {
        _attributes.Add(attribute);
        return this;
    }

    // ---- attributes ----

    public byte[] Signature(string signature) => Attr("Signature", U2(Utf8(signature)));

    public byte[] Deprecated() => Attr("Deprecated", []);

    public byte[] ConstantValue(int poolIndex) => Attr("ConstantValue", U2(poolIndex));

    public byte[] MethodParameters(params string[] names) =>
        Attr("MethodParameters", [(byte)names.Length, .. names.SelectMany(n => (byte[])[.. U2(Utf8(n)), 0, 0])]);

    public byte[] Exceptions(params string[] internalNames) =>
        Attr("Exceptions", [.. U2(internalNames.Length), .. internalNames.SelectMany(n => U2(Class(n)))]);

    /// <summary>A Code attribute with one return instruction and a LocalVariableTable naming the slots.</summary>
    public byte[] CodeWithLocals(params (int Slot, string Name, string Descriptor)[] locals)
    {
        byte[] table = [.. U2(locals.Length), .. locals.SelectMany(l => (byte[])[.. U2(0), .. U2(1), .. U2(Utf8(l.Name)), .. U2(Utf8(l.Descriptor)), .. U2(l.Slot)])];
        var localTable = Attr("LocalVariableTable", table);
        byte[] body = [.. U2(1), .. U2(8), .. U4(1), 0xB1, .. U2(0), .. U2(1), .. localTable];
        return Attr("Code", body);
    }

    public byte[] InnerClasses(params (string Inner, string? Outer, string? InnerName, int Flags)[] entries) =>
        Attr("InnerClasses", [
            .. U2(entries.Length),
            .. entries.SelectMany(e => (byte[])[.. U2(Class(e.Inner)), .. U2(e.Outer is null ? 0 : Class(e.Outer)), .. U2(e.InnerName is null ? 0 : Utf8(e.InnerName)), .. U2(e.Flags)]),
        ]);

    public byte[] EnclosingMethod(string outer) => Attr("EnclosingMethod", [.. U2(Class(outer)), .. U2(0)]);

    public byte[] PermittedSubclasses(params string[] internalNames) =>
        Attr("PermittedSubclasses", [.. U2(internalNames.Length), .. internalNames.SelectMany(n => U2(Class(n)))]);

    public byte[] Record(params (string Name, string Descriptor, string? Signature)[] components) =>
        Attr("Record", [
            .. U2(components.Length),
            .. components.SelectMany(c => (byte[])[
                .. U2(Utf8(c.Name)), .. U2(Utf8(c.Descriptor)),
                .. (c.Signature is null ? U2(0) : [.. U2(1), .. Signature(c.Signature)])]),
        ]);

    /// <summary>Annotations without values, plus one with a nested array value so the reader must walk element values.</summary>
    public byte[] Annotations(params string[] typeDescriptors)
    {
        var list = new List<byte>(U2(typeDescriptors.Length));
        foreach (var descriptor in typeDescriptors)
        {
            list.AddRange(U2(Utf8(descriptor)));
            list.AddRange(U2(1));
            list.AddRange(U2(Utf8("value")));
            list.Add((byte)'[');
            list.AddRange(U2(2));
            list.Add((byte)'I');
            list.AddRange(U2(Integer(1)));
            list.Add((byte)'s');
            list.AddRange(U2(Utf8("x")));
        }

        return Attr("RuntimeVisibleAnnotations", [.. list]);
    }

    public byte[] Unknown(string name, int length) => Attr(name, new byte[length]);

    public byte[] Build(int magic = unchecked((int)0xCAFEBABE))
    {
        var thisClass = Class(_name);
        var superClass = _super is null ? 0 : Class(_super);
        var interfaces = _interfaces.Select(Class).ToList();
        var output = new List<byte>();
        output.AddRange(U4(magic));
        output.AddRange(U2(0));
        output.AddRange(U2(65));
        output.AddRange(U2(_pool.Count + 1));
        foreach (var entry in _pool)
        {
            output.AddRange(entry);
        }

        output.AddRange(U2(_flags));
        output.AddRange(U2(thisClass));
        output.AddRange(U2(superClass));
        output.AddRange(U2(interfaces.Count));
        foreach (var index in interfaces)
        {
            output.AddRange(U2(index));
        }

        output.AddRange(U2(_fields.Count));
        _fields.ForEach(output.AddRange);
        output.AddRange(U2(_methods.Count));
        _methods.ForEach(output.AddRange);
        output.AddRange(U2(_attributes.Count));
        _attributes.ForEach(output.AddRange);
        return [.. output];
    }

    private int Add(byte[] entry)
    {
        _pool.Add(entry);
        return _pool.Count;
    }

    private byte[] Member(int flags, string name, string descriptor, byte[][] attributes) =>
        [.. U2(flags), .. U2(Utf8(name)), .. U2(Utf8(descriptor)), .. U2(attributes.Length), .. attributes.SelectMany(a => a)];

    private byte[] Attr(string name, byte[] body) => [.. U2(Utf8(name)), .. U4(body.Length), .. body];

    private static byte[] U2(int value) => [(byte)(value >> 8), (byte)value];

    private static byte[] U4(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
}
