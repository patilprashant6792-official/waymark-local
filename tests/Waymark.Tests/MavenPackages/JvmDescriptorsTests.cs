using Waymark.Modules.NuGet.Maven;

namespace Waymark.Tests.MavenPackages;

/// <summary>Descriptors and generic signatures written as Java; a malformed signature gives null so the caller falls back.</summary>
public sealed class JvmDescriptorsTests
{
    [Theory]
    [InlineData("I", "int")]
    [InlineData("Z", "boolean")]
    [InlineData("J", "long")]
    [InlineData("Ljava/lang/String;", "String")]
    [InlineData("[Ljava/lang/String;", "String[]")]
    [InlineData("[[I", "int[][]")]
    [InlineData("Ljava/util/Map$Entry;", "Map.Entry")]
    [InlineData("Lbroken", "Lbroken")]
    public void TypeNames(string descriptor, string expected) => Assert.Equal(expected, JvmDescriptors.TypeName(descriptor));

    [Fact]
    public void MethodDescriptors()
    {
        var (parameters, result) = JvmDescriptors.ParseMethod("(IJ[Ljava/lang/String;Ljava/util/List;)V");

        Assert.Equal(["int", "long", "String[]", "List"], parameters);
        Assert.Equal("void", result);
        Assert.Equal("(broken", JvmDescriptors.ParseMethod("(broken").Return);
        Assert.Equal([1, 2, 1], JvmDescriptors.ParameterSlots("(IJLjava/lang/Object;)V"));
    }

    [Fact]
    public void AClassSignatureWithBoundsAndInterfaces()
    {
        var parsed = JvmDescriptors.ParseClassSignature("<T::Ljava/lang/Comparable<TT;>;U:Ljava/lang/Number;>Lorg/x/Base<TT;>;Ljava/lang/Iterable<TU;>;")!;

        Assert.Equal("<T extends Comparable<T>, U extends Number>", parsed.TypeParameters);
        Assert.Equal("Base<T>", parsed.SuperClass);
        Assert.Equal(["Iterable<U>"], parsed.Interfaces);
    }

    [Fact]
    public void AMethodSignatureWithWildcardsArraysAndThrows()
    {
        var parsed = JvmDescriptors.ParseMethodSignature("<E:Ljava/lang/Exception;>(Ljava/util/List<+Ljava/lang/Number;>;Ljava/util/Map<-Ljava/lang/String;*>;[TE;)V^TE;^Ljava/io/IOException;")!;

        Assert.Equal("<E extends Exception>", parsed.TypeParameters);
        Assert.Equal(["List<? extends Number>", "Map<? super String, ?>", "E[]"], parsed.Parameters);
        Assert.Equal("void", parsed.Return);
        Assert.Equal(["E", "IOException"], parsed.Throws);
    }

    [Fact]
    public void InnerTypesOfAGenericOuter() =>
        Assert.Equal("Outer<String>.Inner<Integer>", JvmDescriptors.ParseFieldSignature("Lorg/x/Outer<Ljava/lang/String;>.Inner<Ljava/lang/Integer;>;"));

    [Theory]
    [InlineData("<T")]
    [InlineData("Ljava/util/List<")]
    [InlineData("Q")]
    [InlineData("")]
    public void MalformedSignaturesGiveNull(string signature)
    {
        Assert.Null(JvmDescriptors.ParseFieldSignature(signature));
        Assert.Null(JvmDescriptors.ParseClassSignature(signature + "("));
        Assert.Null(JvmDescriptors.ParseMethodSignature(signature));
    }

    [Fact]
    public void DeepNestingIsRefused()
    {
        var deep = string.Concat(Enumerable.Repeat("Ljava/util/List<", 50)) + "Ljava/lang/String;" + string.Concat(Enumerable.Repeat(">;", 50));

        Assert.Null(JvmDescriptors.ParseFieldSignature(deep));
    }

    [Theory]
    [InlineData("org/x/Outer$Inner", "Outer.Inner")]
    [InlineData("java/lang/String", "String")]
    [InlineData("Top", "Top")]
    public void SimpleNames(string internalName, string expected) => Assert.Equal(expected, JvmDescriptors.SimpleName(internalName));
}
