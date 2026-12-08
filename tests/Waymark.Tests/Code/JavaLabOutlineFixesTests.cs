using System.Text;
using Waymark.Core.Code;
using Waymark.Core.Tools;
using Waymark.Languages.Java;
using Waymark.Modules.Code.Reading;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

/// <summary>
/// Outline findings of the Java lab: C-style array fields (N8), type parameters on the type header (N8), Unicode escapes in names (N9), nested type
/// headings (N10), a Latin-1 file (N14), an unclosed JSP scriptlet (N15) and generated static members without a doubled modifier (N7).
/// </summary>
public sealed class JavaLabOutlineFixesTests
{
    [Fact]
    public async Task ArrayDimensionsOnTheNameMoveToTheType()
    {
        var file = await IndexAsync("class Members { protected int a, b[] = {1}, c; String[] d; int e [] [] ; }");

        Assert.Equal("int a", Member(file, "a").Signature);
        Assert.Equal("int[] b", Member(file, "b").Signature);
        Assert.Equal("int[] b", Member(file, "b").ReturnType + " b");
        Assert.Equal("String[] d", Member(file, "d").Signature);
        Assert.Equal("int[][] e", Member(file, "e").Signature);
    }

    [Fact]
    public async Task TheTypeHeaderKeepsItsTypeParameters()
    {
        var file = await IndexAsync("public abstract class Members<K extends Comparable<? super K>, V> implements Cloneable { K key; }");

        Assert.Equal("<K extends Comparable<? super K>, V>", Type(file, "Members").TypeParameters);
        Assert.Contains("public abstract class Members<K extends Comparable<? super K>, V>  // extends / implements: Cloneable", Outline(file), StringComparison.Ordinal);
        Assert.Null((await IndexAsync("class Plain {}")).Types[0].TypeParameters);
    }

    [Fact]
    public async Task NestedTypesAreHeadedByTheirNameInsideThePackage()
    {
        var file = await IndexAsync("package com.acme; class Nesting { static class Level1 { class Level2 {} } }");

        var outline = Outline(file);

        Assert.Contains("### `Nesting` (", outline, StringComparison.Ordinal);
        Assert.Contains("### `Nesting.Level1` (", outline, StringComparison.Ordinal);
        Assert.Contains("### `Nesting.Level1.Level2` (", outline, StringComparison.Ordinal);
        Assert.Equal("Level2", Type(file, "Level2").Name);
    }

    [Fact]
    public async Task AUnicodeEscapeInANameIsDecodedAsJavacDoes()
    {
        var file = await IndexAsync("class Unicode {\n  void \\u0061scii() {}\n  void \\uuu0062eta() {}\n  String s = \"\\\\u0061\";\n}\n");

        Assert.Equal(2, Member(file, "ascii").StartLine);
        Assert.Single(file.Members, m => m.Name == "beta");
        Assert.DoesNotContain(file.Members, m => m.Name.Contains("u0061", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("void \\u0061() {}", "void a() {}")]
    [InlineData("x\\u000a y", "x\\u000a y")]
    [InlineData("\"\\u0022\"", "\"\\u0022\"")]
    [InlineData("\\\\u0061", "\\\\u0061")]
    [InlineData("\\u00e9t\\u00E9", "été")]
    [InlineData("\\u12", "\\u12")]
    [InlineData("no escapes", "no escapes")]
    public void OnlyEscapesForNameCharactersAreDecoded(string source, string expected) =>
        Assert.Equal(expected, JavaUnicodeEscapes.DecodeIdentifierEscapes(source));

    [Fact]
    public void ALatin1FileIsReadAsLatin1AndUtf8StaysUtf8()
    {
        Assert.True(JavaIndexer.TryDecode(Encoding.Latin1.GetBytes("class L { void café() {} }"), out var latin));
        Assert.True(JavaIndexer.TryDecode(Encoding.UTF8.GetBytes("class U { void café() {} }"), out var utf8));
        Assert.True(JavaIndexer.TryDecode([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("class B {}")], out var bom));
        Assert.False(JavaIndexer.TryDecode([0x63, 0x00, 0x64], out _));

        Assert.Contains("café()", latin, StringComparison.Ordinal);
        Assert.Contains("café()", utf8, StringComparison.Ordinal);
        Assert.Equal("class B {}", bom);
    }

    [Fact]
    public async Task AnUnclosedScriptletRunsToTheEndOfThePage()
    {
        var projection = JspProjector.Project("<html>\n<% String n = request.getParameter(\"n\");\nout.println(n.trim());\n</html>\n", "Broken");

        Assert.True(projection.HasCode);
        Assert.Contains("request.getParameter", projection.Text, StringComparison.Ordinal);
        Assert.Contains("n.trim()", projection.Text, StringComparison.Ordinal);
        Assert.Equal(5, projection.Text.Split('\n').Length);
        Assert.False(JspProjector.Project("<%@ page import=\"java.util.List\"\n<p/>\n", "D").HasCode);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task GeneratedStaticMembersShowStaticOnce()
    {
        var file = await IndexAsync("enum PetType { DOG, CAT }");

        var outline = Outline(file, includePrivate: true);

        Assert.Contains("public static PetType[] values()", outline, StringComparison.Ordinal);
        Assert.DoesNotContain("static static", outline, StringComparison.Ordinal);
    }

    private static string Outline(CodeFileIndex file, bool includePrivate = true)
    {
        var output = new OutputBudget(200_000);
        OutlineRenderer.Render(output, "ws", file, includePrivate, truncated: false);
        return output.Build();
    }
}
