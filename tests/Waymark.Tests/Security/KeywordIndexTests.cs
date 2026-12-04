using Waymark.Core.Security;

namespace Waymark.Tests.Security;

public sealed class KeywordIndexTests
{
    [Fact]
    public void FindsEveryWordInTheTextIgnoringCase()
    {
        var index = new KeywordIndex(["ghp_", "glpat-", "key", "absent"]);

        var found = index.Find("a GHP_ value and a Glpat-x and MyKey");

        Assert.Equal(new[] { true, true, true, false }, found);
        Assert.Equal(4, index.Count);
    }

    [Fact]
    public void OverlappingAndNestedWordsAreAllFound()
    {
        var index = new KeywordIndex(["he", "she", "his", "hers"]);

        Assert.Equal(new[] { true, true, false, true }, index.Find("ushers"));
    }

    [Fact]
    public void ANonAsciiCharacterEndsAWordInProgress()
    {
        var index = new KeywordIndex(["token"]);

        Assert.False(index.Find("tok\u00e9en")[0]);
        Assert.True(index.Find("\u00e9token\u00e9")[0]);
    }

    [Fact]
    public void AnEmptyIndexFindsNothing()
    {
        var index = new KeywordIndex([]);

        Assert.Empty(index.Find("anything"));
        Assert.Equal(0, index.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cl\u00e9")]
    public void AWordMustBeNonEmptyAscii(string word) =>
        Assert.Throws<ArgumentException>(() => new KeywordIndex([word]));

    [Fact]
    public void ATextWithoutAnyWordFindsNoneOfThem()
    {
        var index = new KeywordIndex(["password", "secret"]);

        Assert.Equal(new[] { false, false }, index.Find(new string('x', 10_000)));
    }
}
