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

    public static TestSummary? Read(string buildRoot, DateTimeOffset? since) => Read(buildRoot, since, integrationRequested: false);

    /// <param name="integrationRequested">
    /// The run asked for integration tests (<see cref="AsksForIntegration"/>). When no integration report was written in this run, the summary says
    /// so, because Maven stops before Failsafe when a unit test fails and the totals would otherwise read as the whole suite.
    /// </param>
    public static TestSummary? Read(string buildRoot, DateTimeOffset? since, bool integrationRequested)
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
        var integrationReports = false;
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
                integrationReports |= IsIntegrationReport(file);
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

        if (!any)
        {
            return null;
        }

        var notes = integrationRequested && !integrationReports
            ? new[] { failed > 0 ? IntegrationNotRunAfterFailures : IntegrationNotRun }
            : [];
        return new TestSummary(Math.Max(0, tests - failed - skipped), failed, skipped, tests, names) { Notes = notes };
    }

    internal const string IntegrationNotRunAfterFailures =
        "integration tests not run: the unit tests failed first, so the build stopped before Failsafe; these totals are the unit tests only";

    internal const string IntegrationNotRun =
        "integration tests not run: no Failsafe or integrationTest reports were written in this run; these totals are the unit tests only";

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

    /// <summary>
    /// Whether a java.test command line asks for integration tests: Maven's <c>verify</c> phase (Surefire, then Failsafe) or a Gradle
    /// <c>integrationTest</c> task (also <c>:module:integrationTest</c>).
    /// </summary>
    public static bool AsksForIntegration(string? commandLine) =>
        (commandLine ?? string.Empty)
            .Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Trim('"', '\''))
            .Any(token => token == "verify" || token == "integrationTest" || token.EndsWith(":integrationTest", StringComparison.Ordinal));

    /// <summary>A report Failsafe wrote (<c>target/failsafe-reports</c>) or Gradle's integrationTest task wrote (<c>build/test-results/integrationTest</c>).</summary>
    internal static bool IsIntegrationReport(string file)
    {
        var folder = Path.GetDirectoryName(file);
        var name = Path.GetFileName(folder);
        return string.Equals(name, "failsafe-reports", StringComparison.Ordinal)
            || (string.Equals(name, "integrationTest", StringComparison.Ordinal) && string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), "test-results", StringComparison.Ordinal));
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
