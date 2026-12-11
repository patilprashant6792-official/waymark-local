using System.Globalization;

namespace Waymark.Modules.Code.Skeleton;

/// <summary>
/// The two size marks of the skeleton and the folder listing, written in one place. Code is read by outline and members at any size; only a
/// file at or below the limit is as cheap to read whole.
/// </summary>
internal static class SkeletonLegend
{
    public static string SmallFile(SkeletonOptions options) =>
        string.Create(CultureInfo.InvariantCulture, $"- ✓ **Small file** (≤{Kilobytes(options)}KB) - `code_read` of the whole file is fine");

    public static string LargeFile(SkeletonOptions options) =>
        string.Create(CultureInfo.InvariantCulture, $"- ⚠️ **Larger file** (>{Kilobytes(options)}KB) - code: `code_outline` + `code_method`; other text: `code_read` with `query` or a line range");

    private static int Kilobytes(SkeletonOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Math.Max(1, options.LargeFileBytes / 1024);
    }
}
