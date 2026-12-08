namespace Waymark.Modules.Code.Search;

internal static class TestPaths
{
    private static readonly HashSet<string> TestFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "test", "tests", "integrationTest", "androidTest", "functionalTest",
    };

    /// <summary>
    /// A folder named Test or Tests, a project folder ending in .Test or .Tests, a Gradle or Android test source set (<c>integrationTest</c>,
    /// <c>androidTest</c>, <c>functionalTest</c>), or Maven's <c>src/it</c>. The file name itself is not judged.
    /// </summary>
    public static bool IsTest(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var segments = relativePath.Split('/');
        var folders = segments.Length - 1;
        for (var i = 0; i < folders; i++)
        {
            var segment = segments[i];
            if (TestFolders.Contains(segment)
                || segment.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
                || segment.EndsWith(".tests", StringComparison.OrdinalIgnoreCase)
                || (segment.Equals("it", StringComparison.OrdinalIgnoreCase) && i > 0 && segments[i - 1].Equals("src", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }
}
