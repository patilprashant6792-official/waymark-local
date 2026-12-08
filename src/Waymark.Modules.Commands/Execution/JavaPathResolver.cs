using System.Text.RegularExpressions;

namespace Waymark.Modules.Commands.Execution;

/// <summary>
/// Turns the file paths of Java build findings into workspace-relative paths (N28). javac prints absolute paths; Checkstyle and Spotless print paths
/// relative to the module (Maven) or the project (Gradle) they ran in. A relative path is looked up, in order: an absolute path in the same output that
/// ends with it (Checkstyle prints both), the folder of the Maven module whose plugin printed it (<c>--- plugin:goal (id) @ module ---</c>), then the
/// folder the build ran in. Only existing files are matched; a path that cannot be placed is kept as printed.
/// </summary>
internal sealed partial class JavaPathResolver
{
    private readonly string _workspaceRoot;
    private readonly string? _workingDirectory;
    private readonly List<string> _absolutePaths = [];
    private readonly List<(int Line, string Module)> _moduleMarks = [];
    private readonly Dictionary<string, string> _resolved = new(StringComparer.Ordinal);

    public JavaPathResolver(string[] lines, string workspaceRoot, string? workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(lines);
        _workspaceRoot = Path.GetFullPath(workspaceRoot);
        _workingDirectory = string.IsNullOrEmpty(workingDirectory) ? null : Path.GetFullPath(workingDirectory);
        for (var index = 0; index < lines.Length && _absolutePaths.Count < 2000; index++)
        {
            var line = lines[index];
            if (line.Length > 2000)
            {
                continue;
            }

            try
            {
                if (MavenModulePattern().Match(line) is { Success: true } module)
                {
                    _moduleMarks.Add((index, module.Groups["module"].Value));
                }

                foreach (Match path in AbsolutePathPattern().Matches(line))
                {
                    _absolutePaths.Add(path.Groups["path"].Value);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // The line is skipped.
            }
        }
    }

    /// <summary>The workspace-relative form of <paramref name="printed"/>, or the text as printed when no file on this computer matches it.</summary>
    public string Resolve(string printed)
    {
        var text = printed.Trim();
        if (_resolved.TryGetValue(text, out var known))
        {
            return known;
        }

        var result = Path.IsPathRooted(text) ? ToWorkspace(text) ?? text : FindRelative(text) ?? text;
        _resolved[text] = result;
        return result;
    }

    private string? FindRelative(string relative)
    {
        var suffix = "/" + relative.Replace('\\', '/').TrimStart('/');
        var fromOutput = _absolutePaths.FirstOrDefault(p => p.Replace('\\', '/').EndsWith(suffix, StringComparison.Ordinal));
        if (fromOutput is not null && ToWorkspace(fromOutput) is { } placed)
        {
            return placed;
        }

        var candidates = new List<string>();
        if (_workingDirectory is not null)
        {
            foreach (var (_, module) in Enumerable.Reverse(_moduleMarks).DistinctBy(m => m.Module))
            {
                candidates.Add(Path.Combine(_workingDirectory, module, relative));
            }

            candidates.Add(Path.Combine(_workingDirectory, relative));
        }

        candidates.Add(Path.Combine(_workspaceRoot, relative));
        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate) && ToWorkspace(Path.GetFullPath(candidate)) is { } inside)
                {
                    return inside;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Not a path on this computer.
            }
        }

        return null;
    }

    private string? ToWorkspace(string absolute)
    {
        var relative = Path.GetRelativePath(_workspaceRoot, absolute);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : relative.Replace('\\', '/');
    }

    // [INFO] --- checkstyle:3.6.0:check (validate) @ petstore-service ---
    [GeneratedRegex(@"---\s+\S+\s+(?:\([^)]*\)\s+)?@\s+(?<module>[\w.\-]+)\s+---", RegexOptions.None, 200)]
    private static partial Regex MavenModulePattern();

    [GeneratedRegex(@"(?<path>(?:/|[A-Za-z]:[\\/])[^\s:\[\]'""]+\.(?:java|kt|kts|groovy|scala))", RegexOptions.None, 200)]
    private static partial Regex AbsolutePathPattern();
}
