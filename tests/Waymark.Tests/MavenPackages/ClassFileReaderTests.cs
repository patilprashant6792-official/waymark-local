using Waymark.Modules.NuGet.Maven;
using static Waymark.Tests.MavenPackages.ClassFileBuilder;

namespace Waymark.Tests.MavenPackages;

/// <summary>The class-file reader on files written by <see cref="ClassFileBuilder"/>: each declaration form, and malformed files that must give null.</summary>
public sealed class ClassFileReaderTests
{
    [Fact]
    public void APlainClassWithMembers()
    {
        var b = new ClassFileBuilder("org/x/Greeter");
        b.Field("name", "Ljava/lang/String;", Public)
            .Field("hidden", "I", Private)
            .Method("<init>", "(Ljava/lang/String;)V", Public, b.MethodParameters("name"))
            .Method("greet", "(I[Ljava/lang/String;)Ljava/util/List;", Public | VarArgs, b.MethodParameters("times", "names"), b.Exceptions("java/io/IOException"))
            .Method("<clinit>", "()V", Static);

        var model = ClassFileReader.Read(b.Build())!;

        Assert.Equal(("org/x/Greeter", "org.x", "Greeter", "class", "java/lang/Object"), (model.InternalName, model.Package, model.SimpleName, model.Kind, model.SuperName));
        Assert.Equal(["name", "hidden"], model.Fields.Select(f => f.Name));
        Assert.Equal(["<init>", "greet"], model.Methods.Select(m => m.Name));
        Assert.Equal(["times", "names"], model.Methods[1].ParameterNames!);
        Assert.Equal(["java/io/IOException"], model.Methods[1].Exceptions);
        Assert.Null(model.OuterName);
    }

    [Fact]
    public void ARecordWithComponentsAndAGenericSignature()
    {
        var b = new ClassFileBuilder("org/x/Pair", Public | Final | Super, "java/lang/Record");
        b.Attribute(b.Signature("<A:Ljava/lang/Object;B:Ljava/lang/Object;>Ljava/lang/Record;"))
            .Attribute(b.Record(("left", "Ljava/lang/Object;", "TA;"), ("right", "Ljava/lang/Object;", "TB;")));

        var model = ClassFileReader.Read(b.Build())!;

        Assert.Equal("record", model.Kind);
        Assert.Equal(["A left", "B right"], model.RecordComponents);
        Assert.StartsWith("<A:", model.Signature, StringComparison.Ordinal);
    }

    [Fact]
    public void ASealedInterfaceListsItsPermittedTypes()
    {
        var b = new ClassFileBuilder("org/x/Shape", Public | Interface | Abstract);
        b.Attribute(b.PermittedSubclasses("org/x/Circle", "org/x/Square"));

        var model = ClassFileReader.Read(b.Build())!;

        Assert.Equal("interface", model.Kind);
        Assert.Equal(["org/x/Circle", "org/x/Square"], model.Permitted);
    }

    [Fact]
    public void AMemberClassTakesItsFlagsAndOuterFromInnerClasses()
    {
        var b = new ClassFileBuilder("org/x/Outer$Inner");
        b.Attribute(b.InnerClasses(("org/x/Outer$Inner", "org/x/Outer", "Inner", Protected | Static)));

        var model = ClassFileReader.Read(b.Build())!;

        Assert.Equal(("Inner", "org/x/Outer"), (model.SimpleName, model.OuterName));
        Assert.NotEqual(0, model.Flags & Protected);
        Assert.NotEqual(0, model.Flags & Static);
        Assert.Equal(0, model.Flags & Public);
    }

    [Fact]
    public void AnEnumAnAnnotationAndConstants()
    {
        var e = new ClassFileBuilder("org/x/Color", Public | Final | Super | EnumFlag, "java/lang/Enum");
        e.Field("RED", "Lorg/x/Color;", Public | Static | Final | EnumFlag).Field("GREEN", "Lorg/x/Color;", Public | Static | Final | EnumFlag);
        var a = new ClassFileBuilder("org/x/Marker", Public | Interface | Abstract | Annotation);
        var c = new ClassFileBuilder("org/x/Limits");
        c.Field("MAX", "I", Public | Static | Final, c.ConstantValue(c.Integer(42)))
            .Field("NAME", "Ljava/lang/String;", Public | Static | Final, c.ConstantValue(c.String("waymark")))
            .Field("BIG", "J", Public | Static | Final, c.ConstantValue(c.Long(7)));

        Assert.Equal("enum", ClassFileReader.Read(e.Build())!.Kind);
        Assert.Equal("annotation", ClassFileReader.Read(a.Build())!.Kind);
        var limits = ClassFileReader.Read(c.Build())!;
        Assert.Equal(["42", "\"waymark\"", "7L"], limits.Fields.Select(f => f.ConstantValue));
    }

    [Fact]
    public void DeprecationFromTheAttributeOrTheAnnotation()
    {
        var b = new ClassFileBuilder("org/x/Old");
        b.Attribute(b.Annotations("Ljava/lang/Deprecated;", "Lkotlin/Metadata;"))
            .Method("run", "()V", Public, b.Deprecated())
            .Field("f", "I", Public, b.Annotations("Ljava/lang/Deprecated;"));

        var model = ClassFileReader.Read(b.Build())!;

        Assert.True(model.Deprecated);
        Assert.Contains("kotlin/Metadata", model.Annotations);
        Assert.True(model.Methods.Single().Deprecated);
        Assert.True(model.Fields.Single().Deprecated);
    }

