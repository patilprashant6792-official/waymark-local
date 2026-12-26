using System.Text;
using ModelContextProtocol.Protocol;
using Waymark.Host.Mcp;

namespace Waymark.Tests.Mcp;

/// <summary>A result that is too long is cut, and whoever reads it learns how much there was.</summary>
public sealed class ToolPipelineBoundTests
{
    [Fact]
    public void AShortResultIsLeftAlone()
    {
        var result = Of("äb", "c");

        Assert.Equal((4, (long?)null), ToolPipeline.Bound(result, 3));
        Assert.Equal(["äb", "c"], TextsOf(result));
    }

    [Fact]
    public void ALongOneSaysHowLongItWas()
    {
        var result = Of(new string('x', 3_190_023));

        var (bytes, full) = ToolPipeline.Bound(result, 60_000);

        var text = Assert.Single(TextsOf(result));
        Assert.Equal(3_190_023, full);
        Assert.Equal(Encoding.UTF8.GetByteCount(text), bytes);
        Assert.EndsWith("x\n[Output cut at 60000 of 3190023 characters. Narrow the request to see the rest.]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SeveralBlocksCountTogetherAndACharacterIsNeverHalved()
    {
        var result = Of("abc", "d😀", "e");

        Assert.Equal(7, ToolPipeline.Bound(result, 5).FullChars);
        Assert.Equal("abc", TextsOf(result)[0]);
        Assert.StartsWith("d\n[Output cut at 5 of 7", TextsOf(result)[1], StringComparison.Ordinal);
        Assert.StartsWith("\n[Output cut", TextsOf(result)[2], StringComparison.Ordinal);
    }

    private static CallToolResult Of(params string[] texts) => new() { Content = [.. texts.Select(text => new TextContentBlock { Text = text })] };

    private static List<string> TextsOf(CallToolResult result) => [.. result.Content.OfType<TextContentBlock>().Select(block => block.Text)];
}
