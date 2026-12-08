using System.Globalization;
using System.Text.RegularExpressions;

namespace Waymark.Modules.Commands.Execution;

/// <summary>Maven and Gradle output: compilers, linters, the build's own failure and the test totals.</summary>
public static partial class DiagnosticsParser
{
    private const string PrivateRepositoryHint =
        " If it comes from a private repository, its credentials live in ~/.m2/settings.xml or the Gradle properties of this computer; Waymark passes no settings file.";

    // [ERROR] /src/Foo.java:[12,8] cannot find symbol  (maven-compiler-plugin, Checkstyle through Maven)
    [GeneratedRegex(@"^\[(?<sev>ERROR|WARNING)\]\s+(?<file>\S.*?\.(?:java|kt|groovy|scala)):\[(?<line>\d+)(?:,\d+)?\]\s+(?<msg>.+)$", RegexOptions.None, 200)]
    private static partial Regex MavenCompilerPattern();

    // /src/Foo.java:12: error: cannot find symbol  (javac, Error Prone)
    [GeneratedRegex(@"^(?<file>\S.*?\.java):(?<line>\d+): (?<sev>error|warning): (?<msg>.+)$", RegexOptions.None, 200)]
    private static partial Regex JavacPattern();

    // e: file:///src/Foo.kt:12:5 Unresolved reference: x  (Kotlin through Gradle)
    [GeneratedRegex(@"^(?<sev>[ew]): (?:file://)?(?<file>\S.*?\.kts?):(?<line>\d+):\d+ (?<msg>.+)$", RegexOptions.None, 200)]
    private static partial Regex KotlinPattern();

    // [ant:checkstyle] [WARN] /src/Foo.java:12:5: Missing a Javadoc comment. [MissingJavadocMethod]
    [GeneratedRegex(@"^\[ant:checkstyle\]\s+\[(?<sev>ERROR|WARN)\]\s+(?<file>\S.*?):(?<line>\d+)(?::\d+)?:\s+(?<msg>.+?)(?:\s+\[(?<code>\w+)\])?$", RegexOptions.None, 200)]
    private static partial Regex GradleCheckstylePattern();

    // [ERROR] Medium: Possible null pointer dereference in ... [com.x.Foo] At Foo.java:[line 42] NP_NULL_ON_SOME_PATH
    [GeneratedRegex(@"^\[(?:ERROR|WARNING|INFO)\]\s+(?:High|Medium|Low):\s+(?<msg>.+?)\s+At\s+(?<file>[\w$]+\.java):\[lines? (?<line>\d+)(?:-\d+)?\]\s+(?<code>[A-Z][A-Z0-9_]+)", RegexOptions.None, 200)]
    private static partial Regex SpotBugsPattern();

    // [WARNING] PMD Failure: com.x.Foo:12 Rule:UnusedLocalVariable Priority:3 Avoid unused local variables.
    [GeneratedRegex(@"PMD Failure: (?<file>[\w.$]+):(?<line>\d+) Rule:(?<code>\w+) Priority:\d+ (?<msg>.+)$", RegexOptions.None, 200)]
    private static partial Regex PmdPattern();

    [GeneratedRegex(@"^\[ERROR\] Failed to execute goal (?:(?<goal>\S+) )?(?:\([^)]*\) )?on project (?<project>[\w.\-]+): (?<msg>.+)$", RegexOptions.None, 200)]
    private static partial Regex MavenGoalFailedPattern();

    [GeneratedRegex(@"^\[INFO\]\s+(?<module>\S.*?)\s+\.{2,}\s*FAILURE\b", RegexOptions.None, 200)]
    private static partial Regex ReactorFailurePattern();

    [GeneratedRegex(@"Tests run:\s*(?<run>\d+),\s*Failures:\s*(?<failures>\d+),\s*Errors:\s*(?<errors>\d+),\s*Skipped:\s*(?<skipped>\d+)\s*$", RegexOptions.None, 200)]
    private static partial Regex SurefireTotalsPattern();

    [GeneratedRegex(@"^\[ERROR\]\s{2,}(?<name>[\w$]+(?:\.[\w$]+)+)(?::\d+)?", RegexOptions.None, 200)]
    private static partial Regex SurefireFailedPattern();

    [GeneratedRegex(@"(?<total>\d+) tests? completed(?:, (?<failed>\d+) failed)?(?:, (?<skipped>\d+) skipped)?", RegexOptions.None, 200)]
    private static partial Regex GradleTotalsPattern();

