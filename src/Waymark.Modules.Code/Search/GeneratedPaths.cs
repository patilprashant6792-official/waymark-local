namespace Waymark.Modules.Code.Search;

/// <summary>
/// Code that annotation processors and generators wrote into build output (<c>target/generated-sources</c>, <c>target/generated-test-sources</c>,
/// <c>build/generated</c>). Search ranks it last, like tests; <c>includeTests: false</c> does not hide it, since it is production code.
/// </summary>
internal static class GeneratedPaths
{
    private static readonly string[] Folders = ["/target/generated-sources/", "/target/generated-test-sources/", "/build/generated/"];

    public static bool IsGenerated(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var path = "/" + relativePath.Replace('\\', '/').TrimStart('/');
        return Folders.Any(folder => path.Contains(folder, StringComparison.OrdinalIgnoreCase));
    }
}
