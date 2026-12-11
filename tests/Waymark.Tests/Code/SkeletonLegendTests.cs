using Waymark.Modules.Code.Skeleton;
using Waymark.Tests.Support;

namespace Waymark.Tests.Code;

/// <summary>The skeleton's size marks send code to outline + members: only a file of a few kilobytes is as cheap to read whole.</summary>
public sealed class SkeletonLegendTests
{
    [Fact]
    public void TheDefaultLimitIsFourKilobytes()
    {
        var options = SkeletonOptions.FromConfiguration(new TestConfiguration());

        Assert.Equal(4 * 1024, options.LargeFileBytes);
        Assert.Equal("✓", FileFacts.SizeMark(4 * 1024, options));
        Assert.Equal("⚠️", FileFacts.SizeMark((4 * 1024) + 1, options));
    }

    [Fact]
    public void TheLegendNoLongerSendsSmallCodeFilesToAWholeRead()
    {
        var options = SkeletonOptions.FromConfiguration(new TestConfiguration());

        var small = SkeletonLegend.SmallFile(options);
        var large = SkeletonLegend.LargeFile(options);

        Assert.Equal("- ✓ **Small file** (≤4KB) - `code_read` of the whole file is fine", small);
        Assert.Contains("(>4KB)", large, StringComparison.Ordinal);
        Assert.Contains("`code_outline` + `code_method`", large, StringComparison.Ordinal);
        Assert.DoesNotContain("15KB", small + large, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOwnerLimitIsShownInKilobytes()
    {
        var options = SkeletonOptions.FromConfiguration(new TestConfiguration(("Waymark:Code:Skeleton:LargeFileBytes", "20480")));

        Assert.Contains("(≤20KB)", SkeletonLegend.SmallFile(options), StringComparison.Ordinal);
    }
}