    [GeneratedRegex(@"^(?<cls>[\w$.]+) > (?<method>.+?) FAILED\s*$", RegexOptions.None, 200)]
    private static partial Regex GradleFailedTestPattern();

    /// <summary>Findings of javac, Kotlin, Error Prone, Checkstyle, SpotBugs, PMD and Spotless, then the build's own failure lines, errors first.</summary>
    public static IReadOnlyList<BuildDiagnostic> ParseJava(string plainOutput, string workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(plainOutput);
        var found = new List<BuildDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = plainOutput.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        void Add(BuildDiagnostic diagnostic)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"{diagnostic.IsError}|{diagnostic.Code}|{diagnostic.File}|{diagnostic.Line}|{diagnostic.Message}");
            if (found.Count < MaxDiagnostics * 2 && seen.Add(key))
            {
                found.Add(diagnostic);
            }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || line.Length > 2000)
            {
                continue;
            }

            try
            {
                if (TryJavaLine(lines, i, workspaceRoot) is { } diagnostic)
                {
                    Add(diagnostic);
                    continue;
                }

                if (line.StartsWith("* What went wrong:", StringComparison.Ordinal))
                {
                    var message = string.Join(" ", lines.Skip(i + 1).TakeWhile(l => !l.StartsWith("* ", StringComparison.Ordinal)).Select(l => l.Trim()).Where(l => l.Length > 0).Take(8));
                    Add(new BuildDiagnostic(true, IsResolutionFailure(message) ? "resolve" : "gradle", null, 0, WithHint(message)));
                }
                else if (MavenGoalFailedPattern().Match(line) is { Success: true } goal)
                {
                    var what = goal.Groups["goal"].Success ? goal.Groups["goal"].Value : "The build";
                    var message = $"{what} failed in module {goal.Groups["project"].Value}: {goal.Groups["msg"].Value.Trim()}";
                    Add(new BuildDiagnostic(true, IsResolutionFailure(message) ? "resolve" : "maven", null, 0, WithHint(message)));
                }
                else if (ReactorFailurePattern().Match(line) is { Success: true } reactor)
                {
                    Add(new BuildDiagnostic(true, "maven", null, 0, $"Module {reactor.Groups["module"].Value.Trim()} failed."));
                }

                // Spotless names the files after this line, which can also be Maven's own failure line above.
                if (line.Contains("had format violations", StringComparison.Ordinal))
                {
                    foreach (var file in lines.Skip(i + 1).Select(l => l.Replace("[ERROR]", string.Empty, StringComparison.Ordinal).Trim()).TakeWhile(l => l.Length > 0 && !l.Contains(' ', StringComparison.Ordinal)).Take(50))
                    {
                        Add(new BuildDiagnostic(true, "spotless", Relative(file, workspaceRoot), 0, "The file does not match the project's format; java_format fixes it."));
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // One odd line is skipped; the rest is still read.
            }
        }

        return found.OrderByDescending(d => d.IsError).ThenBy(d => d.File is null).ThenBy(d => d.File, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Line).Take(MaxDiagnostics).ToList();
    }

    private static BuildDiagnostic? TryJavaLine(string[] lines, int index, string workspaceRoot)
    {
        var line = lines[index];
        var match = MavenCompilerPattern().Match(line);
        if (match.Success)
        {
            var (code, message) = SplitCode(match.Groups["msg"].Value, "javac");
            return new BuildDiagnostic(match.Groups["sev"].Value == "ERROR", code, Relative(match.Groups["file"].Value, workspaceRoot), Number(match, "line"), message);
        }

        match = JavacPattern().Match(line);
        if (match.Success)
        {
            var (code, message) = SplitCode(match.Groups["msg"].Value, "javac");
            var details = lines.Skip(index + 1).Take(6).Select(l => l.Trim())
                .Where(l => l.StartsWith("symbol:", StringComparison.Ordinal) || l.StartsWith("location:", StringComparison.Ordinal));
            var full = string.Join(" ", new[] { message }.Concat(details));
            return new BuildDiagnostic(match.Groups["sev"].Value == "error", code, Relative(match.Groups["file"].Value, workspaceRoot), Number(match, "line"), full);
        }

        match = KotlinPattern().Match(line);
        if (match.Success)
        {
            return new BuildDiagnostic(match.Groups["sev"].Value == "e", "kotlinc", Relative(match.Groups["file"].Value, workspaceRoot), Number(match, "line"), match.Groups["msg"].Value.Trim());
        }

        match = GradleCheckstylePattern().Match(line);
        if (match.Success)
        {
            var code = match.Groups["code"].Success ? match.Groups["code"].Value : "checkstyle";
            return new BuildDiagnostic(match.Groups["sev"].Value == "ERROR", code, Relative(match.Groups["file"].Value, workspaceRoot), Number(match, "line"), match.Groups["msg"].Value.Trim());
        }

        match = SpotBugsPattern().Match(line);
        if (match.Success)
        {
            return new BuildDiagnostic(true, match.Groups["code"].Value, match.Groups["file"].Value, Number(match, "line"), match.Groups["msg"].Value.Trim());
        }

        match = PmdPattern().Match(line);
        if (match.Success)
        {
            var file = match.Groups["file"].Value.Replace('.', '/') + ".java";
            return new BuildDiagnostic(false, match.Groups["code"].Value, file, Number(match, "line"), match.Groups["msg"].Value.Trim());
        }

        return null;
    }

    // Error Prone and Checkstyle through Maven put their check's name first: "[MissingOverride] ..." or "(javadoc) JavadocMethod: ...".
    private static (string Code, string Message) SplitCode(string message, string fallback)
    {
        var text = message.Trim();
        if (text.StartsWith('[') && text.IndexOf(']', StringComparison.Ordinal) is var end and > 1 and < 60)
        {
            var name = text[1..end];
            if (name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return (name, text[(end + 1)..].Trim());
            }
        }

        return (fallback, text);
    }

    private static bool IsResolutionFailure(string message) =>
        message.Contains("Could not resolve", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Could not find artifact", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Could not transfer artifact", StringComparison.OrdinalIgnoreCase)
        || message.Contains("401 Unauthorized", StringComparison.OrdinalIgnoreCase)
        || message.Contains("status code: 401", StringComparison.OrdinalIgnoreCase);

    private static string WithHint(string message) => IsResolutionFailure(message) ? message + PrivateRepositoryHint : message;

    /// <summary>
    /// Surefire's totals (the <c>Tests run:</c> lines after each module's <c>Results:</c>, summed) and failed tests, or Gradle's
    /// <c>N tests completed, M failed</c> and <c>Class &gt; method FAILED</c> lines. Null when the output has neither.
    /// </summary>
    public static TestSummary? ParseJavaTests(string plainOutput)
    {
        ArgumentNullException.ThrowIfNull(plainOutput);
        int run = 0, failed = 0, skipped = 0;
        var any = false;
        var failedNames = new List<string>();
        var afterResults = false;
        foreach (var raw in plainOutput.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length > 2000)
            {
                continue;
            }

            try
            {
                if (line.EndsWith("Results:", StringComparison.Ordinal))
                {
                    afterResults = true;
                    continue;
                }

                if (afterResults && SurefireTotalsPattern().Match(line) is { Success: true } totals)
                {
                    run += Number(totals, "run");
                    failed += Number(totals, "failures") + Number(totals, "errors");
                    skipped += Number(totals, "skipped");
                    any = true;
                    afterResults = false;
                }
                else if (afterResults && SurefireFailedPattern().Match(line) is { Success: true } name && failedNames.Count < 50)
                {
                    failedNames.Add(name.Groups["name"].Value);
                }
                else if (GradleTotalsPattern().Match(line) is { Success: true } gradle)
                {
                    run += Number(gradle, "total");
                    failed += Number(gradle, "failed");
                    skipped += Number(gradle, "skipped");
                    any = true;
                }
                else if (GradleFailedTestPattern().Match(line) is { Success: true } gradleFailed && failedNames.Count < 50)
                {
                    failedNames.Add($"{gradleFailed.Groups["cls"].Value}.{gradleFailed.Groups["method"].Value}");
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip the line.
            }
        }

        if (!any && failedNames.Count == 0)
        {
            return null;
        }

        // Gradle prints a total only when something failed; failed lines alone still say what failed.
        if (!any)
        {
            failed = failedNames.Count;
            run = failedNames.Count;
        }

        return new TestSummary(Math.Max(0, run - failed - skipped), failed, skipped, run, failedNames.Distinct(StringComparer.Ordinal).ToList());
    }
}
