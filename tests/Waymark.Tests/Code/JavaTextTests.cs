using Waymark.Languages.Java;

namespace Waymark.Tests.Code;

public sealed class JavaTextTests
{
    [Theory]
    [InlineData("String", "String")]
    [InlineData("java.util.Map.Entry<K, V>[]", "Entry")]
    [InlineData("List<Map<String, Integer>>", "List")]
    [InlineData("@Nullable String", "String")]
    [InlineData("@Size(max = 3) java.lang.String", "String")]
    [InlineData("Object...", "Object")]
    [InlineData("int", null)]
    [InlineData("boolean[]", null)]
    [InlineData("var", null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    [InlineData("<>", null)]
    public void SimpleNameDropsEverythingButTheName(string? text, string? expected) =>
        Assert.Equal(expected, JavaText.SimpleName(text));

    [Theory]
    [InlineData("a   b\n\tc", 100, "a b c")]
    [InlineData("abcdefghij", 8, "abcde...")]
    [InlineData("", 10, "")]
    public void SquashCollapsesAndCaps(string text, int max, string expected) =>
        Assert.Equal(expected, JavaText.Squash(text, max));

    [Theory]
    [InlineData("int[]", true)]
    [InlineData("String...", true)]
    [InlineData("List<int[]>", true)]
    [InlineData("String", false)]
    [InlineData(null, false)]
    public void IsArraySeesBracketsAndVarargs(string? text, bool expected) => Assert.Equal(expected, JavaText.IsArray(text));

    [Theory]
    [InlineData("Getter", "Getter", "")]
    [InlineData("@lombok.Getter(AccessLevel.NONE)", "Getter", "AccessLevel.NONE")]
    [InlineData("Builder(builderClassName = \"X\")", "Builder", "builderClassName = \"X\"")]
    public void AnnotationNameAndArguments(string annotation, string name, string arguments)
    {
        Assert.Equal(name, JavaText.AnnotationName(annotation));
        Assert.Equal(arguments, JavaText.AnnotationArguments(annotation));
    }

    [Theory]
    [InlineData("name", "Name")]
    [InlineData("x", "X")]
    [InlineData("", "")]
    public void CapitalizeUpperCasesTheFirstLetter(string text, string expected) => Assert.Equal(expected, JavaText.Capitalize(text));
}
