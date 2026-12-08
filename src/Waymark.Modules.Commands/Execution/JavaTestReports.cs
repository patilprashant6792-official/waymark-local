using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Waymark.Core.Text;

namespace Waymark.Modules.Commands.Execution;

/// <summary>
/// Reads the JUnit XML reports a Java test run wrote (Surefire, Failsafe, Gradle): <c>TEST-*.xml</c> under <c>target/surefire-reports</c>,
/// <c>target/failsafe-reports</c> or <c>build/test-results</c>, changed since the run started. They count every module, which the console does not
/// always print, so they are preferred over the console text.
/// </summary>
public static class JavaTestReports
{
    private const int MaxFiles = 2_000;
    private const long MaxFileBytes = 20L * 1024 * 1024;
    private const int MaxFailedNames = 50;
    private const int MaxDepth = 12;

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", ".gradle", "node_modules", ".idea", "src" };

    public static TestSummary? Read(string buildRoot, DateTimeOffset? since)
    {
        if (string.IsNullOrWhiteSpace(buildRoot) || !Directory.Exists(buildRoot))
        {
            return null;
        }

        var files = new List<string>();
        Find(Path.GetFullPath(buildRoot), files, 0, false);
        int tests = 0, failed = 0, skipped = 0;
        var names = new List<string>();
        var any = false;
        foreach (var file in files)
        {
            if (since is { } start && File.GetLastWriteTimeUtc(file) < start.UtcDateTime.AddSeconds(-2))
            {
                continue;
            }

            var document = Load(file);
            if (document?.Root is null)
            {
                continue;
            }

            var suites = document.Root.Name.LocalName == "testsuite" ? [document.Root] : document.Root.Elements().Where(e => e.Name.LocalName == "testsuite");
            foreach (var suite in suites)
            {
                any = true;
                tests += Count(suite, "tests");
                failed += Count(suite, "failures") + Count(suite, "errors");
                skipped += Count(suite, "skipped");
                foreach (var testCase in suite.Elements().Where(e => e.Name.LocalName == "testcase"))
                {
                    if (names.Count < MaxFailedNames && testCase.Elements().Any(e => e.Name.LocalName is "failure" or "error"))
                    {
                        names.Add($"{(string?)testCase.Attribute("classname")}.{(string?)testCase.Attribute("name")}");
                    }
                }
            }
        }

        return any ? new TestSummary(Math.Max(0, tests - failed - skipped), failed, skipped, tests, names) : null;
    }

    private static void Find(string folder, List<string> files, int depth, bool inReports)
    {
        if (depth > MaxDepth || files.Count >= MaxFiles)
        {
            return;
        }

        try
        {
            if (inReports)
            {
                foreach (var file in Directory.EnumerateFiles(folder, "TEST-*.xml"))
                {
                    if (files.Count >= MaxFiles)
                    {
                        return;
                    }

                    files.Add(file);
                }
            }

            foreach (var child in Directory.EnumerateDirectories(folder))
            {
                var name = Path.GetFileName(child);
                if (SkippedFolders.Contains(name) || (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var isReports = inReports
                    || (name is "surefire-reports" or "failsafe-reports" && Path.GetFileName(folder) == "target")
                    || (name == "test-results" && Path.GetFileName(folder) == "build");
                Find(child, files, depth + 1, isReports);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder that cannot be read has no reports for us.
        }
    }

    private static XDocument? Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxFileBytes)
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            using var reader = XmlReader.Create(stream, MavenPom.SafeSettings(MaxFileBytes));
            return XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidOperationException)
        {
            return null;
        }
    }

    private static int Count(XElement suite, string attribute) =>
        int.TryParse((string?)suite.Attribute(attribute), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
}
