using Waymark.Core.Text;

namespace Waymark.Tests.Text;

/// <summary>One line of a tool result is cut to one width, marked where text was left out, and a match stays inside the window.</summary>
public sealed class LineCutTests
{
    [Fact]
    public void ALineThatFitsIsReturnedAsItIs()
    {
        const string line = "  Build succeeded.";

        Assert.Same(line, LineCut.Head(line));
        Assert.Equal(new string('x', 240), LineCut.Head(new string('x', 240)));
    }

    [Fact]
    public void TrailingSpacesAreDroppedAndIndentationIsKept()
    {
        Assert.Equal("  indented", LineCut.Head("  indented   \t"));
    }

    [Fact]
    public void ALongLineIsCutAtTheDefaultWidthAndMarked()
    {
        var cut = LineCut.Head(new string('x', 1000));

        Assert.Equal(new string('x', LineCut.DefaultChars) + LineCut.Ellipsis, cut);
    }

    [Fact]
    public void TheWidthCanBeChosen()
    {
        Assert.Equal("abcde…", LineCut.Head("abcdefghij", 5));
        Assert.Equal("abcdefghij", LineCut.Head("abcdefghij", 10));
    }

    [Fact]
    public void ACutNeverEndsOnHalfASurrogatePair()
    {
        var line = new string('a', 4) + "😀" + "tail";

        var cut = LineCut.Head(line, 5);

        Assert.Equal("aaaa…", cut);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void AWidthBelowOneIsRefused(int width)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LineCut.Head("text", width));
        Assert.Throws<ArgumentOutOfRangeException>(() => LineCut.Around("text", "t", width));
    }

    [Fact]
    public void AWindowAroundAMatchFarIntoTheLineIsMarkedOnBothSides()
    {
        var line = new string('a', 800) + "NEEDLE" + new string('b', 800);

        var cut = LineCut.Around(line.AsSpan(), 800, 100);

        Assert.StartsWith(LineCut.Ellipsis, cut, StringComparison.Ordinal);
        Assert.EndsWith(LineCut.Ellipsis, cut, StringComparison.Ordinal);
        Assert.Contains("NEEDLE", cut, StringComparison.Ordinal);
        Assert.Equal(102, cut.Length);
    }

    [Fact]
    public void AMatchAtTheStartHasNoMarkInFront()
    {
        var line = "NEEDLE" + new string('b', 800);

        var cut = LineCut.Around(line.AsSpan(), 0, 100);

        Assert.StartsWith("NEEDLE", cut, StringComparison.Ordinal);
        Assert.EndsWith(LineCut.Ellipsis, cut, StringComparison.Ordinal);
    }

    [Fact]
    public void AMatchAtTheEndHasNoMarkBehind()
    {
        var line = new string('a', 800) + "NEEDLE";

        var cut = LineCut.Around(line.AsSpan(), 800, 100);

        Assert.StartsWith(LineCut.Ellipsis, cut, StringComparison.Ordinal);
        Assert.EndsWith("NEEDLE", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void AShortLineAroundAMatchLosesOnlyItsOuterSpaces()
    {
        Assert.Equal("var x = 1;", LineCut.Around("    var x = 1;  ".AsSpan(), 8, 240));
    }

    [Fact]
    public void TheNeedleIsFoundInAnyLetterCase()
    {
        var line = new string('a', 800) + "Error CS1002" + new string('b', 800);

        var cut = LineCut.Around(line, "error cs", 60);

        Assert.Contains("Error CS1002", cut, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("absent")]
    public void WithoutAMatchTheStartOfTheLineIsShown(string? needle)
    {
        var line = "start" + new string('x', 500);

        var cut = LineCut.Around(line, needle, 50);

        Assert.StartsWith("start", cut, StringComparison.Ordinal);
        Assert.Equal(51, cut.Length);
    }
}
