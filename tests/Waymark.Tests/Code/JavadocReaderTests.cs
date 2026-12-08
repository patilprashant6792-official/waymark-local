using Waymark.Languages.Java;
using static Waymark.Tests.Code.JavaTestSupport;

namespace Waymark.Tests.Code;

public sealed class JavadocReaderTests
{
    [Theory]
    [InlineData("/** Saves the order. Then more. */", "Saves the order.")]
    [InlineData("/**\n * Saves the {@link Order} now.\n * @param x the order\n */", "Saves the Order now.")]
    [InlineData("/** See {@link com.acme.Repo#save(Order) the save method}. */", "See the save method.")]
    [InlineData("/** Calls {@link #flush}. */", "Calls flush.")]
    [InlineData("/** Uses {@code a < b} and {@literal x}. */", "Uses a < b and x.")]
    [InlineData("/** {@inheritDoc} */", null)]
    [InlineData("/** <p>Returns <b>all</b> rows &lt;T&gt; &amp; more. */", "Returns all rows <T> & more.")]
    [InlineData("/** Version 1.2 is out. */", "Version 1.2 is out.")]
    [InlineData("/** No full stop here */", "No full stop here")]
    [InlineData("/// Markdown doc. Second.\n/// More", "Markdown doc.")]
    [InlineData("/**\n * @return nothing\n */", null)]
    [InlineData("/***/", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void SummaryIsTheFirstSentence(string? comment, string? expected) =>
        Assert.Equal(expected, JavadocReader.Summary(comment, 500));

    [Fact]
    public void SummaryIsCapped()
    {
        var summary = JavadocReader.Summary("/** " + new string('a', 900) + " */", 100);

        Assert.NotNull(summary);
        Assert.Equal(100, summary.Length);
        Assert.EndsWith("...", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void ABlockDocCommentBeforeADeclarationIsFound() =>
        WithNode("class A {\n  /** Doc. */\n  void m() {}\n}", "method_declaration", node =>
            Assert.Equal("/** Doc. */", JavadocReader.For(node)));

    [Fact]
    public void APlainBlockCommentIsNoDoc() =>
        WithNode("class A {\n  /* not doc */\n  void m() {}\n}", "method_declaration", node =>
            Assert.Null(JavadocReader.For(node)));

    [Fact]
    public void AdjacentMarkdownLinesAreOneDoc() =>
        WithNode("class A {\n  /// First.\n  /// Second.\n  void m() {}\n}", "method_declaration", node =>
            Assert.Equal("/// First.\n/// Second.", JavadocReader.For(node)));

    [Fact]
    public void AMarkdownCommentSeparatedByABlankLineIsNoDoc() =>
        WithNode("class A {\n  /// Far away.\n\n  void m() {}\n}", "method_declaration", node =>
            Assert.Null(JavadocReader.For(node)));

    [Fact]
    public void ADeclarationWithNothingBeforeItHasNoDoc() =>
        WithNode("class A {}", "class_declaration", node => Assert.Null(JavadocReader.For(node)));
}
