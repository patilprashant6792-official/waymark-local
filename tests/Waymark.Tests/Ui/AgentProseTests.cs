using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

/// <summary>An agent's reply read into blocks: paragraphs, bullets, numbered items, bold and code, never HTML.</summary>
public sealed class AgentProseTests
{
    private static string Text(IReadOnlyList<ProseSpan> line) => string.Concat(line.Select(span => span.Text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\n  ")]
    public void NothingToReadGivesNoBlocks(string? text) => Assert.Empty(AgentProse.Parse(text));

    [Fact]
    public void LinesTogetherAreOneParagraphAndABlankLineStartsTheNext()
    {
        var blocks = AgentProse.Parse("first line\nsecond line\n\nnext paragraph");

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, block => Assert.Equal(ProseBlockKind.Paragraph, block.Kind));
        Assert.Equal(["first line", "second line"], blocks[0].Lines.Select(Text));
        Assert.Equal(["next paragraph"], blocks[1].Lines.Select(Text));
    }

    [Fact]
    public void WindowsLineEndingsReadTheSame()
    {
        var blocks = AgentProse.Parse("a\r\nb\r\n\r\nc");

        Assert.Equal(2, blocks.Count); Assert.Equal(["a", "b"], blocks[0].Lines.Select(Text)); Assert.Equal(["c"], blocks[1].Lines.Select(Text));
    }

    [Fact]
    public void DashStarAndDotItemsAreBullets()
    {
        var blocks = AgentProse.Parse("Found:\n- one\n* two\n• three\nafter");

        Assert.Equal([ProseBlockKind.Paragraph, ProseBlockKind.Bullets, ProseBlockKind.Paragraph], blocks.Select(block => block.Kind));
        Assert.Equal(["one", "two", "three"], blocks[1].Lines.Select(Text));
        Assert.Equal(["after"], blocks[2].Lines.Select(Text));
    }

    [Fact]
    public void NumberedItemsKeepTheirFirstNumber()
    {
        var blocks = AgentProse.Parse("Still open:\n3. map the loop\n4) update the note");

        var list = Assert.Single(blocks, block => block.Kind == ProseBlockKind.Numbered);
        Assert.Equal(3, list.Start);
        Assert.Equal(["map the loop", "update the note"], list.Lines.Select(Text));
    }

    [Fact]
    public void ABulletListThenANumberedListAreTwoBlocks()
    {
        var blocks = AgentProse.Parse("- a\n1. b");

        Assert.Equal([ProseBlockKind.Bullets, ProseBlockKind.Numbered], blocks.Select(block => block.Kind));
    }

    [Fact]
    public void AHeadingIsABoldLine()
    {
        var block = Assert.Single(AgentProse.Parse("## Next run"));

        var span = Assert.Single(Assert.Single(block.Lines));
        Assert.Equal(new ProseSpan("Next run", Bold: true), span);
    }

    [Theory]
    [InlineData("-not a bullet")]
    [InlineData("#hashtag")]
    [InlineData("1.5 times faster")]
    public void LookAlikesStayParagraphs(string line)
    {
        var block = Assert.Single(AgentProse.Parse(line));

        Assert.Equal(ProseBlockKind.Paragraph, block.Kind);
        Assert.Equal(line, Text(Assert.Single(block.Lines)));
    }

    [Fact]
    public void BoldAndCodeAreSplitOut()
    {
        var spans = AgentProse.Inline("**Flows**: `recall-get` (id 9) covers it");

        Assert.Equal(
            [new ProseSpan("Flows", Bold: true), new ProseSpan(": "), new ProseSpan("recall-get", Code: true), new ProseSpan(" (id 9) covers it")],
            spans);
    }

    [Fact]
    public void CodeInsideBoldIsBoldCode()
    {
        var spans = AgentProse.Inline("**see `x`**");

        Assert.Equal([new ProseSpan("see ", Bold: true), new ProseSpan("x", Bold: true, Code: true)], spans);
    }

    [Theory]
    [InlineData("a ** b")]
    [InlineData("price `5")]
    [InlineData("empty `` code")]
    [InlineData("empty **** bold")]
    public void AMarkerWithoutItsPartnerStaysText(string line)
    {
        var span = Assert.Single(AgentProse.Inline(line));

        Assert.Equal(new ProseSpan(line), span);
    }

    [Fact]
    public void MarkupIsJustText()
    {
        var span = Assert.Single(AgentProse.Inline("<script>alert(1)</script>"));

        Assert.Equal("<script>alert(1)</script>", span.Text);
        Assert.False(span.Bold || span.Code);
    }

    [Fact]
    public void PlainDropsTheMarkersOnOneLine()
    {
        Assert.Equal("Done Flows: recall-get one two", AgentProse.Plain("Done\n\n**Flows**: `recall-get`\n- one\n- two"));
        Assert.Equal(string.Empty, AgentProse.Plain(null));
        Assert.Equal(string.Empty, AgentProse.Plain(string.Empty));
    }

    [Fact]
    public void AVeryLongReplyIsCut()
    {
        var blocks = AgentProse.Parse(new string('a', 60_000));

        Assert.Equal(50_000, Text(Assert.Single(Assert.Single(blocks).Lines)).Length);
    }

    [Fact]
    public void InlineRefusesNull() => Assert.Throws<ArgumentNullException>(() => AgentProse.Inline(null!));
}