    [Fact]
    public void ParameterNamesFallBackToTheLocalVariableTable()
    {
        var b = new ClassFileBuilder("org/x/Calc");
        b.Method("add", "(JI)J", Public, b.CodeWithLocals((0, "this", "Lorg/x/Calc;"), (1, "big", "J"), (3, "small", "I")))
            .Method("twice", "(I)I", Public | Static, b.CodeWithLocals((0, "value", "I")))
            .Method("bare", "(I)V", Public);

        var methods = ClassFileReader.Read(b.Build())!.Methods;

        Assert.Equal(["big", "small"], methods[0].ParameterNames!);
        Assert.Equal(["value"], methods[1].ParameterNames!);
        Assert.Null(methods[2].ParameterNames);
    }

    [Fact]
    public void SyntheticAndBridgeMembersAreLeftOut()
    {
        var b = new ClassFileBuilder("org/x/Box");
        b.Field("this$0", "Lorg/x/Outer;", Synthetic)
            .Method("get", "()Ljava/lang/Object;", Public | Bridge | Synthetic)
            .Method("lambda$run$0", "()V", Private | Static | Synthetic)
            .Method("get", "()Ljava/lang/String;", Public);

        var model = ClassFileReader.Read(b.Build())!;

        Assert.Empty(model.Fields);
        Assert.Equal("()Ljava/lang/String;", Assert.Single(model.Methods).Descriptor);
    }

    [Fact]
    public void UnknownAttributesAreSkippedByLength()
    {
        var b = new ClassFileBuilder("org/x/A");
        b.Attribute(b.Unknown("SourceFile", 2)).Attribute(b.Unknown("Whatever", 300)).Method("m", "()V", Public, b.Unknown("StackMapTable", 17));

        Assert.Single(ClassFileReader.Read(b.Build())!.Methods);
    }

    [Fact]
    public void AnonymousLocalSyntheticAndModuleClassesGiveNull()
    {
        var anonymous = new ClassFileBuilder("org/x/Outer$1");
        anonymous.Attribute(anonymous.InnerClasses(("org/x/Outer$1", null, null, 0)));
        var local = new ClassFileBuilder("org/x/Outer$1Local");
        local.Attribute(local.EnclosingMethod("org/x/Outer"));
        var synthetic = new ClassFileBuilder("org/x/Gen", Public | Synthetic);
        var module = new ClassFileBuilder("module-info", Module, null);
        var packageInfo = new ClassFileBuilder("org/x/package-info", Interface | Abstract | Synthetic);

        Assert.Null(ClassFileReader.Read(anonymous.Build()));
        Assert.Null(ClassFileReader.Read(local.Build()));
        Assert.Null(ClassFileReader.Read(synthetic.Build()));
        Assert.Null(ClassFileReader.Read(module.Build()));
        Assert.Null(ClassFileReader.Read(packageInfo.Build()));
    }

    [Fact]
    public void EveryTruncationGivesNullAndNeverThrows()
    {
        var b = new ClassFileBuilder("org/x/Full");
        b.Attribute(b.Signature("<T:Ljava/lang/Object;>Ljava/lang/Object;"))
            .Field("f", "I", Public, b.ConstantValue(b.Integer(1)))
            .Method("m", "(I)V", Public, b.MethodParameters("a"), b.CodeWithLocals((1, "a", "I")))
            .Attribute(b.Annotations("Lorg/x/Ann;"));
        var bytes = b.Build();

        for (var length = 0; length < bytes.Length; length += 10)
        {
            Assert.Null(ClassFileReader.Read(bytes.AsSpan(0, length)));
        }

        Assert.NotNull(ClassFileReader.Read(bytes));
    }

    [Fact]
    public void AWrongMagicOrABadPoolIndexGivesNull()
    {
        var good = new ClassFileBuilder("org/x/A").Build();
        var wrongMagic = new ClassFileBuilder("org/x/A").Build(magic: 0x12345678);
        var badIndex = (byte[])good.Clone();

        // this_class sits right after the access flags, at the end of the constant pool; point it past the pool.
        var thisClassOffset = good.Length - 2 * 5 - 2;
        badIndex[thisClassOffset] = 0x7F;
        badIndex[thisClassOffset + 1] = 0x7F;

        Assert.Null(ClassFileReader.Read(wrongMagic));
        Assert.Null(ClassFileReader.Read(badIndex));
        Assert.Null(ClassFileReader.Read(new byte[ClassFileReader.MaxClassBytes + 1]));
    }

    [Theory]
    [InlineData(new byte[] { 0x41, 0x42 }, "AB")]
    [InlineData(new byte[] { 0xC0, 0x80 }, "\0")]
    [InlineData(new byte[] { 0xC3, 0xA9 }, "\u00e9")]
    [InlineData(new byte[] { 0xE2, 0x82, 0xAC }, "\u20ac")]
    public void ModifiedUtf8(byte[] bytes, string expected) => Assert.Equal(expected, ClassFileReader.DecodeModifiedUtf8(bytes));

    [Theory]
    [InlineData(new byte[] { 0x00 })]
    [InlineData(new byte[] { 0xC3 })]
    [InlineData(new byte[] { 0xFF, 0x80 })]
    public void BadModifiedUtf8IsNull(byte[] bytes) => Assert.Null(ClassFileReader.DecodeModifiedUtf8(bytes));
}
