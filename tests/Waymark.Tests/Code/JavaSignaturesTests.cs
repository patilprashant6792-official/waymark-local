using Waymark.Languages.Java;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

public sealed class JavaSignaturesTests
{
    [Fact]
    public void ModifiersKeepTheWrittenOrderAndSplitOffAnnotations() =>
        WithNode("class A { @Deprecated @Size(max = 3) protected static final int X = 1; }", "field_declaration", node =>
        {
            var (modifiers, attributes) = JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(node), false, null);
            Assert.Equal("protected static final", modifiers);
            Assert.Equal("Deprecated\nSize(max = 3)", attributes);
        });

    [Fact]
    public void ImplicitPublicIsAddedOnlyWithoutAWrittenVisibility()
    {
        Assert.Equal(("public static final", (string?)null), JavaSignatures.Modifiers(null, true, "static final"));
        WithNode("interface I { private void p() {} }", "method_declaration", node =>
            Assert.Equal("private", JavaSignatures.Modifiers(JavaSignatures.ModifiersOf(node), true, null).Modifiers));
        Assert.Equal(((string?)null, (string?)null), JavaSignatures.Modifiers(null, false, null));
    }

    [Fact]
    public void AMethodIsWrittenOnOneLine() =>
        WithNode("class A {\n  <T extends Comparable<? super T>> T max(\n      List<T> items,\n      int... rest) throws E { return null; }\n}", "method_declaration", node =>
            Assert.Equal("<T extends Comparable<? super T>> T max( List<T> items, int... rest) throws E", JavaSignatures.Method(node)));

    [Fact]
    public void AConstructorIsNamedAfterTheClass() =>
        WithNode("class Order { <T> Order(T seed) throws Bad {} }", "constructor_declaration", node =>
            Assert.Equal("<T> Order(T seed) throws Bad", JavaSignatures.Constructor(node, "Order")));

    [Fact]
    public void ACompactConstructorTakesTheRecordHeader() =>
        Assert.Equal("Point(int x, int y)", JavaSignatures.CompactConstructor("Point", "(int x, int y)"));

    [Fact]
    public void AFieldHasItsOwnDimensionsAndAShortLiteral() =>
        WithNode("class A { int b[] = {1}; }", "variable_declarator", node =>
        {
            Assert.Equal("int b[]", JavaSignatures.Field("int", node, withValue: true));
        });

    [Fact]
    public void AFieldValueIsShownForAShortLiteralOnly()
    {
        WithNode("class A { String s = \"hi\"; }", "variable_declarator", node =>
            Assert.Equal("String s = \"hi\"", JavaSignatures.Field("String", node, withValue: true)));
        WithNode("class A { String s = \"hi\"; }", "variable_declarator", node =>
            Assert.Equal("String s", JavaSignatures.Field("String", node, withValue: false)));
        WithNode("class A { String s = \"" + new string('x', 100) + "\"; }", "variable_declarator", node =>
            Assert.Equal("String s", JavaSignatures.Field("String", node, withValue: true)));
    }

    [Fact]
    public void AnEnumConstantKeepsItsArguments() =>
        WithNode("enum E { A(1, \"x\") }", "enum_constant", node => Assert.Equal("A(1, \"x\")", JavaSignatures.EnumConstant(node)));

    [Fact]
    public void AnAnnotationElementKeepsItsDefault() =>
        WithNode("@interface Size { int max() default 10; }", "annotation_type_element_declaration", node =>
            Assert.Equal("int max() default 10", JavaSignatures.AnnotationElement(node)));

    [Fact]
    public void ARecordAccessorIsTypeNameAndParentheses() =>
        Assert.Equal("List<String> tags()", JavaSignatures.RecordAccessor("List<String>", "tags"));

    [Fact]
    public void ParameterCountIgnoresAReceiverParameter()
    {
        WithNode("class A { void m(A this, int a, String... b) {} }", "formal_parameters", node => Assert.Equal(2, JavaSignatures.ParameterCount(node)));
        Assert.Equal(0, JavaSignatures.ParameterCount(null));
    }
}
