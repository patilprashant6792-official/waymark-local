using System.Text;
using Waymark.Core.Text;

namespace Waymark.Tests.Text;

public sealed class JavaPropertiesTests
{
    [Fact]
    public void EachSeparatorAndCommentKindIsRead()
    {
        var values = JavaProperties.Parse("a=1\nb: 2\nc 3\n# hash comment\n! bang comment\n  d = spaced value  \n\n");

        Assert.Equal("1", values["a"]);
        Assert.Equal("2", values["b"]);
        Assert.Equal("3", values["c"]);
        Assert.Equal("spaced value  ", values["d"]);
        Assert.Equal(4, values.Count);
    }

    [Fact]
    public void ABackslashAtTheEndContinuesTheLine() =>
        Assert.Equal("one two three", JavaProperties.Parse("key = one \\\n    two \\\n\tthree")["key"]);

    [Fact]
    public void AnEvenNumberOfBackslashesDoesNotContinue()
    {
        var values = JavaProperties.Parse("path = C:\\\\\nnext = 1");

        Assert.Equal("C:\\", values["path"]);
        Assert.Equal("1", values["next"]);
    }

    [Fact]
    public void EveryEscapeIsDecoded() =>
        Assert.Equal("tab\tnl\ncr\rff\fslash\\A=:", JavaProperties.Parse("e = tab\\tnl\\ncr\\rff\\fslash\\\\\\u0041\\=\\:")["e"]);

    [Fact]
    public void AnEscapedSeparatorBelongsToTheKey() =>
        Assert.Equal("v", JavaProperties.Parse("my\\=key = v")["my=key"]);

    [Fact]
    public void TheLastValueOfAKeyWins() => Assert.Equal("2", JavaProperties.Parse("k=1\nk=2")["k"]);

    [Fact]
    public void AnUnterminatedContinuationEndsTheValue() => Assert.Equal("v", JavaProperties.Parse("k = v\\")["k"]);

    [Fact]
    public void CrlfLineBreaksAreRead()
    {
        var values = JavaProperties.Parse("a=1\r\nb=2\r\n");

        Assert.Equal("1", values["a"]);
        Assert.Equal("2", values["b"]);
    }

    [Fact]
    public void BytesAreReadAsLatin1() =>
        Assert.Equal("caf\u00e9", JavaProperties.ParseBytes(Encoding.Latin1.GetBytes("name=caf\u00e9"))["name"]);

    [Fact]
    public void TheNumberOfKeysIsCapped()
    {
        var text = new StringBuilder();
        for (var i = 0; i < JavaProperties.MaxKeys + 10; i++)
        {
            text.Append("k").Append(i).Append("=v\n");
        }

        Assert.Equal(JavaProperties.MaxKeys, JavaProperties.Parse(text.ToString()).Count);
    }

    [Fact]
    public void AnEmptyTextHasNoKeys() => Assert.Empty(JavaProperties.Parse(string.Empty));
}
